using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rawr.Core.Clips;
using Rawr.Core.Diagnostics;
using Rawr.Core.Export;
using Rawr.Core.Localization;
using Rawr.Core.Settings;
using Rawr.Core.Tools;
using Rawr.ViewModels;

namespace Rawr.Services;

public sealed class ClipsService
{
    private const int ThumbnailWidth = 320;
    private const int MaxThumbnailsInMemory = 120;

    private readonly AppSettings _settings;
    private readonly string? _ffmpeg = ToolLocator.FindFfmpeg();
    private readonly string? _ffprobe = ToolLocator.FindFfprobe();
    private readonly SemaphoreSlim _thumbnailSlots = new(2, 2);
    private readonly HashSet<ClipItemViewModel> _withThumbnail = [];
    private readonly DispatcherTimer _refreshTimer;
    private List<ClipItemViewModel> _all = [];
    private FileSystemWatcher? _watcher;
    private readonly List<FileSystemWatcher> _linkedWatchers = [];
    private string _linkedKey = string.Empty;
    private string _folder = string.Empty;
    private long _clock;

    public ClipsService(AppSettings settings)
    {
        _settings = settings;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _refreshTimer.Tick += async (_, _) =>
        {
            _refreshTimer.Stop();
            await RefreshAsync();
        };
        Loc.Instance.LanguageChanged += () =>
        {
            foreach (var item in _all) item.RefreshText();
            Changed?.Invoke();
        };
    }

    public event Action? Changed;

    public event Action<string, bool>? Notice;

    public IReadOnlyList<ClipItemViewModel> All => _all;

    public IReadOnlyList<ClipItemViewModel> Favorites => _all.Where(c => c.IsFavorite).ToList();

    public string Folder => _folder;

    public long TotalBytes => _all.Sum(c => c.File.Size);

    public bool IsLoaded { get; private set; }

    public async Task RefreshAsync()
    {
        var folder = _settings.Recorder.ResolvedClipsFolder;
        if (!string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase)) Watch(folder);

        var linked = _settings.LinkedClipFolders
            .Where(f => !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase) && Directory.Exists(f))
            .ToList();
        WatchLinked(linked);
        var clips = await Task.Run(() => ClipLibrary.Scan(folder)
            .Concat(ClipLibrary.Scan(ClipFolders.Clips(folder), recursive: true))
            .Concat(ClipLibrary.Scan(ClipFolders.Edits(folder), recursive: true))
            .Concat(linked.SelectMany(f => ClipLibrary.Scan(f, recursive: true)))
            .DistinctBy(c => c.FilePath.ToLowerInvariant())
            .OrderByDescending(c => c.Created)
            .ToList());
        var existing = _all.ToDictionary(i => (i.FilePath.ToLowerInvariant(), i.File.Size));
        var favorites = new HashSet<string>(_settings.Favorites, StringComparer.OrdinalIgnoreCase);
        _all = clips.Select(c =>
        {
            var item = existing.TryGetValue((c.FilePath.ToLowerInvariant(), c.Size), out var known) ? known : new ClipItemViewModel(c);
            item.IsFavorite = favorites.Contains(c.FilePath);
            return item;
        }).ToList();

        var missing = _all.Where(i => i.Source is null).ToList();
        if (missing.Count > 0)
        {
            var sources = await Task.Run(() => missing.Select(i => ClipSourceStore.Read(i.FilePath)).ToList());
            for (var i = 0; i < missing.Count; i++) missing[i].Source ??= sources[i];
        }

        var present = _all.ToHashSet();
        _withThumbnail.RemoveWhere(item => !present.Contains(item));
        IsLoaded = true;
        Changed?.Invoke();
    }

    public void ScheduleRefresh()
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    }

    public void ToggleFavorite(ClipItemViewModel item)
    {
        item.IsFavorite = !item.IsFavorite;
        _settings.Favorites.RemoveAll(p => string.Equals(p, item.FilePath, StringComparison.OrdinalIgnoreCase));
        if (item.IsFavorite) _settings.Favorites.Add(item.FilePath);
        _settings.Save();
        Changed?.Invoke();
    }

    public async Task<bool> RenameAsync(ClipItemViewModel item, string newName)
    {
        newName = newName.Trim();
        if (newName == item.Name) return true;
        if (!ClipNames.IsValidName(newName))
        {
            Notice?.Invoke(Loc.T("gallery.renameInvalid"), true);
            return false;
        }

        var folder = Path.GetDirectoryName(item.FilePath)!;
        var target = Path.Combine(folder, newName + Path.GetExtension(item.FilePath));
        if (File.Exists(target) && !string.Equals(target, item.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            Notice?.Invoke(Loc.F("gallery.renameExists", newName), true);
            return false;
        }

        try
        {
            await Task.Run(() =>
            {
                File.Move(item.FilePath, target);
                if (item.Source is { Title: not null } titled) ClipSourceStore.Write(target, titled with { Title = null });
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice?.Invoke(Loc.F("gallery.renameFailed", item.Name, ex.Message), true);
            return false;
        }

        var index = _settings.Favorites.FindIndex(p => string.Equals(p, item.FilePath, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            _settings.Favorites[index] = target;
            _settings.Save();
        }

        await RefreshAsync();
        return true;
    }

    public async Task DeleteAsync(ClipItemViewModel item)
    {
        try
        {
            await Task.Run(() => RecycleBin.Send(item.FilePath));
            _all.Remove(item);
            _withThumbnail.Remove(item);
            if (_settings.Favorites.RemoveAll(p => string.Equals(p, item.FilePath, StringComparison.OrdinalIgnoreCase)) > 0) _settings.Save();
            Changed?.Invoke();
            Notice?.Invoke(Loc.F("gallery.deleted", item.Name), false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice?.Invoke(Loc.F("gallery.deleteFailed", item.Name, ex.Message), true);
        }
    }

    public void Show(FrameworkElement card, ClipItemViewModel item)
    {
        if (ReferenceEquals(card.Tag, item)) return;
        Hide(card);
        card.Tag = item;
        item.VisibleCount++;
        item.LastShown = ++_clock;
        RequestPreview(item);
    }

    public void Hide(FrameworkElement card)
    {
        if (card.Tag is ClipItemViewModel previous && previous.VisibleCount > 0) previous.VisibleCount--;
        card.Tag = null;
    }

    private void RequestPreview(ClipItemViewModel item)
    {
        if (item.Thumbnail is not null || item.PreviewRequested) return;
        item.PreviewRequested = true;
        _ = LoadPreviewAsync(item);
    }

    private async Task LoadPreviewAsync(ClipItemViewModel item)
    {
        if (_ffmpeg is null || _ffprobe is null) return;
        try
        {
            await _thumbnailSlots.WaitAsync();
            try
            {
                if (item.VisibleCount == 0) return;

                var preview = await ClipLibrary.GetPreviewAsync(_ffmpeg, _ffprobe, item.File);
                item.Duration = preview.Duration;
                item.Source ??= await Task.Run(() => ClipSourceStore.Read(item.FilePath));
                if (preview.ThumbnailPath is { } path)
                {
                    item.Thumbnail = await Task.Run(() => LoadBitmap(path));
                    _withThumbnail.Add(item);
                    TrimThumbnails();
                }
            }
            finally
            {
                item.PreviewRequested = false;
                _thumbnailSlots.Release();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Thumbnail failed for {item.FilePath}: {ex.Message}");
        }
    }

    private void TrimThumbnails()
    {
        var excess = _withThumbnail.Count - MaxThumbnailsInMemory;
        if (excess <= 0) return;

        foreach (var item in _withThumbnail.Where(i => i.VisibleCount == 0).OrderBy(i => i.LastShown).Take(excess).ToList())
        {
            item.Thumbnail = null;
            _withThumbnail.Remove(item);
        }
    }

    internal int ThumbnailsInMemory => _withThumbnail.Count;

    private static BitmapImage LoadBitmap(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = ThumbnailWidth;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void WatchLinked(IReadOnlyList<string> folders)
    {
        var key = string.Join('|', folders).ToLowerInvariant();
        if (key == _linkedKey) return;
        _linkedKey = key;
        foreach (var watcher in _linkedWatchers) watcher.Dispose();
        _linkedWatchers.Clear();
        foreach (var folder in folders)
        {
            try
            {
                var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, EnableRaisingEvents = true };
                FileSystemEventHandler changed = (_, _) => Application.Current.Dispatcher.InvokeAsync(ScheduleRefresh);
                watcher.Created += changed;
                watcher.Deleted += changed;
                watcher.Renamed += (_, _) => Application.Current.Dispatcher.InvokeAsync(ScheduleRefresh);
                _linkedWatchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
                Log.Warn($"Could not watch {folder}: {ex.Message}");
            }
        }
    }

    public void AddFavorites(IEnumerable<string> paths)
    {
        var known = new HashSet<string>(_settings.Favorites, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (known.Add(path)) _settings.Favorites.Add(path);
        }

        _settings.Save();
    }

    private void Watch(string folder)
    {
        _folder = folder;
        _watcher?.Dispose();
        _watcher = null;
        if (!Directory.Exists(folder)) return;

        _watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, EnableRaisingEvents = true };
        FileSystemEventHandler changed = (_, _) => Application.Current.Dispatcher.InvokeAsync(ScheduleRefresh);
        _watcher.Created += changed;
        _watcher.Deleted += changed;
        _watcher.Renamed += (_, _) => Application.Current.Dispatcher.InvokeAsync(ScheduleRefresh);
    }
}
