using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Antarc;

/// <summary>A set of colours for the whole window. A colour may be several, separated by commas, that blend from top to bottom.</summary>
public sealed record Theme(bool Dark, string Frame, string Field, string Panel, string Sheet,
    string Ink, string Muted, string Accent, string Pick, string Warn, double Shine = 1, double Roundness = 1)
{
    /// <summary>See-through, so it works on every surface.</summary>
    public string Hover => Dark ? "#26FFFFFF" : "#1C22272A";
    /// <summary>The solid opposite of the text colour.</summary>
    public string Solid => Dark ? "#1D2023" : "#FFFFFF";

    public IEnumerable<(string Name, string Color)> Colors =>
    [
        (nameof(Frame), Frame), (nameof(Field), Field), (nameof(Panel), Panel), (nameof(Sheet), Sheet),
        (nameof(Ink), Ink), (nameof(Muted), Muted), (nameof(Accent), Accent), (nameof(Pick), Pick), (nameof(Warn), Warn), (nameof(Hover), Hover), (nameof(Solid), Solid)
    ];

    public void Fill(ResourceDictionary r)
    {
        foreach (var (name, color) in Colors) r[name] = Brush(color);
        // Glass catches the light: bright along the top left edge, fading, then a fainter glint at the bottom right.
        r["Rim"] = Edge(Dark ? "#B0FFFFFF" : "#FFFFFFFF", Dark ? "#1FFFFFFF" : "#2610203A", Dark ? "#66FFFFFF" : "#D9FFFFFF");
        r["Round"] = new CornerRadius(Math.Round(16 * Roundness));
    }

    Brush Edge(string from, string middle, string to)
    {
        Color C(string text)
        {
            var c = (Color)ColorConverter.ConvertFromString(text);
            c.A = (byte)Math.Min(255, c.A * Shine);
            return c;
        }
        var brush = new LinearGradientBrush([new(C(from), 0), new(C(middle), 0.45), new(C(middle), 0.6), new(C(to), 1)], new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        return brush;
    }

    public static Brush Brush(string color)
    {
        var stops = color.Split(',').Select(c => (Color)ColorConverter.ConvertFromString(c)).ToArray();
        Brush brush = stops.Length == 1 ? new SolidColorBrush(stops[0])
            : new LinearGradientBrush(new GradientStopCollection(stops.Select((c, i) => new GradientStop(c, i / (stops.Length - 1.0)))), 90);
        brush.Freeze();
        return brush;
    }
}

public static class Themes
{
    // Clear glass over whatever is behind the window. The tint is as thin as it can be with text still readable over pure white or
    // pure black, which the tests check. MakeGlass applies what you chose in Settings.
    //                   frame      field      panel      sheet      ink        muted      accent     pick       warn
    public static readonly Theme GlassDark = new(true,
                         "#A60A0D14", "#1CFFFFFF,#06FFFFFF", "#A00A0D14", "#AC0A0D14", "#FFFFFF", "#EEF2F9", "#FFFFFF", "#40808890", "#FFF0EC");
    public static readonly Theme GlassLight = new(false,
                         "#A8F4F7FC", "#80FFFFFF,#40FFFFFF", "#A8F4F7FC", "#B8F4F7FC", "#07090E", "#232833", "#07090E", "#2422272A", "#7A0F08");

    /// <summary>Colours for the glass itself, for its dark and its light shade. The swatch is what Settings shows.</summary>
    public static readonly (string Id, string Name, string Dark, string Light, string Swatch)[] Tints =
    [
        ("none", "None", "0A0D14", "F4F7FC", "#8C9196"),
        ("blue", "Blue", "081E5C", "D3E4FF", "#4A8CF0"),
        ("teal", "Teal", "002A33", "CBF3F1", "#2BA9A6"),
        ("green", "Green", "052B16", "D3F5D9", "#45A862"),
        ("pink", "Pink", "440A2E", "FFDDEB", "#E0609A"),
    ];

    /// <summary>Liquid glass with your choices. Menus lie over web pages, so they never get clearer than designed.
    /// Where Windows can't show what is behind the window, the glass is as solid as it gets.</summary>
    public static Theme MakeGlass(bool systemDark, GlassOptions o, bool seeThrough = true)
    {
        var dark = o.Shade == "dark" || o.Shade != "light" && systemDark;
        var tint = Tints.FirstOrDefault(t => t.Id == o.Tint);
        if (tint.Id == null) tint = Tints[0];
        double clear = seeThrough ? Math.Clamp(o.Clearness, 0, 100) : 0;
        const double Solid = 0.96, Clearest = 0.25;
        string Tinted(string color, bool menu = false)
        {
            var designed = Convert.ToInt32(color[1..3], 16) / 255.0 + (tint.Id == "none" ? 0 : 0.05); // colour lets more light through
            var a = clear <= 50 || menu ? Solid + (designed - Solid) * Math.Min(clear, 50) / 50 : designed + (Clearest - designed) * (clear - 50) / 50;
            return $"#{(int)Math.Round(a * 255):X2}{(dark ? tint.Dark : tint.Light)}";
        }
        var t = dark ? GlassDark : GlassLight;
        return t with { Frame = Tinted(t.Frame), Panel = Tinted(t.Panel), Sheet = Tinted(t.Sheet, true), Shine = Math.Clamp(o.Shine, 0, 100) / 50.0, Roundness = Math.Clamp(o.Roundness, 0, 100) / 100.0 };
    }
}
