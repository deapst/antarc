using System.IO;

namespace Antarc;

/// <summary>A tab as it is kept on disk. The icon is a small PNG in base64.</summary>
public sealed record SavedTab(string Url, string Title, string? Icon = null);

public sealed record SavedWindow(List<SavedTab> Tabs, int Active);

public sealed class SavedSession
{
    /// <summary>You closed Antarc yourself. False after a crash, a power cut or a Windows restart.</summary>
    public bool Closed { get; set; }
    /// <summary>Antarc closed to update itself, so these windows open again whatever Settings says.</summary>
    public bool Updating { get; set; }
    public List<SavedWindow> Windows { get; set; } = [];
    /// <summary>Tabs from the time before that were offered but not reopened yet.</summary>
    public List<SavedWindow> Earlier { get; set; } = [];
}

/// <summary>
/// Keeps the open tabs in tabs.json while Antarc runs, so they survive a crash. Closing Antarc normally removes them
/// again, unless Settings says to reopen them. Private windows are never passed in here.
/// </summary>
public static class Session
{
    const string Name = "tabs.json";

    /// <summary>Windows from last time that haven't been reopened.</summary>
    public static List<SavedWindow> Waiting { get; private set; } = [];
    public static int WaitingTabs => Waiting.Sum(w => w.Tabs.Count);
    /// <summary>The offer to reopen them has been on screen, so closing Antarc means "no thanks".</summary>
    public static bool Seen { get; set; }
    /// <summary>Set while Antarc closes to update itself.</summary>
    public static bool Updating { get; set; }
    static bool frozen;
    static List<SavedWindow> updated = [];

    public static void Load(bool reopen)
    {
        (frozen, Seen, Updating) = (false, false, false);
        var last = Store.Read<SavedSession>(Name);
        updated = last.Updating ? Clean(last.Windows ?? []) : [];
        if (last.Updating) Waiting = Clean(last.Earlier ?? []);
        else Waiting = last.Closed && !reopen ? [] : Clean((last.Windows ?? []).Concat(last.Earlier ?? []));
    }

    /// <summary>The windows to open at the start: the ones from before an update, or last time's if Settings says so.</summary>
    public static List<SavedWindow> TakeForStart(bool reopen)
    {
        var windows = updated;
        updated = [];
        return windows.Count > 0 ? windows : reopen ? Take() : [];
    }

    /// <summary>Hands over the waiting windows, once.</summary>
    public static List<SavedWindow> Take()
    {
        var all = Waiting;
        Waiting = [];
        return all;
    }

    public static void Save(IEnumerable<SavedWindow> windows, bool closed, bool reopen)
    {
        if (frozen) return;
        var now = new SavedSession { Closed = closed && reopen, Updating = Updating, Windows = closed && !reopen && !Updating ? [] : Clean(windows), Earlier = closed && Seen ? [] : Waiting };
        try
        {
            if (now.Windows.Count + now.Earlier.Count > 0) Store.Write(Name, now);
            else File.Delete(Store.PathOf(Name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Windows is shutting down: keep what was just saved, whatever closes next.</summary>
    public static void Freeze() => frozen = true;
    /// <summary>The shutdown was called off.</summary>
    public static void Unfreeze() => frozen = false;

    /// <summary>The last normal window closed but Antarc runs on for a private one, so the next normal window can still bring these back.</summary>
    public static void Keep(IEnumerable<SavedWindow> windows) => Waiting = Clean(windows);

    /// <summary>Drops anything that can't be opened again, and windows left with nothing.</summary>
    static List<SavedWindow> Clean(IEnumerable<SavedWindow?> windows)
    {
        static bool Opens(SavedTab? t) => t?.Url != null && Uri.TryCreate(t.Url, UriKind.Absolute, out var u) && u.Scheme is ("http" or "https" or "file");
        var result = new List<SavedWindow>();
        foreach (var w in windows)
        {
            if (w?.Tabs == null) continue;
            var tabs = w.Tabs.Where(Opens).ToList();
            if (tabs.Count == 0) continue;
            var active = w.Tabs.Take(Math.Max(0, w.Active)).Count(Opens);
            result.Add(new(tabs, Math.Min(active, tabs.Count - 1)));
        }
        return result;
    }
}
