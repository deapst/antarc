using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Antarc;

/// <summary>
/// Blocks ads and trackers. Normal windows run uBlock Origin Lite. The engine doesn't run extensions in private windows,
/// so there each request is checked here against uBlock's lists instead.
/// </summary>
public static class Blocker
{
    static Task? install;
    static Task<BlockRules>? rules;
    static CoreWebView2BrowserExtension? extension;

    /// <summary>uBlock's own options page, or null while uBlock isn't running.</summary>
    public static string? OptionsPage => extension is { IsEnabled: true } x ? $"chrome-extension://{x.Id}/dashboard.html" : null;

    /// <summary>Called for every new tab. Only the first one does any work in normal windows.</summary>
    public static async Task AttachAsync(CoreWebView2 core, bool isPrivate)
    {
        if (!isPrivate) { await (install ??= InstallAsync(core.Profile)); return; }
        var lists = await (rules ??= Task.Run(() => BlockRules.Read(Ublock.Folder)));
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) =>
        {
            if (!Settings.Current.AdBlock || !Uri.TryCreate(core.Source, UriKind.Absolute, out var page) || !page.Scheme.StartsWith("http")) return;
            // The page itself always loads; only what it pulls in is checked.
            if (e.ResourceContext == CoreWebView2WebResourceContext.Document && !IsFrame(e.Request)) return;
            if (lists.ShouldBlock(e.Request.Uri, page.Host)) e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked", "");
        };
    }

    static bool IsFrame(CoreWebView2WebResourceRequest r)
    {
        try { return r.Headers.Contains("Sec-Fetch-Dest") && r.Headers.GetHeader("Sec-Fetch-Dest") is "iframe" or "frame"; }
        catch (Exception) { return false; }
    }

    static async Task InstallAsync(CoreWebView2Profile profile)
    {
        try
        {
            var all = await profile.GetBrowserExtensionsAsync();
            if (all.FirstOrDefault(x => x.Name == "Sliver ad blocker") is { } own) // what the browser used before uBlock
            {
                await own.RemoveAsync();
                File.Delete(Store.PathOf("filters.txt"));
                if (Directory.Exists(Store.PathOf("blocker"))) Directory.Delete(Store.PathOf("blocker"), true);
            }
            extension = all.FirstOrDefault(x => x.Name.StartsWith("uBlock Origin Lite"));
            // Adding it again after an update makes the engine read the new lists. uBlock's own settings are kept.
            if (extension == null || Settings.Current.UblockLoaded != Ublock.Mark)
            {
                try { extension = await profile.AddBrowserExtensionAsync(Ublock.Folder); }
                catch (Exception e)
                {
                    App.Log($"uBlock {Ublock.Installed} did not start: {e.Message}");
                    if (!await Task.Run(Ublock.Restore)) throw;
                    extension = await profile.AddBrowserExtensionAsync(Ublock.Folder);
                }
                Settings.Current.UblockLoaded = Ublock.Mark;
                Settings.Save();
            }
            if (extension.IsEnabled != Settings.Current.AdBlock) await extension.EnableAsync(Settings.Current.AdBlock);
        }
        catch (Exception e)
        {
            extension = null;
            App.Log("Ad blocker could not start: " + e.Message);
        }
    }

    /// <summary>Forget the engine after it crashed, so the next tab sets blocking up again.</summary>
    public static void Reset() { install = null; extension = null; }

    public static async Task SetEnabledAsync(bool on)
    {
        Settings.Current.AdBlock = on;
        Settings.Save();
        if (install != null) await install;
        if (extension != null) await extension.EnableAsync(on);
    }
}

/// <summary>
/// The part of uBlock's lists that can be decided from an address alone: whole domains, addresses that start a certain way,
/// script names, and the exceptions sites need to work. Hiding empty ad boxes on the page needs uBlock itself.
/// </summary>
public sealed class BlockRules
{
    readonly HashSet<string> domains = [], scripts = [];
    readonly Dictionary<string, List<string>> paths = [];
    readonly Dictionary<string, List<(string Path, HashSet<string> Sites)>> allowed = [];

    public int Count => domains.Count + scripts.Count + paths.Sum(p => p.Value.Count);

    /// <summary>Reads the lists that uBlock has switched on from the start.</summary>
    public static BlockRules Read(string folder)
    {
        var all = new BlockRules();
        try
        {
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "manifest.json")));
            foreach (var list in manifest.RootElement.GetProperty("declarative_net_request").GetProperty("rule_resources").EnumerateArray())
                if (list.GetProperty("enabled").GetBoolean()) all.Add(File.ReadAllBytes(Path.Combine(folder, list.GetProperty("path").GetString()!.TrimStart('/'))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            App.Log("uBlock's lists could not be read for private windows: " + e.Message);
        }
        return all;
    }

    public void Add(ReadOnlyMemory<byte> json)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var rule in doc.RootElement.EnumerateArray())
        {
            var c = rule.GetProperty("condition");
            var type = rule.GetProperty("action").GetProperty("type").GetString();
            var start = c.TryGetProperty("urlFilter", out var f) ? Start(f.GetString()!, type == "allow") : null;
            // Rules with any other condition are left out, because blocking too much would break sites.
            if (type == "block" && c.EnumerateObject().All(p => p.NameEquals("requestDomains") || p.NameEquals("domainType") && p.Value.ValueEquals("thirdParty")))
                domains.UnionWith(Strings(c, "requestDomains"));
            else if (type == "block" && start is { } b && c.EnumerateObject().All(p => p.NameEquals("urlFilter") || p.NameEquals("domainType") && p.Value.ValueEquals("thirdParty")))
            {
                if (b.Path.Length == 0) domains.Add(b.Host);
                else List(paths, b.Host).Add(b.Path);
            }
            else if (type == "block" && start == null && f.ValueKind == JsonValueKind.String && ScriptName(f.GetString()!) is { } name && c.EnumerateObject().Count() == 1) scripts.Add(name);
            else if (type == "allow" && c.TryGetProperty("initiatorDomains", out _))
            {
                var sites = Strings(c, "initiatorDomains").ToHashSet();
                if (start is { } a) List(allowed, a.Host).Add((a.Path, sites));
                else if (!c.TryGetProperty("urlFilter", out _)) foreach (var d in Strings(c, "requestDomains")) List(allowed, d).Add(("", sites));
            }
        }
    }

    static IEnumerable<string> Strings(JsonElement e, string name) => e.TryGetProperty(name, out var a) ? a.EnumerateArray().Select(x => x.GetString()!) : [];

    static List<T> List<T>(Dictionary<string, List<T>> map, string key) => map.TryGetValue(key, out var list) ? list : map[key] = [];

    /// <summary>Splits "||host/path". A path with wildcards is cut short for an exception, and refused for a block.</summary>
    static (string Host, string Path)? Start(string filter, bool exception)
    {
        if (!filter.StartsWith("||")) return null;
        var text = filter[2..].ToLowerInvariant();
        var end = text.IndexOfAny(['/', '^', '*', ':', '?', '|']);
        if (end <= 0 || !text[..end].Contains('.') || text[end - 1] == '.') return null;
        var path = text[end..];
        if (path == "^") return (text[..end], "");
        if (path[0] != '/') return exception && path[0] == '^' ? (text[..end], "") : null;
        var wild = path.IndexOfAny(['*', '^', '|']);
        if (wild < 0 || wild == path.Length - 1 && path[wild] == '*') return (text[..end], path.TrimEnd('*'));
        return exception ? (text[..end], path[..wild]) : null;
    }

    /// <summary>"/tracker.js" means a script with that name on any site.</summary>
    static string? ScriptName(string filter) =>
        filter[0] == '/' && filter.EndsWith(".js", StringComparison.OrdinalIgnoreCase) && filter.IndexOfAny(['/', '*', '^', '|', '?'], 1) < 0 ? filter[1..].ToLowerInvariant() : null;

    static IEnumerable<string> Parents(string host)
    {
        for (var d = host; ;)
        {
            yield return d;
            var dot = d.IndexOf('.');
            if (dot < 0) yield break;
            d = d[(dot + 1)..];
        }
    }

    public bool ShouldBlock(string url, string pageHost)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "ws" or "wss")) return false;
        var path = u.PathAndQuery.ToLowerInvariant();
        var hosts = Parents(u.Host).ToArray();
        // A site's own domain is never blocked while you are on it, only addresses inside it.
        var hit = hosts.Any(d => domains.Contains(d) && pageHost != d && !pageHost.EndsWith("." + d))
            || scripts.Contains(u.AbsolutePath[(u.AbsolutePath.LastIndexOf('/') + 1)..].ToLowerInvariant())
            || hosts.Any(d => paths.TryGetValue(d, out var starts) && starts.Any(s => path.StartsWith(s, StringComparison.Ordinal)));
        return hit && !hosts.Any(d => allowed.TryGetValue(d, out var ok) && ok.Any(a => path.StartsWith(a.Path, StringComparison.Ordinal) && Parents(pageHost).Any(a.Sites.Contains)));
    }
}
