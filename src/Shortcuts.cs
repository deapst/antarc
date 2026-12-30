using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Input;

namespace Antarc;

public sealed record Command(string Id, string Group, string Text, params string[] Keys);

public readonly record struct Chord(ModifierKeys Modifiers, Key Key)
{
    static readonly Dictionary<string, Key> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Plus"] = Key.OemPlus, ["Minus"] = Key.OemMinus, ["["] = Key.OemOpenBrackets, ["]"] = Key.OemCloseBrackets,
        ["Esc"] = Key.Escape, ["PageUp"] = Key.PageUp, ["PageDown"] = Key.PageDown, ["Del"] = Key.Delete,
        ["NumPlus"] = Key.Add, ["NumMinus"] = Key.Subtract, [","] = Key.OemComma, ["."] = Key.OemPeriod, ["Enter"] = Key.Enter
    };

    public static bool TryParse(string? text, out Chord chord)
    {
        chord = default;
        if (text == null) return false;
        var mods = ModifierKeys.None;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        foreach (var p in parts[..^1])
            switch (p.ToLowerInvariant())
            {
                case "ctrl": mods |= ModifierKeys.Control; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                default: return false;
            }
        var name = parts[^1];
        if (name.Length == 0) return false;
        if (!Names.TryGetValue(name, out var key))
        {
            if (name.Length == 1 && char.IsAsciiDigit(name[0])) name = "D" + name;
            else if (name.Length > 1 && name.All(char.IsAsciiDigit)) return false;
            if (!Enum.TryParse(name, true, out key) || key == Key.None) return false;
        }
        // A bare letter would stop you typing it.
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0 && key is not (>= Key.F1 and <= Key.F24 or Key.Escape)) return false;
        chord = new Chord(mods, key);
        return true;
    }
}

/// <summary>Every command and its keys. Defaults follow Firefox; shortcuts.json overrides them.</summary>
public static class Shortcuts
{
    public static readonly Command[] All =
    [
        new("address", "Getting around", "Search or type an address", "Ctrl+L", "Alt+D", "F6", "Ctrl+K", "Ctrl+E"),
        new("back", "Getting around", "Back", "Alt+Left", "Ctrl+["),
        new("forward", "Getting around", "Forward", "Alt+Right", "Ctrl+]"),
        new("reload", "Getting around", "Reload", "F5", "Ctrl+R"),
        new("hardReload", "Getting around", "Reload, ignoring saved files", "Ctrl+F5", "Ctrl+Shift+R"),
        new("stop", "Getting around", "Stop loading", "Escape"),
        new("home", "Getting around", "Home page", "Alt+Home"),
        new("up", "Getting around", "Go up one level in the site", "Alt+Up"),
        new("openFile", "Getting around", "Open a file", "Ctrl+O"),

        new("newTab", "Tabs", "New tab", "Ctrl+T"),
        new("closeTab", "Tabs", "Close tab", "Ctrl+W", "Ctrl+F4"),
        new("reopenTab", "Tabs", "Reopen closed tab", "Ctrl+Shift+T"),
        new("nextTab", "Tabs", "Next tab", "Ctrl+Tab", "Ctrl+PageDown"),
        new("previousTab", "Tabs", "Previous tab", "Ctrl+Shift+Tab", "Ctrl+PageUp"),
        new("tab1", "Tabs", "Go to tab 1", "Ctrl+1"),
        new("tab2", "Tabs", "Go to tab 2", "Ctrl+2"),
        new("tab3", "Tabs", "Go to tab 3", "Ctrl+3"),
        new("tab4", "Tabs", "Go to tab 4", "Ctrl+4"),
        new("tab5", "Tabs", "Go to tab 5", "Ctrl+5"),
        new("tab6", "Tabs", "Go to tab 6", "Ctrl+6"),
        new("tab7", "Tabs", "Go to tab 7", "Ctrl+7"),
        new("tab8", "Tabs", "Go to tab 8", "Ctrl+8"),
        new("lastTab", "Tabs", "Go to the last tab", "Ctrl+9"),
        new("moveTabLeft", "Tabs", "Move tab left", "Ctrl+Shift+PageUp"),
        new("moveTabRight", "Tabs", "Move tab right", "Ctrl+Shift+PageDown"),
        new("moveTabStart", "Tabs", "Move tab to the start", "Ctrl+Shift+Home"),
        new("moveTabEnd", "Tabs", "Move tab to the end", "Ctrl+Shift+End"),
        new("mute", "Tabs", "Mute or unmute tab", "Ctrl+M"),
        new("searchTabs", "Tabs", "Search open tabs", "Ctrl+Shift+A"),
        new("recentTab", "Tabs", "Switch to the tab you were just on", "Alt+Q"),
        new("duplicateTab", "Tabs", "Duplicate tab", "Alt+U"),
        new("closeOthers", "Tabs", "Close all other tabs", "Alt+O"),

        new("newWindow", "Windows", "New window", "Ctrl+N"),
        new("privateWindow", "Windows", "New private window", "Ctrl+Shift+P"),
        new("openPrivately", "Windows", "Open this page in a private window", "Alt+I"),
        new("closeWindow", "Windows", "Close window", "Ctrl+Shift+W"),
        new("reopenWindow", "Windows", "Reopen closed window", "Ctrl+Shift+N"),
        new("fullscreen", "Windows", "Full screen", "F11"),
        new("hideBar", "Windows", "Hide or show the bar", "Alt+B"),
        new("quit", "Windows", "Quit", "Ctrl+Shift+Q"),

        new("find", "Page", "Find in page", "Ctrl+F"),
        new("findNext", "Page", "Next match", "F3", "Ctrl+G"),
        new("findPrevious", "Page", "Previous match", "Shift+F3", "Ctrl+Shift+G"),
        new("zoomIn", "Page", "Zoom in", "Ctrl+Plus", "Ctrl+Shift+Plus", "Ctrl+NumPlus"),
        new("zoomOut", "Page", "Zoom out", "Ctrl+Minus", "Ctrl+NumMinus"),
        new("zoomReset", "Page", "Normal size", "Ctrl+0", "Ctrl+NumPad0"),
        new("print", "Page", "Print", "Ctrl+P"),
        new("savePage", "Page", "Save page", "Ctrl+S"),
        new("screenshot", "Page", "Copy a screenshot of the page", "Ctrl+Shift+S"),
        new("pictureInPicture", "Page", "Pop the video out", "Ctrl+Shift+]"),
        new("copyAddress", "Page", "Copy the page address", "Alt+C"),
        new("pasteAndGo", "Page", "Paste and go", "Alt+V"),

        new("bookmark", "Bookmarks", "Bookmark this page, or remove it", "Ctrl+D"),
        new("bookmarkAll", "Bookmarks", "Bookmark all tabs", "Ctrl+Shift+D"),
        new("bookmarks", "Bookmarks", "Bookmarks", "Ctrl+B", "Ctrl+Shift+O", "Ctrl+Shift+B"),

        new("history", "History and privacy", "History", "Ctrl+H", "Ctrl+Shift+H"),
        new("clearData", "History and privacy", "Clear browsing data", "Ctrl+Shift+Delete"),
        new("downloads", "History and privacy", "Downloads", "Ctrl+J", "Ctrl+Shift+Y"),
        new("adBlock", "History and privacy", "Turn ad blocking on or off", "Alt+A"),
        new("blockOptions", "History and privacy", "uBlock options", "Alt+L"),

        new("settings", "Tools", "Settings", "Ctrl+,"),
        new("help", "Tools", "Keyboard shortcuts", "F1"),
        new("editShortcuts", "Tools", "Edit shortcuts", "Alt+S"),
        new("devTools", "Tools", "Developer tools", "F12", "Ctrl+Shift+I", "Ctrl+Shift+C", "Ctrl+Shift+K"),
        new("viewSource", "Tools", "View page source", "Ctrl+U"),
        new("taskManager", "Tools", "Memory and CPU used by each tab", "Shift+Escape")
    ];

    /// <summary>Commands that no longer exist, so an older shortcuts.json isn't reported as wrong.</summary>
    static readonly HashSet<string> Retired = ["nextTheme"];

    /// <summary>The commands in use now. While bookmarks are off, their keys go to the website instead.</summary>
    public static IEnumerable<Command> Available => All.Where(c => IsAvailable(c.Id));
    static bool IsAvailable(string id) => Settings.Current.Bookmarks || id is not ("bookmark" or "bookmarkAll" or "bookmarks");

    static Dictionary<Chord, string> map = [];
    static Dictionary<string, string[]> keys = [];

    public static string? Find(Chord chord) => map.GetValueOrDefault(chord) is { } id && IsAvailable(id) ? id : null;
    public static string[] KeysFor(string id) => keys.GetValueOrDefault(id, []);
    public static string FirstKey(string id) => KeysFor(id).FirstOrDefault() ?? "";

    /// <summary>The letters that do something in the browser when pressed with only Alt.</summary>
    public static string AltLetters => string.Concat(map.Keys.Where(c => c.Modifiers == ModifierKeys.Alt && c.Key is >= Key.A and <= Key.Z).Select(c => c.Key.ToString().ToLowerInvariant()));

    /// <summary>Applies the defaults plus the user's changes. Returns what is wrong with them, if anything.</summary>
    public static List<string> Apply(string? json)
    {
        var problems = new List<string>();
        Dictionary<string, string[]?>? custom = null;
        if (json != null)
            try { custom = JsonSerializer.Deserialize<Dictionary<string, string[]?>>(json, Store.Json); }
            catch (JsonException e) { problems.Add($"shortcuts.json has a mistake on line {(e.LineNumber ?? 0) + 1}, so the default keys are in use."); }

        var newMap = new Dictionary<Chord, string>();
        var newKeys = new Dictionary<string, string[]>();
        // Keys the user picked win over a default that uses the same keys.
        foreach (var userPass in new[] { true, false })
            foreach (var c in All)
            {
                var isUser = custom != null && custom.TryGetValue(c.Id, out var own) && own != null && !own.SequenceEqual(c.Keys);
                if (isUser != userPass) continue;
                var good = new List<string>();
                foreach (var k in isUser ? custom![c.Id]! : c.Keys)
                {
                    if (!Chord.TryParse(k, out var chord)) problems.Add($"\"{k}\" for {c.Id} isn't a usable shortcut.");
                    else if (newMap.TryAdd(chord, c.Id)) good.Add(k);
                    else if (isUser) problems.Add($"\"{k}\" is set for both {newMap[chord]} and {c.Id}.");
                }
                newKeys[c.Id] = [.. good];
            }
        foreach (var id in custom?.Keys.Where(k => !Retired.Contains(k) && All.All(c => c.Id != k)) ?? []) problems.Add($"There is no command called \"{id}\".");
        (map, keys) = (newMap, newKeys);
        return problems;
    }

    /// <summary>An older file rewritten for today's commands with the user's keys kept, or null if it's already up to date.</summary>
    public static string? Tidy(string json)
    {
        try
        {
            var custom = JsonSerializer.Deserialize<Dictionary<string, string[]?>>(json, Store.Json);
            // A short file is one you wrote yourself. A long one is ours, and should list new commands too.
            var behind = custom?.Count > All.Length / 2 && All.Any(c => !custom.ContainsKey(c.Id));
            return custom != null && (behind || custom.Keys.Any(Retired.Contains)) ? FileFor(c => custom.GetValueOrDefault(c.Id) ?? c.Keys) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Once at startup, before anything watches the file. The old version is kept next to it.</summary>
    public static void TidyFile()
    {
        var path = Store.PathOf("shortcuts.json");
        try
        {
            if (!File.Exists(path) || Tidy(File.ReadAllText(path)) is not { } text) return;
            File.Copy(path, path + ".old", true);
            Store.WriteText("shortcuts.json", text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static List<string> Load()
    {
        var path = Store.PathOf("shortcuts.json");
        try
        {
            if (!File.Exists(path)) Store.WriteText("shortcuts.json", DefaultFile());
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return Apply(reader.ReadToEnd());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return map.Count == 0 ? Apply(null) : []; }
    }

    public static string DefaultFile() => FileFor(c => c.Keys);

    static string FileFor(Func<Command, string[]> keysOf)
    {
        var s = new StringBuilder("""
            // Antarc keyboard shortcuts. Change the keys, then save: they work right away.
            // Give a command several shortcuts by separating them with commas, or [] for none.
            // Delete this file and restart Antarc to get the defaults back.
            {

            """);
        var group = "";
        foreach (var c in All)
        {
            if (c.Group != group) s.Append(group == "" ? "" : "\n").Append($"  // {group = c.Group}\n");
            s.Append($"  \"{c.Id}\": [{string.Join(", ", keysOf(c).Select(k => JsonSerializer.Serialize(k, Store.Json)))}], // {c.Text}\n");
        }
        return s.Append("}\n").ToString();
    }
}
