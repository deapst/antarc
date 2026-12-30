using System.Globalization;
using System.Windows.Data;

namespace Antarc;

public enum RowKind { Search, Site, History, Bookmark, Tab }

/// <summary>One line in the list under the address bar.</summary>
public sealed record Row(RowKind Kind, string Title, string Detail, string Url, Tab? Tab = null, bool AssumedHttps = false)
{
    public string Glyph => Kind switch
    {
        RowKind.Search => "\uE721", RowKind.Site => "\uE774", RowKind.History => "\uE81C", RowKind.Bookmark => "\uE735", _ => "\uE737"
    };
    public bool CanRemove => Kind is RowKind.History or RowKind.Bookmark;
}

public sealed class NotNull : IValueConverter
{
    public static readonly NotNull Instance = new();
    public object Convert(object? value, Type t, object p, CultureInfo c) => value != null;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Leaves the page margin free on both sides, however narrow the window is.</summary>
public sealed class Inset : IValueConverter
{
    public static readonly Inset Instance = new();
    public object Convert(object? value, Type t, object p, CultureInfo c) => Math.Max(200, (value is double d ? d : 0) - 80);
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}
