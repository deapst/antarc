// Shared with the installer, which is built with the old C# compiler in Windows, so this keeps to C# 5.
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Antarc
{
    /// <summary>Lists Antarc with Windows as a browser, for this user only. Only the person can make it the default, in Windows' settings.</summary>
    public static class DefaultBrowser
    {
        const string Id = "AntarcHTML";
        const string Client = @"Software\Clients\StartMenuInternet\Antarc";
        const string Class = @"Software\Classes\" + Id;
        const string Apps = @"Software\RegisteredApplications";
        static readonly string[] Files = { ".htm", ".html", ".xht", ".xhtml", ".svg", ".pdf" };

        /// <summary>What Windows runs for a link. Everything after --open is one address, so a link can't pass options.</summary>
        public static string Command(string exe) { return "\"" + exe + "\" --open \"%1\""; }

        public static void Register(string exe)
        {
            var icon = exe + ",0";
            Set(Class, "", "Antarc document");
            Set(Class, "URL Protocol", "");
            Set(Class + @"\Application", "ApplicationName", "Antarc");
            Set(Class + @"\Application", "ApplicationIcon", icon);
            Set(Class + @"\DefaultIcon", "", icon);
            Set(Class + @"\shell\open\command", "", Command(exe));

            Set(Client, "", "Antarc");
            Set(Client + @"\DefaultIcon", "", icon);
            Set(Client + @"\shell\open\command", "", "\"" + exe + "\"");
            Set(Client + @"\Capabilities", "ApplicationName", "Antarc");
            Set(Client + @"\Capabilities", "ApplicationIcon", icon);
            Set(Client + @"\Capabilities", "ApplicationDescription", "A small, fast browser");
            Set(Client + @"\Capabilities\StartMenu", "StartMenuInternet", "Antarc");
            foreach (var scheme in new[] { "http", "https" }) Set(Client + @"\Capabilities\URLAssociations", scheme, Id);
            foreach (var file in Files)
            {
                Set(Client + @"\Capabilities\FileAssociations", file, Id);
                Set(@"Software\Classes\" + file + @"\OpenWithProgids", Id, "");
            }
            Set(Apps, "Antarc", Client + @"\Capabilities");
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // file types and links have changed
        }

        /// <summary>Takes Antarc off the list again, unless another copy of it is the one listed.</summary>
        public static void Unregister(string exe)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Class + @"\shell\open\command"))
                if (key == null || !string.Equals(key.GetValue("") as string, Command(exe), StringComparison.OrdinalIgnoreCase)) return;
            using (var key = Registry.CurrentUser.OpenSubKey(Apps, true)) if (key != null) key.DeleteValue("Antarc", false);
            foreach (var file in Files)
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + file + @"\OpenWithProgids", true)) if (key != null) key.DeleteValue(Id, false);
            Registry.CurrentUser.DeleteSubKeyTree(Client, false);
            Registry.CurrentUser.DeleteSubKeyTree(Class, false);
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>Links open in Antarc now.</summary>
        public static bool IsDefault
        {
            get
            {
                var text = new StringBuilder(260);
                var size = (uint)text.Capacity;
                return AssocQueryString(0x1000, 20, "https", IntPtr.Zero, text, ref size) == 0 && text.ToString() == Id; // the id behind a kind of link
            }
        }

        static void Set(string path, string name, string value)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(path)) key.SetValue(name, value);
        }

        [DllImport("shell32.dll")]
        static extern void SHChangeNotify(int what, uint flags, IntPtr one, IntPtr two);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        static extern int AssocQueryString(uint flags, int what, string of, IntPtr extra, StringBuilder result, ref uint size);
    }
}
