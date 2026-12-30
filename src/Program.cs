using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Antarc;

public static class Program
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Splits off the page Windows asked for. Links come from other apps, so nothing in one may count as an option.</summary>
    public static (List<string> Options, string? Page) Arguments(string[] args)
    {
        var at = Array.IndexOf(args, "--open");
        if (at < 0) return (args.ToList(), null);
        var page = string.Join(" ", args.Skip(at + 1)).Trim();
        return (args.Take(at).ToList(), page.Length == 0 || page.StartsWith('-') ? null : page);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        var (list, page) = Arguments(args);
        if (list.Contains("--register")) { DefaultBrowser.Register(Environment.ProcessPath!); return 0; }
        var data = list.IndexOf("--data"); // a separate data folder, used for testing
        if (data >= 0 && data + 1 < list.Count)
        {
            Store.Dir = Path.GetFullPath(list[data + 1]);
            list.RemoveRange(data, 2);
        }
        if (page != null) list.Add(page);
        // Made complete here, because a copy that is already running has a different current folder.
        list = list.Select(a => !a.StartsWith('-') && File.Exists(a) ? Path.GetFullPath(a) : a).ToList();

        // One running copy per data folder: a second launch opens its page in the first.
        var id = "Antarc-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((Environment.UserName + Store.Dir).ToLowerInvariant())))[..16];
        using var mutex = new Mutex(true, id, out var first);
        if (!first)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", id, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                pipe.Connect(5000);
                AllowSetForegroundWindow(-1);
                pipe.Write(JsonSerializer.SerializeToUtf8Bytes(list));
                return 0;
            }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return 1; }
        }

        while (OldName.Waiting(Store.Dir) is { } old && !OldName.Move(old, Store.Dir))
            if (MessageBox.Show("Sliver is now called Antarc. Close all Sliver windows, then choose OK to bring your history, cookies and settings over.", "Antarc",
                MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return 1;

        var app = new App { StartArgs = list, PipeName = id };
        app.InitializeComponent();
        return app.Run();
    }
}
