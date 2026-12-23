using Rawr.Core.Diagnostics;
using ObsKit.NET;
using ObsKit.NET.Filters;
using ObsKit.NET.Native.Types;
using ObsKit.NET.Scenes;
using ObsKit.NET.Sources;

namespace Rawr.Recorder;

public enum OverlayKind
{
    Image,

    Browser,
}

public sealed record OverlaySpec(string Id, OverlayKind Kind)
{
    public string Source { get; init; } = string.Empty;

    public int PageWidth { get; init; } = 800;

    public int PageHeight { get; init; } = 600;

    public string? Css { get; init; }

    public double X { get; init; }

    public double Y { get; init; }

    public double Width { get; init; }

    public double Height { get; init; }

    public double Rotation { get; init; }

    public double Opacity { get; init; } = 1;

    public bool FlipX { get; init; }

    public bool FlipY { get; init; }

    public bool Visible { get; init; } = true;

    internal bool SameContent(OverlaySpec other) =>
        Kind == other.Kind && Source == other.Source && PageWidth == other.PageWidth && PageHeight == other.PageHeight && Css == other.Css;

    internal bool SameTransform(OverlaySpec other) =>
        X == other.X && Y == other.Y && Width == other.Width && Height == other.Height && Rotation == other.Rotation
        && FlipX == other.FlipX && FlipY == other.FlipY;
}

public delegate void PreviewFrameHandler(ReadOnlySpan<byte> bgra, int width, int height, int stride);

public sealed record CapturedFrame(byte[] Pixels, int Width, int Height);

public sealed partial class ReplayRecorder
{
    private static readonly ObsBoundsType Stretch = (ObsBoundsType)1;

    private sealed class Overlay(OverlaySpec spec, Source source, SceneItem item)
    {
        public OverlaySpec Spec { get; set; } = spec;
        public Source Source { get; } = source;
        public SceneItem Item { get; } = item;
        public ColorCorrectionFilter? Fade { get; set; }
    }

    private readonly Dictionary<string, Overlay> _overlays = new(StringComparer.Ordinal);
    private List<string> _overlayOrder = [];
    private ObsKit.NET.Scenes.Scene? _scene;
    private PreviewFrameHandler? _preview;
    private uint _previewWidth = 960;
    private IDisposable? _previewSubscription;

    public bool BrowserAvailable
    {
        get
        {
            try
            {
                return _obs is not null && BrowserSource.IsAvailable();
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public void SetOverlays(IReadOnlyList<OverlaySpec> overlays)
    {
        if (Options is { } options) Options = options with { Overlays = overlays };
        if (_scene is not null) ApplyOverlays(overlays);
    }

    public void RefreshBrowser(string id)
    {
        if (_overlays.TryGetValue(id, out var overlay) && overlay.Source is BrowserSource browser) browser.Refresh();
    }

    public void SetPreview(PreviewFrameHandler? handler, uint width = 960)
    {
        _preview = handler;
        _previewWidth = Math.Max(64, width);
        RestartPreview();
    }

    private void RestartPreview()
    {
        StopPreview();
        if (_preview is null || _scene is null || Options is not { } options) return;
        var width = Math.Min(_previewWidth, options.BaseWidth) & ~1u;
        var height = Math.Max(2u, (uint)Math.Round(width * (double)options.BaseHeight / options.BaseWidth) & ~1u);
        var divisor = Math.Max(1u, (uint)Math.Round(options.Fps / 30.0));
        try
        {
            _previewSubscription = Obs.SubscribeRawVideo(VideoFormat.BGRA, width, height, OnPreviewFrame, divisor);
        }
        catch (Exception ex)
        {
            Log.Warn($"Scene preview unavailable: {ex.Message}");
        }
    }

    public CapturedFrame? CaptureFrame(TimeSpan timeout)
    {
        if (_scene is null || Options is not { } options) return null;
        var width = (int)(options.BaseWidth & ~1u);
        var height = (int)(options.BaseHeight & ~1u);
        CapturedFrame? captured = null;
        using var arrived = new ManualResetEventSlim();

        void OnFrame(in ObsKit.NET.Video.RawVideoFrame frame)
        {
            if (arrived.IsSet) return;
            var plane = frame.GetPackedPlane();
            var stride = (int)frame.GetLinesize(0);
            var rowBytes = (int)frame.Width * 4;
            var pixels = new byte[rowBytes * (int)frame.Height];
            for (var row = 0; row < (int)frame.Height; row++) plane.Slice(row * stride, rowBytes).CopyTo(pixels.AsSpan(row * rowBytes));
            captured = new CapturedFrame(pixels, (int)frame.Width, (int)frame.Height);
            arrived.Set();
        }

        IDisposable? subscription = null;
        try
        {
            subscription = Obs.SubscribeRawVideo(VideoFormat.BGRA, (uint)width, (uint)height, OnFrame, 1);
            return arrived.Wait(timeout) ? captured : null;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not capture a frame from the recording: {ex.Message}");
            return null;
        }
        finally
        {
            try
            {
                subscription?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error("Error while stopping the frame capture", ex);
            }
        }
    }

    private void StopPreview()
    {
        try
        {
            _previewSubscription?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("Error while stopping the scene preview", ex);
        }

        _previewSubscription = null;
    }

    private void OnPreviewFrame(in ObsKit.NET.Video.RawVideoFrame frame)
    {
        var handler = _preview;
        if (handler is null) return;
        try
        {
            handler(frame.GetPackedPlane(), (int)frame.Width, (int)frame.Height, (int)frame.GetLinesize(0));
        }
        catch (Exception ex)
        {
            Log.Error("Scene preview frame handler failed", ex);
        }
    }

    private void ApplyOverlays(IReadOnlyList<OverlaySpec> overlays)
    {
        var scene = _scene!;
        var wanted = overlays.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _overlays.Keys.Where(id => !wanted.Contains(id)).ToList()) RemoveOverlay(gone);

        foreach (var spec in overlays)
        {
            try
            {
                if (_overlays.TryGetValue(spec.Id, out var existing))
                {
                    if (existing.Spec.Kind == spec.Kind)
                    {
                        UpdateOverlay(existing, spec);
                        continue;
                    }

                    RemoveOverlay(spec.Id);
                }

                CreateOverlay(scene, spec);
            }
            catch (Exception ex)
            {
                Log.Error($"Could not draw scene layer {spec.Id} ({spec.Kind})", ex);
            }
        }

        var order = overlays.Select(o => o.Id).Where(_overlays.ContainsKey).ToList();
        if (!order.SequenceEqual(_overlayOrder))
        {
            foreach (var id in order) _overlays[id].Item.MoveToTop();
            _overlayOrder = order;
        }
    }

    private void CreateOverlay(ObsKit.NET.Scenes.Scene scene, OverlaySpec spec)
    {
        var name = $"Layer {spec.Id}";
        Source source;
        if (spec.Kind == OverlayKind.Browser)
        {
            if (!BrowserAvailable)
            {
                Log.Warn("Web layer skipped: the browser module (obs-browser) isn't available");
                return;
            }

            var browser = new BrowserSource(name, BrowserUrl(spec.Source), Math.Max(1, spec.PageWidth), Math.Max(1, spec.PageHeight));
            browser.SetCustomFrameRate(30);
            if (spec.Css is not null) browser.SetCss(spec.Css);
            source = browser;
        }
        else
        {
            source = new ImageSource(name, spec.Source);
        }

        var item = scene.AddSource(source, item => ApplyTransform(item, spec));
        var overlay = new Overlay(spec, source, item);
        ApplyOpacity(overlay, spec.Opacity);
        _overlays[spec.Id] = overlay;
        _overlayOrder = [];
    }

    private void UpdateOverlay(Overlay overlay, OverlaySpec spec)
    {
        var old = overlay.Spec;
        if (!old.SameContent(spec))
        {
            switch (overlay.Source)
            {
                case BrowserSource browser:
                    if (old.Source != spec.Source) browser.SetUrl(BrowserUrl(spec.Source));
                    if (old.PageWidth != spec.PageWidth || old.PageHeight != spec.PageHeight) browser.SetSize(Math.Max(1, spec.PageWidth), Math.Max(1, spec.PageHeight));
                    if (old.Css != spec.Css) browser.SetCss(spec.Css ?? DefaultBrowserCss);
                    break;
                case ImageSource image when old.Source != spec.Source:
                    image.SetFile(spec.Source);
                    break;
            }
        }

        if (!old.SameTransform(spec)) ApplyTransform(overlay.Item, spec);
        if (old.Visible != spec.Visible) overlay.Item.SetVisible(spec.Visible);
        if (old.Opacity != spec.Opacity) ApplyOpacity(overlay, spec.Opacity);
        overlay.Spec = spec;
    }

    private const string DefaultBrowserCss = "body { background-color: rgba(0, 0, 0, 0); margin: 0px auto; overflow: hidden; }";

    private static string BrowserUrl(string url)
    {
        url = url.Trim();
        if (url.Length == 0) return "about:blank";
        if (Path.IsPathFullyQualified(url)) return new Uri(url).AbsoluteUri;
        return url.Contains("://", StringComparison.Ordinal) || url.StartsWith("about:", StringComparison.Ordinal) ? url : "https://" + url;
    }

    private static void ApplyTransform(SceneItem item, OverlaySpec spec)
    {
        item.Alignment = (uint)ObsAlignment.Center;
        item.BoundsAlignment = (uint)ObsAlignment.Center;
        item.SetBounds(Stretch, (float)Math.Max(1, Math.Abs(spec.Width)), (float)Math.Max(1, Math.Abs(spec.Height)));
        item.SetScale(spec.FlipX ? -1 : 1, spec.FlipY ? -1 : 1);
        item.SetRotation((float)spec.Rotation);
        item.SetPosition((float)spec.X, (float)spec.Y);
        item.SetVisible(spec.Visible);
    }

    private static void ApplyOpacity(Overlay overlay, double opacity)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        if (overlay.Fade is null)
        {
            if (opacity >= 1) return;
            overlay.Fade = new ColorCorrectionFilter("Opacity");
            overlay.Source.AddFilter(overlay.Fade);
        }

        overlay.Fade.SetOpacity(opacity);
    }

    private void RemoveOverlay(string id)
    {
        if (!_overlays.Remove(id, out var overlay)) return;
        try
        {
            overlay.Item.Remove();
            if (overlay.Fade is not null)
            {
                overlay.Source.RemoveFilter(overlay.Fade);
                overlay.Fade.Dispose();
            }

            overlay.Source.Remove();
            overlay.Item.Dispose();
            overlay.Source.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error($"Error while removing scene layer {id}", ex);
        }
    }

    private void ClearOverlays()
    {
        foreach (var id in _overlays.Keys.ToList()) RemoveOverlay(id);
        _overlayOrder = [];
    }
}
