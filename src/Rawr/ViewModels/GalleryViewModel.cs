using System.Collections.ObjectModel;
using System.Windows.Media;
using Rawr.Core.Clips;
using Rawr.Core.Localization;
using Rawr.Utils;

namespace Rawr.ViewModels;

public enum GallerySort
{
    Newest,
    Oldest,
    Largest,
}

public sealed class ClipItemViewModel(ClipFile file) : ObservableObject
{
    private ImageSource? _thumbnail;
    private double _duration;
    private bool _isFavorite;
    private ClipSource? _source;

    public ClipFile File { get; } = file;

    public ClipSource? Source
    {
        get => _source;
        set
        {
            if (!Set(ref _source, value)) return;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(HasSource));
            OnPropertyChanged(nameof(SourceIcon));
            OnPropertyChanged(nameof(SourceGlyph));
            OnPropertyChanged(nameof(SourceTip));
        }
    }

    public bool IsImage => ClipLibrary.IsImage(File.FilePath);

    public bool InEditsFolder { get; set; }

    public bool MarkedEdited { get; set; }

    public bool IsEdit => InEditsFolder || MarkedEdited;

    public bool HasSource => Source is not null;

    public ImageSource? SourceIcon => Source is { Kind: not ClipSourceKind.Screen, ExePath: { } exe } ? Services.OpenWindows.IconOf(exe) : null;

    public string SourceGlyph => Source?.Kind switch
    {
        ClipSourceKind.Game => "\uE7FC",
        ClipSourceKind.Window => "\uE737",
        _ => "\uE7F4",
    };

    public string SourceTip => Source switch
    {
        null => string.Empty,
        { Kind: ClipSourceKind.Screen } screen => Loc.F(screen.Name.Contains('+') ? "clip.source.screens" : "clip.source.screen", screen.Name),
        var other => Loc.F("clip.source.app", other.Name),
    };

    public string FilePath => File.FilePath;

    public string Name => Source?.Title ?? File.Name;

    public ImageSource? Thumbnail { get => _thumbnail; set => Set(ref _thumbnail, value); }

    public double Duration
    {
        get => _duration;
        set
        {
            if (Set(ref _duration, value)) OnPropertyChanged(nameof(DurationText));
        }
    }

    public string DurationText => Duration > 0 ? TimeFormat.Format(Duration, centiseconds: false) : string.Empty;

    public string Details => $"{RelativeDate(File.Created)}  ·  {EditorViewModel.FormatSize(File.Size)}";

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (Set(ref _isFavorite, value)) OnPropertyChanged(nameof(FavoriteTip));
        }
    }

    public string FavoriteTip => Loc.T(IsFavorite ? "fav.remove" : "fav.add");

    public int VisibleCount { get; set; }

    public long LastShown { get; set; }

    public bool PreviewRequested { get; set; }

    public void RefreshText()
    {
        OnPropertyChanged(nameof(Details));
        OnPropertyChanged(nameof(FavoriteTip));
    }

    internal static string RelativeDate(DateTime when)
    {
        var now = DateTime.Now;
        var age = now - when;
        if (age < TimeSpan.FromMinutes(1)) return Loc.T("gallery.justNow");
        if (age < TimeSpan.FromHours(1)) return Loc.F("gallery.minutesAgo", (int)age.TotalMinutes);
        if (when.Date == now.Date) return Loc.F("gallery.hoursAgo", (int)age.TotalHours);
        if (when.Date == now.Date.AddDays(-1)) return Loc.F("gallery.yesterday", when);
        return Loc.F("gallery.date", when);
    }
}

public sealed class ClipRow(IReadOnlyList<ClipItemViewModel> items)
{
    public IReadOnlyList<ClipItemViewModel> Items { get; } = items;
}

public sealed class GalleryViewModel : ObservableObject
{
    private IReadOnlyList<ClipItemViewModel> _all = [];
    private List<ClipItemViewModel> _visible = [];
    private string _search = string.Empty;
    private GallerySort _sort = GallerySort.Newest;
    private int _columns = 4;
    private string _summary = string.Empty;
    private string _emptyTitle = string.Empty;
    private string _emptyBody = string.Empty;
    private string? _toast;
    private bool _toastIsError;
    private bool _editsOnly;

    public ObservableCollection<ClipRow> Rows { get; } = [];

    public bool EditsOnly
    {
        get => _editsOnly;
        set
        {
            if (Set(ref _editsOnly, value)) Rebuild();
        }
    }

    public string Search
    {
        get => _search;
        set
        {
            if (Set(ref _search, value ?? string.Empty)) Rebuild();
        }
    }

    public GallerySort Sort
    {
        get => _sort;
        set
        {
            if (Set(ref _sort, value)) Rebuild();
        }
    }

    public int Columns
    {
        get => _columns;
        set
        {
            if (Set(ref _columns, Math.Max(1, value))) BuildRows();
        }
    }

    public string Summary { get => _summary; set => Set(ref _summary, value); }

    public bool IsEmpty => _all.Count == 0;

    public bool NoResults => _all.Count > 0 && _visible.Count == 0;

    public string EmptyTitle { get => _emptyTitle; set => Set(ref _emptyTitle, value); }

    public string EmptyBody { get => _emptyBody; set => Set(ref _emptyBody, value); }

    public string? Toast { get => _toast; private set => Set(ref _toast, value); }

    public bool ToastIsError { get => _toastIsError; private set => Set(ref _toastIsError, value); }

    public IReadOnlyList<ClipItemViewModel> All => _all;

    public IReadOnlyList<ClipItemViewModel> Visible => _visible;

    public void SetClips(IReadOnlyList<ClipItemViewModel> clips)
    {
        _all = clips;
        Rebuild();
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void ShowToast(string? text, bool isError = false)
    {
        Toast = text;
        ToastIsError = isError;
    }

    private void Rebuild()
    {
        IEnumerable<ClipItemViewModel> query = _all;
        if (_editsOnly) query = query.Where(i => i.IsEdit);
        if (!string.IsNullOrWhiteSpace(_search))
        {
            query = query.Where(i => i.Name.Contains(_search.Trim(), StringComparison.CurrentCultureIgnoreCase));
        }

        _visible = (_sort switch
        {
            GallerySort.Oldest => query.OrderBy(i => i.File.Created),
            GallerySort.Largest => query.OrderByDescending(i => i.File.Size),
            _ => query.OrderByDescending(i => i.File.Created),
        }).ToList();

        BuildRows();
        OnPropertyChanged(nameof(NoResults));
    }

    private void BuildRows()
    {
        Rows.Clear();
        for (var i = 0; i < _visible.Count; i += _columns)
        {
            Rows.Add(new ClipRow(_visible.GetRange(i, Math.Min(_columns, _visible.Count - i))));
        }
    }
}
