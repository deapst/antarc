using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Antarc;

public enum UpdateStep { None, Available, Downloading, Ready }

/// <summary>
/// Looks for a new version of Antarc on its GitHub page once a day. Nothing is downloaded until you ask, and the installer
/// only runs if it matches the fingerprint GitHub publishes for it. Everything here runs on the window thread.
/// </summary>
public static class Updater
{
    const string Latest = "https://api.github.com/repos/deapst/antarc/releases/latest";
    public const string Page = "https://github.com/deapst/antarc/releases/latest";
    const string Installer = "AntarcSetup.exe";

    public sealed record Release(Version Version, string Address, string Digest);

    public static Version Current { get; } = Short(typeof(Updater).Assembly.GetName().Version!);
    public static UpdateStep Step { get; private set; }
    public static Version? Found { get; private set; }
    public static int Percent { get; private set; }
    public static event Action? Changed;

    static string Folder => Store.PathOf("update");
    public static string File => Path.Combine(Folder, Installer);
    static string? ready; // the fingerprint of the installer that waits

    static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Antarc");
    /// <summary>The installer always updates the installed copy, so a copy that runs from elsewhere can't use it.</summary>
    public static bool CanInstall => string.Equals(Path.GetDirectoryName(Environment.ProcessPath), Home, StringComparison.OrdinalIgnoreCase);

    static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    static void Set(UpdateStep step, int percent = 0)
    {
        if (step == Step && percent == Percent) return;
        (Step, Percent) = (step, percent);
        Changed?.Invoke();
    }

    public static void Start()
    {
        // Found earlier but not installed yet.
        if (Version.TryParse(Settings.Current.UpdateFound, out var v) && v > Current) { Found = v; Set(UpdateStep.Available); }
        _ = KeepFreshAsync();
    }

    static async Task KeepFreshAsync()
    {
        for (var wait = TimeSpan.FromSeconds(15); ; wait = TimeSpan.FromHours(1))
        {
            await Task.Delay(wait);
            if (Step == UpdateStep.None) CleanUp();
            if (Step >= UpdateStep.Downloading || DateTime.UtcNow - Settings.Current.UpdateChecked < TimeSpan.FromDays(1)) continue;
            try { await CheckAsync(); }
            catch (Exception e) when (IsOffline(e)) { } // try again in an hour
            catch (InvalidDataException e) { App.Log("Looking for an update failed: " + e.Message); }
        }
    }

    public static bool IsOffline(Exception e) => e is HttpRequestException or OperationCanceledException or HttpIOException;

    /// <summary>Removes the installer once its version is running.</summary>
    static void CleanUp()
    {
        try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>True if there is a newer version.</summary>
    public static async Task<bool> CheckAsync()
    {
        if (Step >= UpdateStep.Downloading) return true;
        var release = await AskAsync(Latest);
        if (Step >= UpdateStep.Downloading) return true; // you started it meanwhile
        Found = release.Version > Current ? release.Version : null;
        (Settings.Current.UpdateChecked, Settings.Current.UpdateFound) = (DateTime.UtcNow, Found?.ToString());
        Settings.Save();
        Set(Found == null ? UpdateStep.None : UpdateStep.Available);
        return Found != null;
    }

    static HttpClient Client()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Antarc"); // GitHub refuses requests without a name
        return http;
    }

    public static async Task<Release> AskAsync(string latest)
    {
        using var http = Client();
        var answer = await http.GetStringAsync(latest);
        try
        {
            using var json = JsonDocument.Parse(answer);
            var version = Short(Version.Parse(json.RootElement.GetProperty("tag_name").GetString()!.TrimStart('v')));
            var asset = json.RootElement.GetProperty("assets").EnumerateArray().First(a => a.GetProperty("name").GetString() == Installer);
            var digest = asset.GetProperty("digest").GetString();
            if (digest?.StartsWith("sha256:") != true) throw new InvalidDataException("The release has no fingerprint.");
            return new(version, asset.GetProperty("browser_download_url").GetString()!, digest["sha256:".Length..]);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or ArgumentException or InvalidOperationException) { throw new InvalidDataException("Unexpected answer from GitHub", e); }
    }

    /// <summary>Downloads the newest installer, unless a finished copy is still there from before.</summary>
    public static async Task DownloadAsync()
    {
        if (Step != UpdateStep.Available) return;
        Set(UpdateStep.Downloading);
        try
        {
            var release = await AskAsync(Latest);
            if (release.Version <= Current) { Found = null; Set(UpdateStep.None); return; }
            Found = release.Version;
            var progress = new Progress<int>(p => { if (Step == UpdateStep.Downloading) Set(UpdateStep.Downloading, p); }); // made here, so it reports on this thread
            await Task.Run(() => FetchAsync(release, progress));
            ready = release.Digest;
            Set(UpdateStep.Ready);
        }
        catch { Set(UpdateStep.Available); throw; }
    }

    public static async Task FetchAsync(Release release, IProgress<int> progress)
    {
        if (Matches(release.Digest)) return;
        Directory.CreateDirectory(Folder);
        var part = File + ".part"; // renamed only once it is complete and checked
        try
        {
            using var http = Client();
            using var stalled = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var answer = await http.GetAsync(release.Address, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
            answer.EnsureSuccessStatusCode();
            var total = answer.Content.Headers.ContentLength ?? 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var from = await answer.Content.ReadAsStreamAsync(stalled.Token))
            await using (var to = System.IO.File.Create(part))
            {
                var buffer = new byte[1 << 17];
                long done = 0;
                for (int n; (n = await from.ReadAsync(buffer, stalled.Token)) > 0;)
                {
                    stalled.CancelAfter(TimeSpan.FromSeconds(30));
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), stalled.Token);
                    done += n;
                    if (total > 0) progress.Report((int)(done * 100 / total));
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The download doesn't match its fingerprint.");
            System.IO.File.Move(part, File, true);
        }
        finally { System.IO.File.Delete(part); }
    }

    static bool Matches(string digest)
    {
        try { using var s = System.IO.File.OpenRead(File); return Convert.ToHexString(SHA256.HashData(s)).Equals(digest, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The waiting installer is still the file that was checked. If not, it has to be downloaded again.</summary>
    public static bool StillGood()
    {
        if (Step == UpdateStep.Ready && ready != null && Matches(ready)) return true;
        if (Step == UpdateStep.Ready) Set(UpdateStep.Available);
        return false;
    }
}
