using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Antarc;

/// <summary>
/// The copy of uBlock Origin Lite in the data folder. One version comes with Antarc, and newer ones come from uBlock's
/// official GitHub page. It always runs from the same folder, because the engine ties uBlock's own settings to it.
/// </summary>
public static class Ublock
{
    const string Latest = "https://api.github.com/repos/uBlockOrigin/uBOL-home/releases/latest";

    public static string Folder => Store.PathOf("ublock");
    static string Waiting => Store.PathOf("ublock.new");
    static string Old => Store.PathOf("ublock.old");

    static readonly SemaphoreSlim Gate = new(1);

    public static Version? Installed => VersionIn(Folder);
    /// <summary>What the engine has to have read: this version, in this folder.</summary>
    public static string Mark => $"{Installed} {Folder}";
    /// <summary>A downloaded version that starts the next time Antarc does.</summary>
    public static Version? Next => VersionIn(Waiting) is { } v && v > (Installed ?? new()) ? v : null;

    static Version? VersionIn(string folder)
    {
        try { using var s = File.OpenRead(Path.Combine(folder, "manifest.json")); return ReadManifest(s); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    static Version ReadManifest(Stream s)
    {
        try
        {
            using var json = JsonDocument.Parse(s);
            return Version.Parse(json.RootElement.GetProperty("version").GetString()!);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or ArgumentException or InvalidOperationException) { throw new InvalidDataException("Unreadable manifest", e); }
    }

    /// <summary>The version that came with Antarc.</summary>
    static (string File, Version Version)? Bundled()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "ublock");
        if (!Directory.Exists(folder)) return null;
        return Directory.GetFiles(folder, "uBOLite_*.edge.zip")
            .Select(f => (f, Version.TryParse(Path.GetFileName(f)["uBOLite_".Length..^".edge.zip".Length], out var v) ? v : null))
            .Where(x => x.Item2 != null).OrderByDescending(x => x.Item2).Select(x => ((string, Version)?)(x.f, x.Item2!)).FirstOrDefault();
    }

    /// <summary>Puts the newest version in place. Runs before the engine starts, while no file is in use.</summary>
    public static void Prepare()
    {
        try
        {
            var have = Installed ?? new Version();
            var bundled = Bundled();
            if (Next == null && bundled is { } b && b.Version > have) Unpack(b.File, b.Version);
            if (Next == null) return;
            if (Directory.Exists(Old)) Directory.Delete(Old, true);
            if (Directory.Exists(Folder)) Directory.Move(Folder, Old);
            try { Directory.Move(Waiting, Folder); }
            catch { if (!Directory.Exists(Folder) && Directory.Exists(Old)) Directory.Move(Old, Folder); throw; }
            if (Directory.Exists(Old)) Directory.Delete(Old, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { App.Log("uBlock could not be put in place: " + e.Message); }
    }

    /// <summary>Goes back to the version that came with Antarc, if a newer one doesn't start.</summary>
    public static bool Restore()
    {
        if (Bundled() is not { } b || Installed == b.Version) return false;
        if (Directory.Exists(Folder)) Directory.Delete(Folder, true);
        Prepare();
        return Installed == b.Version;
    }

    static void Unpack(string zip, Version expected)
    {
        var part = Waiting + ".part"; // renamed only once complete, so a half-unpacked copy is never used
        if (Directory.Exists(part)) Directory.Delete(part, true);
        using (var z = ZipFile.OpenRead(zip))
        {
            if (z.GetEntry("js/background.js") == null || z.GetEntry("manifest.json") is not { } m) throw new InvalidDataException("This isn't uBlock Origin Lite.");
            using (var s = m.Open()) if (ReadManifest(s) != expected) throw new InvalidDataException("The version doesn't match.");
            z.ExtractToDirectory(part);
        }
        if (Directory.Exists(Waiting)) Directory.Delete(Waiting, true);
        Directory.Move(part, Waiting);
    }

    /// <summary>Downloads a newer version if there is one, and checks it against the fingerprint GitHub publishes.</summary>
    public static async Task<bool> UpdateAsync(string latest = Latest)
    {
        await Gate.WaitAsync();
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3), MaxResponseContentBufferSize = 100_000_000 };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Antarc"); // GitHub refuses requests without a name
            string address, digest;
            Version version;
            try
            {
                using var release = JsonDocument.Parse(await http.GetStringAsync(latest));
                version = Version.Parse(release.RootElement.GetProperty("tag_name").GetString()!);
                var have = Next ?? Installed ?? new Version();
                if (version <= have) return false;
                var asset = release.RootElement.GetProperty("assets").EnumerateArray().First(a => a.GetProperty("name").GetString()!.EndsWith(".edge.zip"));
                address = asset.GetProperty("browser_download_url").GetString()!;
                digest = asset.GetProperty("digest").GetString()!;
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or ArgumentException or InvalidOperationException) { throw new InvalidDataException("Unexpected answer from GitHub", e); }

            var bytes = await http.GetByteArrayAsync(address);
            if (!digest.Equals("sha256:" + Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The download doesn't match its fingerprint.");
            var file = Store.PathOf("ublock.zip");
            try
            {
                await File.WriteAllBytesAsync(file, bytes);
                await Task.Run(() => Unpack(file, version));
            }
            finally { File.Delete(file); }
            return true;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Looks for a new version once a day while Antarc is open.</summary>
    public static async Task KeepFreshAsync()
    {
        for (var wait = TimeSpan.FromSeconds(30); ; wait = TimeSpan.FromHours(1))
        {
            await Task.Delay(wait);
            if (!Settings.Current.AdBlock || DateTime.UtcNow - Settings.Current.UblockChecked < TimeSpan.FromDays(1)) continue;
            try { await UpdateAsync(); Settings.Current.UblockChecked = DateTime.UtcNow; Settings.Save(); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { } // offline: try again in an hour
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { App.Log("uBlock was not updated: " + e.Message); }
        }
    }
}
