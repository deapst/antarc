using System.Net;
using System.Text.RegularExpressions;

namespace Antarc;

/// <summary>Decides whether typed text is a web address or a Google search.</summary>
public static partial class Address
{
    public const string DefaultSearch = "https://www.google.com/search?q=%s";
    public static string SearchTemplate = DefaultSearch;

    // Things people search for that look like domains but are not real top-level domains.
    static readonly HashSet<string> FileEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "js","ts","jsx","tsx","txt","json","html","htm","css","exe","dll","pdf","doc","docx","xls","xlsx","ppt","pptx",
        "cs","cpp","xml","yml","yaml","png","jpg","jpeg","gif","svg","php","vue","csv","ini","cfg","log","bat","sql"
    };

    public readonly record struct Target(string Url, bool IsSearch, bool AssumedHttps);

    public static string SearchUrl(string words) => SearchTemplate.Replace("%s", Uri.EscapeDataString(words));

    public static Target? Resolve(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.Length == 0) return null;
        if (text[0] == '?')
        {
            var words = text[1..].Trim();
            return words.Length == 0 ? null : new(SearchUrl(words), true, false);
        }

        if (DrivePath().IsMatch(text) || text.StartsWith(@"\\"))
            return Uri.TryCreate(text, UriKind.Absolute, out var file) ? new(file.AbsoluteUri, false, false) : new(SearchUrl(text), true, false);

        var (host, hasPort, hasPath) = SplitHost(text);
        var isLocal = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
        if (!hasPort || host.Length == 0)
        {
            var scheme = Scheme().Match(text);
            if (scheme.Success)
            {
                var ok = scheme.Groups[1].Value.ToLowerInvariant() switch
                {
                    "http" or "https" => Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Host.Length > 0,
                    "file" => Uri.TryCreate(text, UriKind.Absolute, out _),
                    "about" or "edge" or "view-source" => !text.Any(char.IsWhiteSpace),
                    _ => false // javascript:, data: and the rest are searched for, never run
                };
                return ok ? new(text, false, false) : new(SearchUrl(text), true, false);
            }
        }

        if (!text.Any(char.IsWhiteSpace) && host.Length > 0 && !host.Contains('@'))
        {
            var isIp = Ipv4().IsMatch(host) && IPAddress.TryParse(host, out _) || host[0] == '[' && IPAddress.TryParse(host.Trim('[', ']'), out _);
            if (isLocal || isIp) return Valid("http://" + text, false) ?? new(SearchUrl(text), true, false);

            if (Uri.CheckHostName(host) == UriHostNameType.Dns)
            {
                var dot = host.TrimEnd('.').LastIndexOf('.');
                if (dot > 0)
                {
                    var ending = host.TrimEnd('.')[(dot + 1)..];
                    var real = ending.Length >= 2 && (ending.All(char.IsLetter) || ending.StartsWith("xn--", StringComparison.OrdinalIgnoreCase));
                    if (real && (hasPort || hasPath || !FileEndings.Contains(ending)) && Valid("https://" + text, true) is { } site) return site;
                }
                else if (hasPort || text.EndsWith('/') && text.IndexOf('/') == text.Length - 1)
                {
                    if (Valid("http://" + text, false) is { } local) return local; // a device on the home network, like "router/"
                }
            }
        }
        return new(SearchUrl(text), true, false);
    }

    static Target? Valid(string url, bool assumedHttps) =>
        Uri.TryCreate(url, UriKind.Absolute, out _) ? new(url, false, assumedHttps) : null;

    static (string Host, bool HasPort, bool HasPath) SplitHost(string text)
    {
        var end = text.IndexOfAny(['/', '?', '#']);
        var authority = end < 0 ? text : text[..end];
        var port = Port().Match(authority);
        return port.Success
            ? (authority[..port.Index], int.Parse(port.Groups[1].Value) is > 0 and <= 65535, end >= 0)
            : (authority, false, end >= 0);
    }

    /// <summary>The address one level up, or null at the top of a site.</summary>
    public static string? Up(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        if (u.Query.Length > 0 || u.Fragment.Length > 0) return u.GetLeftPart(UriPartial.Path);
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.Length == 0) return null;
        return u.GetLeftPart(UriPartial.Authority) + path[..(path.LastIndexOf('/') + 1)];
    }

    /// <summary>Splits a page address into the parts the bar shows bright and dim.</summary>
    public static (string Warning, string Host, string Path) Pretty(string url, bool badCertificate = false)
    {
        if (url.StartsWith("chrome-extension://")) return ("", "uBlock Origin Lite", "");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return ("", url, "");
        var host = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host;
        if (!u.IsDefaultPort) host += ":" + u.Port;
        var rest = u.PathAndQuery == "/" ? "" : u.PathAndQuery;
        return (badCertificate || u.Scheme == "http" && !u.IsLoopback ? "Not secure  " : "", host, rest);
    }

    [GeneratedRegex(@"^[A-Za-z]:[\\/]")] private static partial Regex DrivePath();
    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9+.\-]*):")] private static partial Regex Scheme();
    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){3}$")] private static partial Regex Ipv4();
    [GeneratedRegex(@":([0-9]{1,5})$")] private static partial Regex Port();
}
