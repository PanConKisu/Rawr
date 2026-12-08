using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Rawr.Controls;

public sealed class Avatar : Grid
{
    private readonly Ellipse _circle = new();
    private readonly TextBlock _label = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        FontWeight = FontWeights.SemiBold,
    };

    public Avatar()
    {
        Children.Add(_circle);
        Children.Add(_label);
        SizeChanged += (_, _) => _label.FontSize = Math.Max(8, ActualHeight * 0.42);
        Show(null, null);
    }

    public void Show(string? name, ImageSource? picture)
    {
        _label.ClearValue(TextBlock.FontFamilyProperty);
        if (name is null)
        {
            _circle.SetResourceReference(Shape.FillProperty, "SurfaceHoverBrush");
            _label.Text = "";
            _label.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            _label.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            return;
        }

        if (picture is not null)
        {
            _circle.Fill = new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
            _label.Text = string.Empty;
            return;
        }

        _circle.SetResourceReference(Shape.FillProperty, "AccentBrush");
        _label.Text = Initial(name);
        _label.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
    }

    public static string Initial(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length == 0 ? "?" : char.ToUpperInvariant(trimmed[0]).ToString();
    }
}
