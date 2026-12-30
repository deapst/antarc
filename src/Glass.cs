using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Antarc;

/// <summary>Asks Windows to blur what is behind a window, so see-through colours look like frosted glass.</summary>
static class Glass
{
    [StructLayout(LayoutKind.Sequential)] struct Accent { public int State, Flags; public uint Tint; public int Animation; }
    [StructLayout(LayoutKind.Sequential)] struct Request { public int Attribute; public IntPtr Data; public int Size; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref Request request);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Only Windows 11 rounds and blurs this properly.</summary>
    public static readonly bool Supported = Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Whether Windows lets anything be see-through: Settings > Personalization > Colors > Transparency effects.</summary>
    public static bool Allowed => Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1) is not 0;

    public static bool SeeThrough => Supported && Allowed;

    [StructLayout(LayoutKind.Sequential)] struct BlurBehind { public int Flags, Enable; public IntPtr Region; public int Maximized; }
    [DllImport("dwmapi.dll")] static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref BlurBehind blur);
    [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr handle);

    public const int Solid = 0, Clear = 1, Blurred = 4;

    /// <summary>State is one of the three above.</summary>
    public static void Set(Visual visual, int state, bool popup = false)
    {
        if (PresentationSource.FromVisual(visual) is not HwndSource { CompositionTarget: { } target } source) return;
        var on = state != Solid;
        if (!popup) target.BackgroundColor = on ? Colors.Transparent : Colors.Black;
        var accent = new Accent { State = state == Blurred ? 4 : 0, Tint = 0x01000000 };
        var size = Marshal.SizeOf<Accent>();
        var data = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, data, false);
            var request = new Request { Attribute = 19, Data = data, Size = size };
            SetWindowCompositionAttribute(source.Handle, ref request);
        }
        finally { Marshal.FreeHGlobal(data); }
        if (!popup)
        {
            // Asking for blur in an empty area makes the rest of the window see-through without any.
            var region = CreateRectRgn(0, 0, -1, -1);
            var clear = new BlurBehind { Flags = 3, Enable = state == Clear ? 1 : 0, Region = region };
            DwmEnableBlurBehindWindow(source.Handle, ref clear);
            DeleteObject(region);
        }
        if (popup) { var round = on ? 2 : 0; DwmSetWindowAttribute(source.Handle, 33, ref round, 4); }
    }
}
