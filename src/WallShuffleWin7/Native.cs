using System.Runtime.InteropServices;

namespace WallShuffle;

static class Native
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SystemParametersInfo(int action, int param, string value, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    // Gắn owner của widget vào Desktop (Progman) để Win+D không thu nhỏ/ẩn mất nút "?".
    public static void PinToDesktop(IntPtr hwnd)
    {
        try
        {
            var progman = FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return;
            const int GWLP_HWNDPARENT = -8;
            if (IntPtr.Size == 8) SetWindowLongPtr64(hwnd, GWLP_HWNDPARENT, progman);
            else SetWindowLong32(hwnd, GWLP_HWNDPARENT, progman.ToInt32());
        }
        catch { }
    }

    [DllImport("shell32.dll")]
    static extern int SHQueryUserNotificationState(out int pquns);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static ulong GetTotalPhysicalMemoryBytes()
    {
        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
            return GlobalMemoryStatusEx(ref ms) ? ms.ullTotalPhys : 0;
        }
        catch { return 0; }
    }

    // QUNS_BUSY (2), QUNS_RUNNING_D3D_FULL_SCREEN (3), QUNS_PRESENTATION_MODE (4)
    public static bool IsFullscreenOrBusy()
    {
        try { return SHQueryUserNotificationState(out int state) == 0 && (state == 2 || state == 3 || state == 4); }
        catch { return false; }
    }

    public sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        const int WM_HOTKEY = 0x0312;
        const int HotkeyId = 1;
        const int InfoHotkeyId = 2;
        const uint MOD_ALT = 0x0001;
        const uint MOD_CONTROL = 0x0002;
        const uint MOD_NOREPEAT = 0x4000;
        const uint VK_T = 0x54;
        const uint VK_I = 0x49;

        readonly Action onHotkey;
        readonly Action onInfoHotkey;
        bool regChange;
        bool regInfo;

        public bool ChangeRegistered => regChange;
        public bool InfoRegistered => regInfo;

        public HotkeyWindow(Action onHotkey, Action onInfoHotkey)
        {
            this.onHotkey = onHotkey;
            this.onInfoHotkey = onInfoHotkey;
            CreateHandle(new CreateParams());
        }

        public bool TrySetEnabled(bool enable)
        {
            if (enable)
            {
                if (!regChange) regChange = RegisterHotKey(Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_T);
                if (!regInfo) regInfo = RegisterHotKey(Handle, InfoHotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_I);
                return regChange && regInfo;
            }
            if (regChange) { UnregisterHotKey(Handle, HotkeyId); regChange = false; }
            if (regInfo) { UnregisterHotKey(Handle, InfoHotkeyId); regInfo = false; }
            return true;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                if (m.WParam == (IntPtr)HotkeyId) onHotkey();
                else if (m.WParam == (IntPtr)InfoHotkeyId) onInfoHotkey();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (regChange) { UnregisterHotKey(Handle, HotkeyId); regChange = false; }
            if (regInfo) { UnregisterHotKey(Handle, InfoHotkeyId); regInfo = false; }
            DestroyHandle();
        }
    }

    // COM IDesktopWallpaper (Windows 8+); trên Windows 7 SP1 sẽ tự fallback sang SystemParametersInfo.
    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        void GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, [MarshalAs(UnmanagedType.LPWStr)] out string wallpaper);
        void GetMonitorDevicePathAt(uint monitorIndex, [MarshalAs(UnmanagedType.LPWStr)] out string monitorID);
        void GetMonitorDevicePathCount(out uint count);
        [PreserveSig]
        int GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorID, out RECT displayRect);
        void SetBackgroundColor(uint color);
        void GetBackgroundColor(out uint color);
        void SetPosition(int position); // 4 = DWPOS_FILL
        void GetPosition(out int position);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    static readonly Guid ClsidDesktopWallpaper = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");

    public static List<(string Id, int Width, int Height)> GetMonitorTargets()
    {
        var list = new List<(string, int, int)>();
        object? com = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidDesktopWallpaper);
            if (type == null) return list;
            com = Activator.CreateInstance(type);
            if (com is not IDesktopWallpaper dw) return list;
            dw.GetMonitorDevicePathCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                try
                {
                    dw.GetMonitorDevicePathAt(i, out string id);
                    if (string.IsNullOrEmpty(id)) continue;
                    if (dw.GetMonitorRECT(id, out RECT r) != 0 || r.Right <= r.Left || r.Bottom <= r.Top) continue;
                    int w = Math.Min(Math.Max(r.Right - r.Left, 800), 3840);
                    int h = Math.Min(Math.Max(r.Bottom - r.Top, 600), 2160);
                    list.Add((id, w, h));
                }
                catch { }
            }
        }
        catch { }
        finally { if (com != null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com); }
        return list;
    }

    public static bool SetPerMonitorWallpapers(IReadOnlyList<(string MonitorId, string File)> assignments)
    {
        object? com = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidDesktopWallpaper);
            if (type == null) return false;
            com = Activator.CreateInstance(type);
            if (com is not IDesktopWallpaper dw) return false;
            dw.SetPosition(4);
            foreach (var (monId, file) in assignments)
                dw.SetWallpaper(monId, file);
            return true;
        }
        catch { return false; }
        finally { if (com != null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com); }
    }
}
