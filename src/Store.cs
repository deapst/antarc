using System.IO;
using System.Text.Json;

namespace Antarc;

/// <summary>JSON files in the data folder, written so a crash can't leave one half-saved.</summary>
public static class Store
{
    public static string Dir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Antarc");

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static readonly object Gate = new();

    public static string PathOf(string name) => Path.Combine(Dir, name);

    public static T Read<T>(string name) where T : new()
    {
        var path = PathOf(name);
        if (!File.Exists(path)) return new T();
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            // Keep the unreadable file so nothing is lost when we next save.
            try { File.Copy(path, path + ".damaged", true); } catch { }
            return new T();
        }
    }

    public static void Write<T>(string name, T value) => WriteText(name, JsonSerializer.Serialize(value, Json));

    public static void WriteText(string name, string text)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Dir);
            var path = PathOf(name);
            File.WriteAllText(path + ".new", text);
            File.Move(path + ".new", path, true);
        }
    }
}

/// <summary>How Liquid glass looks. Numbers go from 0 to 100, and 50 is how it was designed, except that full roundness is.</summary>
public sealed record GlassOptions
{
    /// <summary>"windows", "dark" or "light".</summary>
    public string Shade { get; set; } = "windows";
    /// <summary>The id of one of Themes.Tints.</summary>
    public string Tint { get; set; } = "none";
    public bool Blur { get; set; } = true;
    public int Clearness { get; set; } = 50;
    public int Shine { get; set; } = 50;
    public int Roundness { get; set; } = 100;
}

public sealed class Settings
{
    public bool AdBlock { get; set; } = true;
    /// <summary>When Antarc last looked for a new version of uBlock.</summary>
    public DateTime UblockChecked { get; set; }
    /// <summary>When Antarc last looked for a new version of itself, and the newer version it found.</summary>
    public DateTime UpdateChecked { get; set; }
    public string? UpdateFound { get; set; }
    /// <summary>The version of uBlock whose lists the engine has read, and the folder it read them from.</summary>
    public string? UblockLoaded { get; set; }
    public bool BlockPopups { get; set; } = true;
    /// <summary>Reopen the tabs from last time at the start.</summary>
    public bool ReopenTabs { get; set; }
    /// <summary>Show bookmarks: the star, the menu entry, suggestions and shortcuts. Off hides them but keeps bookmarks.json.</summary>
    public bool Bookmarks { get; set; }
    /// <summary>Offer to save passwords. The engine keeps them, encrypted for this Windows account.</summary>
    public bool SavePasswords { get; set; } = true;
    public GlassOptions Glass { get; set; } = new();
    public string Home { get; set; } = "https://www.google.com/";
    public string Search { get; set; } = Address.DefaultSearch;
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 820;
    public bool Maximized { get; set; }

    public static Settings Current { get; private set; } = new();

    public static void Load()
    {
        Current = Store.Read<Settings>("settings.json");
        Current.Glass ??= new();
        if (Current.Search.Contains("%s") && Current.Search.StartsWith("http")) Address.SearchTemplate = Current.Search;
    }

    public static void Save()
    {
        try { Store.Write("settings.json", Current); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
