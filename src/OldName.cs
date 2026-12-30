using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Antarc;

/// <summary>Antarc was called Sliver until the end of 2026. This brings the old data folder over once.</summary>
public static class OldName
{
    /// <summary>The old data folder next to this one, if it still has to be moved.</summary>
    public static string? Waiting(string dir)
    {
        var old = Path.Combine(Path.GetDirectoryName(dir) ?? "", "Sliver");
        if (!Path.GetFileName(dir).Equals("Antarc", StringComparison.OrdinalIgnoreCase)) return null;
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) return null;
        return File.Exists(Path.Combine(old, "settings.json")) || File.Exists(Path.Combine(old, "shortcuts.json")) ? old : null;
    }

    /// <summary>Moves everything in one step, or nothing at all. False means the old browser still has it open.</summary>
    public static bool Move(string old, string dir, int patience = 4000)
    {
        for (var watch = System.Diagnostics.Stopwatch.StartNew(); ;)
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir); // only ever an empty one
                Directory.Move(old, dir);
                break;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (watch.ElapsedMilliseconds >= patience) return false;
                Thread.Sleep(200); // the engine lets go a moment after the last window closes
            }

        // The engine files uBlock's own settings under a name made from the folder uBlock is in.
        foreach (var kind in new[] { "Local Extension Settings", "DNR Extension Rules" })
            try
            {
                var place = Path.Combine(dir, "engine", "EBWebView", "Default", kind);
                var (from, to) = (Path.Combine(place, ExtensionId(Path.Combine(old, "ublock"))), Path.Combine(place, ExtensionId(Path.Combine(dir, "ublock"))));
                if (Directory.Exists(from) && !Directory.Exists(to)) Directory.Move(from, to);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { App.Log("uBlock's settings were not moved: " + e.Message); }
        return true;
    }

    public static string ExtensionId(string folder) =>
        string.Concat(Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(folder)))[..32].Select(c => (char)('a' + Convert.ToInt32(c.ToString(), 16))));
}
