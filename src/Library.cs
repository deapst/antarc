using System.IO;

namespace Antarc;

public sealed class Visit
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public int Count { get; set; }
    public DateTime Last { get; set; }
}

public sealed class Bookmark
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime Added { get; set; }
}

/// <summary>Your history, and bookmarks if they're turned on. Held in memory for instant search, saved shortly after a change.</summary>
public sealed class Library
{
    const int MaxVisits = 20000;
    readonly Dictionary<string, Visit> visits;
    readonly List<Bookmark> bookmarks;
    readonly object gate = new(), writing = new();
    int waiting;
    readonly Timer timer;
    bool visitsDirty, bookmarksDirty;

    public Library()
    {
        visits = [];
        foreach (var v in Store.Read<List<Visit?>>("history.json")) if (v?.Url != null) { v.Title ??= ""; visits[v.Url] = v; }
        bookmarks = Store.Read<List<Bookmark?>>("bookmarks.json").OfType<Bookmark>().Where(b => b.Url != null).ToList();
        foreach (var b in bookmarks) b.Title ??= "";
        timer = new Timer(_ => { waiting = 0; Flush(); });
    }

    static bool Recordable(string url) => url.StartsWith("http://") || url.StartsWith("https://") || url.StartsWith("file:");

    public void AddVisit(string url, string title)
    {
        if (!Recordable(url) || url.Length > 2000) return;
        lock (gate)
        {
            if (!visits.TryGetValue(url, out var v)) visits[url] = v = new Visit { Url = url };
            if (title.Length > 0) v.Title = title;
            v.Count++;
            v.Last = DateTime.UtcNow;
            if (visits.Count > MaxVisits)
                foreach (var old in visits.Values.OrderBy(x => x.Last).Take(MaxVisits / 10).ToList()) visits.Remove(old.Url);
            visitsDirty = true;
        }
        SaveSoon();
    }

    public void SetTitle(string url, string title)
    {
        lock (gate)
        {
            if (title.Length == 0 || !visits.TryGetValue(url, out var v) || v.Title == title) return;
            v.Title = title;
            visitsDirty = true;
        }
        SaveSoon();
    }

    /// <summary>This site has opened over https before.</summary>
    public bool KnowsHttps(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var start = $"https://{u.Authority}/";
        lock (gate) return visits.Keys.Any(k => k.StartsWith(start, StringComparison.OrdinalIgnoreCase));
    }

    public void RemoveVisit(string url) { lock (gate) visitsDirty |= visits.Remove(url); SaveSoon(); }
    public void ClearHistory() { lock (gate) { visits.Clear(); visitsDirty = true; } Flush(); }

    public bool IsBookmarked(string url) { lock (gate) return bookmarks.Any(b => b.Url == url); }

    public void AddBookmark(string url, string title)
    {
        lock (gate)
        {
            if (bookmarks.Any(b => b.Url == url)) return;
            bookmarks.Add(new Bookmark { Url = url, Title = title, Added = DateTime.UtcNow });
            bookmarksDirty = true;
        }
        SaveSoon();
    }

    public void RemoveBookmark(string url) { lock (gate) bookmarksDirty |= bookmarks.RemoveAll(b => b.Url == url) > 0; SaveSoon(); }

    public List<Bookmark> FindBookmarks(string text)
    {
        var words = Words(text);
        lock (gate) return bookmarks.Where(b => Matches(words, b.Title, b.Url)).OrderByDescending(b => b.Added).ToList();
    }

    public List<Visit> FindHistory(string text, int limit)
    {
        var words = Words(text);
        lock (gate) return visits.Values.Where(v => Matches(words, v.Title, v.Url)).OrderByDescending(v => v.Last).Take(limit).ToList();
    }

    /// <summary>Best matches for the address bar: bookmarked, frequent and recent pages first.</summary>
    public List<(string Url, string Title, bool Bookmarked)> Suggest(string text, int limit)
    {
        var words = Words(text);
        if (words.Length == 0) return [];
        lock (gate)
        {
            var found = new Dictionary<string, (string Title, bool Marked, double Score)>();
            foreach (var v in visits.Values)
                if (Matches(words, v.Title, v.Url)) found[v.Url] = (v.Title, false, Score(v, words[0]));
            if (Settings.Current.Bookmarks) foreach (var b in bookmarks)
                if (Matches(words, b.Title, b.Url))
                    found[b.Url] = (b.Title, true, (found.TryGetValue(b.Url, out var f) ? f.Score : HostBonus(b.Url, words[0])) + 2);
            return found.OrderByDescending(f => f.Value.Score).Take(limit).Select(f => (f.Key, f.Value.Title, f.Value.Marked)).ToList();
        }
    }

    /// <summary>Finishes a half-typed site name: "git" becomes "github.com" once you have been there.</summary>
    public string? CompleteHost(string typed)
    {
        if (typed.Length == 0 || typed.Any(c => !(char.IsLetterOrDigit(c) || c is '.' or '-'))) return null;
        lock (gate)
        {
            return visits.Values.Select(v => (v.Url, Score: Score(v, typed))).Concat((Settings.Current.Bookmarks ? bookmarks : []).Select(b => (b.Url, Score: 3.0)))
                .Select(x => (Host: HostOf(x.Url), x.Score))
                .Where(x => x.Host.Contains('.') && x.Host.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.Host).OrderByDescending(g => g.Sum(x => x.Score)).Select(g => g.Key).FirstOrDefault();
        }
    }

    static double Score(Visit v, string first)
    {
        var days = Math.Max(0, (DateTime.UtcNow - v.Last).TotalDays);
        return Math.Log2(v.Count + 1) * (1 / (1 + days / 14)) + HostBonus(v.Url, first) - Math.Min(v.Url.Length, 200) / 400.0;
    }

    static double HostBonus(string url, string first) => HostOf(url).StartsWith(first, StringComparison.OrdinalIgnoreCase) ? 4 : 0;

    static string HostOf(string url)
    {
        var start = url.IndexOf("://") + 3;
        if (start < 3) return "";
        var end = url.IndexOfAny(['/', '?', '#', ':'], start);
        var host = end < 0 ? url[start..] : url[start..end];
        return host.StartsWith("www.") ? host[4..] : host;
    }

    static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    static bool Matches(string[] words, string title, string url)
    {
        foreach (var w in words)
            if (!title.Contains(w, StringComparison.CurrentCultureIgnoreCase) && !url.Contains(w, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    // A save that is already on its way isn't put off, or a page that keeps changing its title would stop all saving.
    void SaveSoon() { if (Interlocked.Exchange(ref waiting, 1) == 0) timer.Change(2000, Timeout.Infinite); }

    public void Flush() { lock (writing) FlushNow(); } // one at a time, so an older copy can't land on top of a newer one

    void FlushNow()
    {
        List<Visit>? v = null;
        List<Bookmark>? b = null;
        lock (gate)
        {
            if (visitsDirty) v = visits.Values.Select(x => new Visit { Url = x.Url, Title = x.Title, Count = x.Count, Last = x.Last }).ToList();
            if (bookmarksDirty) b = [.. bookmarks];
            visitsDirty = bookmarksDirty = false;
        }
        try
        {
            if (b != null) Store.Write("bookmarks.json", b);
            if (v != null) Store.Write("history.json", v);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (gate) { visitsDirty |= v != null; bookmarksDirty |= b != null; } // try again after the next change
        }
    }
}
