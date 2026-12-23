using System.IO;
using System.Windows;
using System.Windows.Input;
using Rawr.Core.Clips;
using Rawr.Core.Diagnostics;
using Rawr.Core.Localization;
using Rawr.Core.Media;
using Rawr.ViewModels;

namespace Rawr;

public partial class EditorView
{
    private bool _changingFile;

    private bool Busy => _opening || _changingFile || _vm.Overlay is OverlayMode.Exporting or OverlayMode.ConfirmOverwrite;

    private bool ConfirmDiscardChanges() =>
        !HasUnsavedChanges
        || ConfirmWindow.Ask(HostWindow, Loc.T("confirm.unsaved.title"), Loc.T("confirm.unsaved.body"), Loc.T("confirm.unsaved.accept"));

    private string? NeighbourPath(int direction)
    {
        var order = (HostWindow as ShellWindow)?.GalleryOrder?.Where(c => !c.IsImage).ToList();
        return NeighbourIn(order, direction) ?? (order is not null && Contains(order) ? null : NeighbourIn(App.Instance.Clips.All, direction));
    }

    private bool Contains(IReadOnlyList<ClipItemViewModel> clips) =>
        clips.Any(c => string.Equals(c.FilePath, _vm.FilePath, StringComparison.OrdinalIgnoreCase));

    private string? NeighbourIn(IReadOnlyList<ClipItemViewModel>? clips, int direction)
    {
        if (clips is null) return null;
        for (var i = 0; i < clips.Count; i++)
        {
            if (!string.Equals(clips[i].FilePath, _vm.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
            var next = i + direction;
            return next >= 0 && next < clips.Count ? clips[next].FilePath : null;
        }

        return null;
    }

    private async Task ShowNeighbourAsync(int direction)
    {
        if (!_vm.HasFile || Busy || NeighbourPath(direction) is not { } path || !ConfirmDiscardChanges()) return;
        _savedState = EditState();
        await OpenFileAsync(path);
    }

    private async Task ReleaseFileAsync()
    {
        _waveformCts?.Cancel();
        _loopSelection = false;
        if (_player is null) return;
        _player.SetPaused(true);
        await _player.UnloadAsync(TimeSpan.FromSeconds(3));
    }

    private void ReloadFile(MediaInfo info)
    {
        if (_player is not null)
        {
            _player.SetAudioGraph(Core.Export.AudioMixGraph.BuildPreviewGraph(CurrentTrackSettings()));
            _player.SetPaused(true);
            _player.Load(info.FilePath);
        }

        if (_ffmpeg is null || info.AudioTracks.Count == 0) return;
        _waveformCts = new CancellationTokenSource();
        _ = LoadWaveformsAsync(info, _waveformCts.Token);
    }

    private async Task DeleteCurrentAsync()
    {
        if (!_vm.HasFile || Busy || _media is not { } media) return;
        var path = media.FilePath;
        _changingFile = true;
        try
        {
            if (_settings.ConfirmClipDelete)
            {
                if (!ConfirmWindow.Ask(HostWindow, Loc.T("confirm.delete.title"), Loc.F("confirm.delete.body", media.FileName),
                        Loc.T("confirm.delete.accept"), out var dontAsk)) return;
                if (dontAsk)
                {
                    _settings.ConfirmClipDelete = false;
                    _settings.Save();
                }
            }

            var next = NeighbourPath(1) ?? NeighbourPath(-1);
            ExitFullscreen();
            await ReleaseFileAsync();

            var item = App.Instance.Clips.All.FirstOrDefault(c => string.Equals(c.FilePath, path, StringComparison.OrdinalIgnoreCase));
            try
            {
                if (item is not null) await App.Instance.Clips.DeleteAsync(item);
                else await Task.Run(() => Core.Export.RecycleBin.Send(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Could not delete {path}: {ex.Message}");
            }

            if (File.Exists(path))
            {
                _vm.ShowStatus(Loc.F("gallery.deleteFailed", media.FileName, string.Empty), isError: true);
                ReloadFile(media);
                return;
            }

            _savedState = null;
            _changingFile = false;
            if (next is not null)
            {
                await OpenFileAsync(next);
                return;
            }

            _media = null;
            _vm.Unload();
            UpdateVideoVisibility();
            if (HostWindow is { } window) window.Title = "Rawr";
            BackRequested?.Invoke();
        }
        finally
        {
            _changingFile = false;
        }
    }

    private void OnDeleteFileClick(object sender, RoutedEventArgs e) => _ = DeleteCurrentAsync();

    private void OnFileNameClick(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.HasFile || Busy) return;
        e.Handled = true;
        FileNameBox.Text = Path.GetFileNameWithoutExtension(_vm.FilePath);
        FileNameText.Visibility = Visibility.Collapsed;
        FileNameBox.Visibility = Visibility.Visible;
        FileNameBox.Focus();
        FileNameBox.SelectAll();
    }

    private async void OnFileNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitFileNameAsync();
            Keyboard.Focus(this);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EndFileName();
            Keyboard.Focus(this);
        }
    }

    private async void OnFileNameLostFocus(object sender, KeyboardFocusChangedEventArgs e) => await CommitFileNameAsync();

    private void EndFileName()
    {
        FileNameBox.Visibility = Visibility.Collapsed;
        FileNameText.Visibility = Visibility.Visible;
    }

    private async Task CommitFileNameAsync()
    {
        if (!FileNameBox.IsVisible) return;
        var name = FileNameBox.Text.Trim();
        EndFileName();
        if (Busy || _media is not { } media || name == Path.GetFileNameWithoutExtension(media.FilePath)) return;

        var clips = App.Instance.Clips;
        var item = clips.All.FirstOrDefault(c => string.Equals(c.FilePath, media.FilePath, StringComparison.OrdinalIgnoreCase))
                   ?? ClipLibrary.Scan(Path.GetDirectoryName(media.FilePath)!)
                       .Where(c => string.Equals(c.FilePath, media.FilePath, StringComparison.OrdinalIgnoreCase))
                       .Select(c => new ClipItemViewModel(c))
                       .FirstOrDefault();
        if (item is null) return;

        _changingFile = true;
        void OnNotice(string message, bool isError) => _vm.ShowStatus(message, isError: isError);
        clips.Notice += OnNotice;
        try
        {
            var dirty = HasUnsavedChanges;
            var position = _vm.Position;
            var target = Path.Combine(Path.GetDirectoryName(media.FilePath)!, name + Path.GetExtension(media.FilePath));
            await ReleaseFileAsync();
            var renamed = await clips.RenameAsync(item, name) && File.Exists(target);
            var info = renamed
                ? new MediaInfo
                {
                    FilePath = target,
                    Duration = media.Duration,
                    Video = media.Video,
                    AudioTracks = media.AudioTracks,
                    SizeBytes = media.SizeBytes,
                    FormatName = media.FormatName,
                }
                : media;
            if (renamed)
            {
                var saved = dirty ? _savedState : null;
                _media = info;
                _vm.Renamed(info);
                _savedState = saved is null ? EditState() : info.FilePath + saved[media.FilePath.Length..];
                if (HostWindow is { } window) window.Title = $"{info.FileName} · Rawr";
            }

            ReloadFile(info);
            if (position > 0)
            {
                await Task.Delay(400);
                SeekTo(position, exact: true);
            }
        }
        finally
        {
            clips.Notice -= OnNotice;
            _changingFile = false;
        }
    }
}
