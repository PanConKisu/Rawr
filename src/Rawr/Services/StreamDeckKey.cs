using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rawr.Core;
using Rawr.Core.Diagnostics;

namespace Rawr.Services;

public enum KeySource
{
    Game,
    Window,
    Screen,
}

public sealed record KeyStatus(RecorderState State, KeySource Source, string? Id, ImageSource? Icon);

public sealed class StreamDeckKey
{
    public const int Size = 144;

    private static readonly FontFamily Glyphs = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private readonly string _folder;
    private string? _last;

    public StreamDeckKey(string? folder = null)
    {
        _folder = folder ?? Path.Combine(AppPaths.Local, "streamdeck");
    }

    public string KeyPath => Path.Combine(_folder, "key.png");

    public string StatePath => Path.Combine(_folder, "state");

    public void Update(RecorderState state, KeySource source, string? id, string theme, Func<ImageSource?> icon, Func<ImageSource?> logo)
    {
        var signature = $"{state}|{source}|{id}|{theme}";
        if (signature == _last) return;
        _last = signature;

        try
        {
            Directory.CreateDirectory(_folder);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Render(new KeyStatus(state, source, id, icon()), logo())));
            var temp = KeyPath + ".tmp";
            using (var stream = File.Create(temp)) encoder.Save(stream);
            File.Move(temp, KeyPath, overwrite: true);
            File.WriteAllText(StatePath + ".tmp", state.ToString());
            File.Move(StatePath + ".tmp", StatePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not update the Stream Deck key: {ex.Message}");
            _last = null;
        }
    }

    public void Clear()
    {
        _last = null;
        try
        {
            if (File.Exists(StatePath)) File.Delete(StatePath);
            if (File.Exists(KeyPath)) File.Delete(KeyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not remove the Stream Deck key: {ex.Message}");
        }
    }

    public static BitmapSource Render(KeyStatus status, ImageSource? logo)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x1B)), null, new Rect(0, 0, Size, Size));
            if (logo is not null)
            {
                if (status.State != RecorderState.Recording) dc.PushOpacity(0.45);
                dc.DrawImage(logo, new Rect(14, 30, 82, 82));
                if (status.State != RecorderState.Recording) dc.Pop();
            }

            var plate = new Rect(80, 6, 58, 58);
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x24, 0x24, 0x30)), null, plate, 12, 12);
            if (status.Icon is not null)
            {
                dc.DrawImage(status.Icon, new Rect(plate.X + 7, plate.Y + 7, 44, 44));
            }
            else
            {
                var glyph = status.Source switch
                {
                    KeySource.Game => "\uE7FC",
                    KeySource.Window => "\uE737",
                    _ => "\uE7F4",
                };
                var text = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(Glyphs, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 30, Brushes.White, 1.0);
                dc.DrawText(text, new Point(plate.X + (plate.Width - text.Width) / 2, plate.Y + (plate.Height - text.Height) / 2));
            }

            var dot = status.State switch
            {
                RecorderState.Recording => Color.FromRgb(0xFF, 0x4D, 0x6A),
                RecorderState.Starting or RecorderState.Error => Color.FromRgb(0xFB, 0x92, 0x3C),
                _ => Color.FromRgb(0x7A, 0x7A, 0x88),
            };
            dc.DrawEllipse(new SolidColorBrush(dot), null, new Point(20, 20), 9, 9);
        }

        var bitmap = new RenderTargetBitmap(Size, Size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
