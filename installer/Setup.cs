// Antarc's installer and uninstaller. Built by build.ps1 with the C# compiler that is part of Windows, so it runs on any
// Windows 10 or 11 PC without anything else installed. With the app packed inside it installs; without it, it uninstalls.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Antarc Setup")]
[assembly: AssemblyProduct("Antarc")]

static class Setup
{
    const string AppsKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Antarc";
    const string ListName = "installed-files.txt";
    const string EngineDownload = "https://go.microsoft.com/fwlink/p/?LinkId=2124703"; // Microsoft's own WebView2 installer

    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Target = Path.Combine(Local, @"Programs\Antarc");
    public static readonly string Data = Path.Combine(Local, "Antarc");
    static readonly string Menu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Antarc");
    static readonly string DesktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Antarc.lnk");

    // The browser was called Sliver until the end of 2026. Installing Antarc replaces that; Antarc itself moves the data.
    static readonly string OldTarget = Path.Combine(Local, @"Programs\Sliver");
    static readonly string OldData = Path.Combine(Local, "Sliver");
    static readonly string OldMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Sliver");
    static readonly string OldDesktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Sliver.lnk");
    const string OldAppsKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Sliver";
    public static bool HasOld { get { return Listed(OldTarget).Length > 0; } }

    // The version is compiled in by build.ps1, from src\Antarc.csproj.
    static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

    static string Exe { get { return Path.Combine(Target, "Antarc.exe"); } }

    [STAThread]
    static int Main(string[] args)
    {
        var quiet = args.Contains("/quiet");
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.zip"))
        {
            var installing = payload != null;
            // The uninstaller can't delete itself while it runs, so it carries on from a copy in the temporary folder.
            if (!installing && !args.Contains("/copied"))
            {
                if (quiet && Running() != null) return 2;
                var copy = Path.Combine(Path.GetTempPath(), "AntarcUninstall-" + Guid.NewGuid().ToString("N") + ".exe");
                File.Copy(Assembly.GetExecutingAssembly().Location, copy);
                Process.Start(new ProcessStartInfo(copy, "/copied" + (quiet ? " /quiet" : "")) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
                return 0; // not waiting for the copy, which has to delete this file
            }
            if (quiet)
            {
                try
                {
                    if (Running() != null) return 2;
                    if (installing) Install(payload, args.Contains("/desktop"), !args.Contains("/nopath"), delegate { });
                    else Uninstall(false);
                    return 0;
                }
                catch (Exception e) { File.WriteAllText(Path.Combine(Path.GetTempPath(), "antarc-setup-error.txt"), e.ToString()); return 1; }
            }
            // Antarc starts its own update and closes. If it is still open after a minute, the window asks for that.
            var update = installing && args.Contains("/update");
            for (var i = 0; update && i < 240 && Running() != null; i++) Thread.Sleep(250);
            Application.EnableVisualStyles();
            Application.Run(new Window(payload, update));
            return 0;
        }
    }

    /// <summary>The name of the browser if it's open.</summary>
    public static string Running()
    {
        foreach (var exe in new[] { Exe, Path.Combine(OldTarget, "Sliver.exe") })
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
                using (p)
                    try { if (string.Equals(p.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return p.ProcessName; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }
        return null;
    }

    public static void Open(string arguments) { Process.Start(new ProcessStartInfo(Exe, arguments) { UseShellExecute = false, WorkingDirectory = Target }); }

    public static bool HasEngine()
    {
        const string id = @"Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";
        foreach (var key in new[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\" + id, @"HKEY_LOCAL_MACHINE\SOFTWARE\" + id, @"HKEY_CURRENT_USER\Software\" + id })
        {
            var version = Registry.GetValue(key, "pv", null) as string;
            if (!string.IsNullOrEmpty(version) && version != "0.0.0.0") return true;
        }
        return false;
    }

    public static void Install(Stream payload, bool desktop, bool path, Action<int, string> report)
    {
        if (!Environment.Is64BitOperatingSystem) throw new Problem("Antarc needs a 64-bit version of Windows.");
        if (Directory.Exists(Target) && Directory.EnumerateFileSystemEntries(Target).Any() && !File.Exists(Path.Combine(Target, "Antarc.dll")) && !File.Exists(Path.Combine(Target, ListName)))
            throw new Problem(Target + " already holds something else, so nothing was changed.");

        if (!HasEngine())
        {
            report(0, "Getting Microsoft's web engine...");
            GetEngine();
        }

        var before = Listed(Target);
        var files = new List<string>();
        // Everything is unpacked next to the old version first, so a full disk or a broken download can't leave half of each.
        var fresh = Target + ".new";
        if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
        try
        {
        Directory.CreateDirectory(fresh);
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            var total = Math.Max(1, zip.Entries.Sum(e => e.Length));
            long done = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.Name.Length == 0) continue;
                var name = entry.FullName.Replace('/', '\\');
                var to = Path.Combine(fresh, name);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                entry.ExtractToFile(to, true);
                files.Add(name);
                done += entry.Length;
                report((int)(done * 100 / total), "Copying files...");
            }
        }
        foreach (var name in files)
        {
            var to = Path.Combine(Target, name);
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            // A file can stay locked for a moment after the browser closes.
            for (var tries = 0; ; tries++)
                try { File.Delete(to); File.Move(Path.Combine(fresh, name), to); break; }
                catch (Exception e) { if (tries == 20 || !(e is IOException || e is UnauthorizedAccessException)) throw; Thread.Sleep(150); }
        }
        }
        finally { try { if (Directory.Exists(fresh)) Directory.Delete(fresh, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        foreach (var old in before.Except(files, StringComparer.OrdinalIgnoreCase)) Remove(Target, old);
        File.WriteAllLines(Path.Combine(Target, ListName), files.Concat(new[] { ListName }));

        Directory.CreateDirectory(Menu);
        Link(Path.Combine(Menu, "Antarc.lnk"), "", "Browse the web");
        Link(Path.Combine(Menu, "Antarc private window.lnk"), "--private", "Browse without keeping history or cookies");
        if (HasOld && RemoveOld()) desktop = true;
        if (desktop) Link(DesktopLink, "", "Browse the web");
        if (path) SetPath(true, Target);
        Antarc.DefaultBrowser.Register(Exe);

        using (var key = Registry.CurrentUser.CreateSubKey(AppsKey))
        {
            var uninstall = "\"" + Path.Combine(Target, "Uninstall.exe") + "\"";
            key.SetValue("DisplayName", "Antarc");
            key.SetValue("DisplayVersion", Version);
            key.SetValue("DisplayIcon", Exe);
            key.SetValue("InstallLocation", Target);
            key.SetValue("UninstallString", uninstall);
            key.SetValue("QuietUninstallString", uninstall + " /quiet");
            key.SetValue("EstimatedSize", (int)(files.Sum(f => new FileInfo(Path.Combine(Target, f)).Length) / 1024), RegistryValueKind.DWord);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    /// <summary>Removes Sliver but not its data. True if it had a desktop shortcut.</summary>
    static bool RemoveOld()
    {
        foreach (var name in Listed(OldTarget)) Remove(OldTarget, name);
        RemoveIfEmpty(OldTarget);
        foreach (var name in new[] { "Sliver.lnk", "Sliver private window.lnk" }) if (Directory.Exists(OldMenu)) File.Delete(Path.Combine(OldMenu, name));
        RemoveIfEmpty(OldMenu);
        var desktop = Leads(OldDesktopLink, Path.Combine(OldTarget, "Sliver.exe"));
        if (desktop) File.Delete(OldDesktopLink);
        SetPath(false, OldTarget);
        Registry.CurrentUser.DeleteSubKeyTree(OldAppsKey, false);
        return desktop;
    }

    static bool Leads(string link, string exe)
    {
        return File.Exists(link) && string.Equals((string)Shell().CreateShortcut(link).TargetPath, exe, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Removes only what Install put there. Anything else in the folder stays.</summary>
    public static void Uninstall(bool dataToo)
    {
        foreach (var name in Listed(Target)) Remove(Target, name);
        RemoveIfEmpty(Target);
        foreach (var name in new[] { "Antarc.lnk", "Antarc private window.lnk" }) if (Directory.Exists(Menu)) File.Delete(Path.Combine(Menu, name));
        RemoveIfEmpty(Menu);
        if (Leads(DesktopLink, Exe)) File.Delete(DesktopLink);
        SetPath(false, Target);
        Antarc.DefaultBrowser.Unregister(Exe);
        Registry.CurrentUser.DeleteSubKeyTree(AppsKey, false);
        // The web engine lets go of its files a moment after the browser closes.
        for (var tries = 0; dataToo && Directory.Exists(Data); tries++)
            try { Directory.Delete(Data, true); }
            catch (Exception e) { if (tries == 40 || !(e is IOException || e is UnauthorizedAccessException)) throw; Thread.Sleep(250); }
        // Data from Sliver is still there if Antarc was never opened.
        if (dataToo && !HasOld && File.Exists(Path.Combine(OldData, "shortcuts.json"))) Directory.Delete(OldData, true);
    }

    static string[] Listed(string target)
    {
        var list = Path.Combine(target, ListName);
        return File.Exists(list) ? File.ReadAllLines(list).Where(l => l.Length > 0).ToArray() : new string[0];
    }

    static void Remove(string target, string name)
    {
        var full = Path.GetFullPath(Path.Combine(target, name));
        if (!full.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase)) return;
        // Uninstall.exe is still closing when its copy starts, so give it a moment.
        for (var tries = 0; ; tries++)
            try { if (File.Exists(full)) File.Delete(full); break; }
            catch (DirectoryNotFoundException) { break; }
            catch (Exception e) { if (tries == 20 || !(e is IOException || e is UnauthorizedAccessException)) throw; Thread.Sleep(150); }
        for (var folder = Path.GetDirectoryName(full); folder.Length > target.Length; folder = Path.GetDirectoryName(folder)) RemoveIfEmpty(folder);
    }

    static void RemoveIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    static dynamic Shell() { return Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")); }

    static void Link(string file, string arguments, string description)
    {
        var link = Shell().CreateShortcut(file);
        link.TargetPath = Exe;
        link.Arguments = arguments;
        link.WorkingDirectory = Target;
        link.Description = description;
        link.IconLocation = Exe + ",-32512"; // by its number, so Windows doesn't show a remembered older icon
        link.Save();
    }

    /// <summary>Adds or removes only the browser's own folder. The rest of the PATH is kept exactly as it is.</summary>
    static void SetPath(bool add, string target)
    {
        using (var key = Registry.CurrentUser.CreateSubKey("Environment"))
        {
            var path = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            var parts = path.Split(';').ToList();
            var has = parts.Any(p => Same(p, target));
            if (add == has) return;
            var kind = path.Length > 0 ? key.GetValueKind("Path") : RegistryValueKind.ExpandString;
            path = add ? (path.TrimEnd(';') + ";" + target).TrimStart(';') : string.Join(";", parts.Where(p => !Same(p, target)));
            key.SetValue("Path", path, kind);
        }
        IntPtr result; // tells Windows to give new windows the new PATH
        SendMessageTimeout((IntPtr)0xffff, 0x1A, IntPtr.Zero, "Environment", 2, 3000, out result);
    }

    static bool Same(string folder, string target) { return string.Equals(folder.Trim().TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase); }

    static void GetEngine()
    {
        var file = Path.Combine(Path.GetTempPath(), "MicrosoftEdgeWebview2Setup-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            using (var web = new WebClient()) web.DownloadFile(EngineDownload, file);
            using (var run = Process.Start(new ProcessStartInfo(file, "/silent /install") { UseShellExecute = true })) run.WaitForExit();
        }
        catch (Exception e)
        {
            if (!(e is WebException || e is Win32Exception)) throw;
        }
        finally { try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        if (!HasEngine()) throw new Problem("Antarc needs Microsoft Edge WebView2, and it couldn't be installed. Check your internet connection and try again, or get it from Microsoft by searching for \"WebView2 Runtime\".");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr w, string l, uint flags, uint wait, out IntPtr result);
}

/// <summary>Something the person can understand and act on.</summary>
class Problem : Exception { public Problem(string text) : base(text) { } }

class Window : Form
{
    readonly Stream payload;
    readonly bool installing, updating;
    readonly Label title = new Label(), text = new Label();
    readonly CheckBox first = new CheckBox(), second = new CheckBox();
    readonly ProgressBar bar = new ProgressBar();
    readonly Button go = new Button(), cancel = new Button();
    bool busy, done;

    public Window(Stream payload, bool update)
    {
        this.payload = payload;
        updating = update;
        installing = payload != null;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9.75f);
        Text = installing ? "Antarc Setup" : "Uninstall Antarc";
        Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
        ClientSize = new Size(480, 270);
        BackColor = Color.White;
        ForeColor = Color.FromArgb(34, 39, 42);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        title.Font = new Font("Segoe UI Semibold", 16f);
        title.SetBounds(28, 24, 424, 36);
        text.SetBounds(30, 66, 422, 62);
        first.SetBounds(32, 134, 420, 26);
        second.SetBounds(32, 162, 420, 26);
        bar.SetBounds(32, 144, 416, 8);
        bar.Visible = false;
        go.SetBounds(228, 218, 116, 32);
        cancel.SetBounds(352, 218, 100, 32);
        cancel.Text = "Cancel";
        go.Click += Go;
        cancel.Click += delegate { Close(); };
        AcceptButton = go;
        CancelButton = cancel;
        Controls.AddRange(new Control[] { title, text, first, second, bar, go, cancel });

        if (installing)
        {
            title.Text = "Install Antarc";
            text.Text = "A small, fast browser. It's added to your Start menu, for your account only. No administrator password is needed.";
            if (Setup.HasOld) text.Text = "Sliver is now called Antarc. This replaces Sliver, and your history, cookies and settings move over the first time you open Antarc.";
            first.Text = "&Open it by typing antarc in PowerShell";
            first.Checked = true;
            second.Text = "Add a &desktop shortcut";
            go.Text = "&Install";
            if (updating)
            {
                title.Text = "Updating Antarc";
                text.Text = "Antarc opens again when it's done.";
                go.Text = "&Update";
                first.Checked = false; // what was chosen when installing stays as it is
                first.Visible = second.Visible = false;
                Shown += Go;
            }
        }
        else
        {
            title.Text = "Uninstall Antarc?";
            text.Text = "This removes the browser from your PC. Files you downloaded are kept.";
            first.Text = "Also delete my &history, cookies, passwords and settings";
            second.Visible = false;
            go.Text = "&Uninstall";
        }
        ResumeLayout(false);
    }

    void Go(object sender, EventArgs e)
    {
        if (done) { Setup.Open(""); Close(); return; }
        for (string open; (open = Setup.Running()) != null;)
            if (MessageBox.Show(this, open + " is open. Close its windows, then choose Retry.", Text, MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) != DialogResult.Retry) return;

        busy = true;
        go.Enabled = cancel.Enabled = false;
        first.Visible = second.Visible = false;
        bar.Visible = true;
        bar.Style = installing ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
        text.Text = updating ? "Updating..." : installing ? "Installing..." : "Uninstalling...";
        bool a = first.Checked, b = second.Checked;
        var work = new BackgroundWorker { WorkerReportsProgress = true };
        work.DoWork += delegate
        {
            if (!installing) { Setup.Uninstall(a); return; }
            payload.Position = 0;
            // A copy, because reading a zip closes its stream and the person may try again.
            using (var copy = new MemoryStream()) { payload.CopyTo(copy); copy.Position = 0; Setup.Install(copy, b, a, (n, what) => work.ReportProgress(n, what)); }
        };
        work.ProgressChanged += (s, p) => { bar.Value = Math.Min(100, p.ProgressPercentage); text.Text = (string)p.UserState; };
        work.RunWorkerCompleted += (s, r) => Finished(r.Error);
        work.RunWorkerAsync();
    }

    void Finished(Exception error)
    {
        busy = false;
        bar.Visible = false;
        go.Enabled = cancel.Enabled = true;
        if (error != null)
        {
            title.Text = updating ? "Antarc wasn't updated" : installing ? "Antarc wasn't installed" : "Antarc wasn't fully removed";
            text.Text = error.Message;
            text.Height = 120;
            go.Text = "&Try again";
            return;
        }
        if (updating) { Setup.Open("--updated"); Close(); return; }
        cancel.Text = "Close";
        if (installing)
        {
            title.Text = "Antarc is installed";
            text.Text = "Find it any time in the Start menu: press the Windows key and type antarc.";
            go.Text = "&Open Antarc";
            done = true;
        }
        else
        {
            title.Text = "Antarc is uninstalled";
            text.Text = first.Checked ? "Your history, cookies, passwords and settings were deleted too." : "Your history and settings are still in " + Setup.Data + ", in case you install it again.";
            go.Visible = false;
        }
        cancel.Focus();
        if (go.Visible) go.Focus();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (busy && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
    }
}
