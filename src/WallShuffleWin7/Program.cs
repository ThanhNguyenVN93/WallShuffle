using System.Collections;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace WallShuffle;

// Tray tool (Win7 SP1 x86 / .NET Framework 4.7.2): đổi hình nền từ Bing, Picsum, NASA APOD, Wikimedia POTD, Yêu thích và thư mục cá nhân.
static class Program
{
    static readonly string[] Markets = { "en-US", "ja-JP", "de-DE", "fr-FR", "en-GB", "en-AU", "en-IN", "zh-CN", "pt-BR", "it-IT", "es-ES", "en-CA" };
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(40) };
    const long MaxJsonBytes = 2L * 1024 * 1024;
    const long MaxImageBytes = 50L * 1024 * 1024;
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "WallShuffle");
    static readonly string FavDir = Path.Combine(Dir, "Favorites");
    static readonly string HistoryFile = Path.Combine(Dir, "seen.txt");
    static readonly string BlockedFile = Path.Combine(Dir, "blocked.txt");
    static readonly string[] ImageExts = { ".jpg", ".jpeg", ".png", ".bmp", ".webp" };
    static readonly Random Rng = new();

    static NotifyIcon tray = null!;
    static System.Windows.Forms.Timer timer = null!;
    static Native.HotkeyWindow hotkeyWin = null!;
    static DesktopWidget widget = null!;
    static ToolStripMenuItem infoItem = null!;
    static ToolStripMenuItem favItem = null!;
    static ToolStripMenuItem blockItem = null!;
    static bool busy;
    static bool updating;
    static bool exiting;
    static int intervalMin;
    static readonly SemaphoreSlim HistoryLock = new(1, 1);
    static readonly CancellationTokenSource ExitCts = new();

    static int NextRng(int max) { lock (Rng) return Rng.Next(max); }
    static int NextRng(int min, int max) { lock (Rng) return Rng.Next(min, max); }

    [STAThread]
    static void Main()
    {
        // Bắt buộc bật TLS 1.2 trên Windows 7 SP1 để gọi được HTTPS GitHub/Bing/Picsum/NASA/Wikimedia.
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;

        var mutex = new Mutex(true, "WallShuffle_single", out bool first);
        if (!first) { mutex.Dispose(); return; }
        bool ownsMutex = true;
        bool ReleaseAppMutex()
        {
            if (!ownsMutex) return false;
            try { mutex.ReleaseMutex(); } catch { }
            ownsMutex = false;
            mutex.Dispose();
            return true;
        }
        UpdateService.CleanupOldBinary(Application.ExecutablePath);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Directory.CreateDirectory(Dir);
        Directory.CreateDirectory(FavDir);
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("WallShuffle/1.1 (https://github.com/ThanhNguyenVN93/WallShuffle)");

        timer = new System.Windows.Forms.Timer();
        timer.Tick += async (_, _) =>
        {
            if (GetBoolCfg("SmartPause", true) && ShouldSmartPause()) return;
            await Change(Source.Any);
        };
        int savedInterval = LoadInterval();

        hotkeyWin = new Native.HotkeyWindow(async () => await Change(Source.Any), ShowInfoPopup);
        bool hotkeyWanted = GetBoolCfg("Hotkey", true);
        hotkeyWin.TrySetEnabled(hotkeyWanted);
        bool hotkeyActive = hotkeyWin.ChangeRegistered || hotkeyWin.InfoRegistered;

        var menu = new ContextMenuStrip();
        menu.Items.Add("Ảnh Bing mới", null, async (_, _) => await Change(Source.Bing));
        menu.Items.Add("Ảnh ngẫu nhiên (Picsum)", null, async (_, _) => await Change(Source.Picsum));
        menu.Items.Add("Ảnh thiên văn (NASA)", null, async (_, _) => await Change(Source.Nasa));
        menu.Items.Add("Ảnh chọn lọc (Wikimedia)", null, async (_, _) => await Change(Source.Wiki));
        menu.Items.Add("Ảnh Yêu thích", null, async (_, _) => await Change(Source.Favorites));
        menu.Items.Add("Ảnh thư mục cá nhân", null, async (_, _) =>
        {
            if (string.IsNullOrEmpty(GetStrCfg("LocalDir")) && !PickLocalDir()) return;
            await Change(Source.Local);
        });
        menu.Items.Add("Bất kỳ nguồn nào", null, async (_, _) => await Change(Source.Any));
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("? Thẻ thông tin ảnh (Ctrl+Alt+I)", null, (_, _) => ShowInfoPopup());

        infoItem = new ToolStripMenuItem("↗ Mở nguồn ảnh") { Enabled = false };
        infoItem.Click += (_, _) => OpenInfo();
        menu.Items.Add(infoItem);

        favItem = new ToolStripMenuItem("★ Lưu vào Yêu thích") { Enabled = false };
        favItem.Click += (_, _) => SaveFavorite();
        menu.Items.Add(favItem);

        blockItem = new ToolStripMenuItem("✕ Chặn ảnh này & đổi khác") { Enabled = false };
        blockItem.Click += async (_, _) => await BlockCurrent();
        menu.Items.Add(blockItem);

        menu.Items.Add(new ToolStripSeparator());

        var auto = new ToolStripMenuItem("Tự đổi");
        foreach (var (label, m) in new[] { ("Tắt", 0), ("15 phút", 15), ("30 phút", 30), ("1 giờ", 60), ("3 giờ", 180), ("Mỗi ngày", 1440) })
        {
            var it = new ToolStripMenuItem(label) { Tag = m, Checked = m == savedInterval };
            it.Click += (_, _) => { SetInterval(m, save: true); foreach (ToolStripMenuItem x in auto.DropDownItems) x.Checked = (int)x.Tag! == m; };
            auto.DropDownItems.Add(it);
        }
        menu.Items.Add(auto);

        var opts = new ToolStripMenuItem("Tùy chọn");
        var onStart = new ToolStripMenuItem("Đổi khi khởi động") { Checked = GetBoolCfg("ChangeOnStart", false) };
        onStart.Click += (_, _) => { bool v = !onStart.Checked; SetBoolCfg("ChangeOnStart", v); onStart.Checked = v; };
        opts.DropDownItems.Add(onStart);

        var hotkeyMenu = new ToolStripMenuItem("Phím tắt (Ctrl+Alt+T / Ctrl+Alt+I)") { Checked = hotkeyActive };
        hotkeyMenu.Click += (_, _) =>
        {
            bool target = !hotkeyMenu.Checked;
            if (hotkeyWin.TrySetEnabled(target))
            {
                SetBoolCfg("Hotkey", target);
                hotkeyMenu.Checked = target;
            }
            else
            {
                SetBoolCfg("Hotkey", target);
                hotkeyMenu.Checked = hotkeyWin.ChangeRegistered || hotkeyWin.InfoRegistered;
                var failed = (!hotkeyWin.ChangeRegistered && !hotkeyWin.InfoRegistered) ? "Ctrl+Alt+T và Ctrl+Alt+I"
                    : !hotkeyWin.ChangeRegistered ? "Ctrl+Alt+T" : "Ctrl+Alt+I";
                tray.ShowBalloonTip(2500, "WallShuffle", $"Không đăng ký được phím tắt {failed} (đang bị ứng dụng khác dùng).", ToolTipIcon.Warning);
            }
        };
        opts.DropDownItems.Add(hotkeyMenu);

        var perMon = new ToolStripMenuItem("Ảnh riêng từng màn hình") { Checked = GetBoolCfg("PerMonitor", true) };
        perMon.Click += (_, _) => { bool v = !perMon.Checked; SetBoolCfg("PerMonitor", v); perMon.Checked = v; };
        opts.DropDownItems.Add(perMon);

        var smart = new ToolStripMenuItem("Tạm dừng khi pin yếu / toàn màn hình") { Checked = GetBoolCfg("SmartPause", true) };
        smart.Click += (_, _) => { bool v = !smart.Checked; SetBoolCfg("SmartPause", v); smart.Checked = v; };
        opts.DropDownItems.Add(smart);

        var showWidget = new ToolStripMenuItem("Hiện nút ? trên màn hình") { Checked = GetBoolCfg("ShowWidget", true) };
        showWidget.Click += (_, _) => { bool v = !showWidget.Checked; SetBoolCfg("ShowWidget", v); showWidget.Checked = v; widget.Visible = v; };
        opts.DropDownItems.Add(showWidget);

        opts.DropDownItems.Add(new ToolStripSeparator());
        opts.DropDownItems.Add("Chọn thư mục cá nhân...", null, (_, _) => PickLocalDir());
        opts.DropDownItems.Add("Kiểm tra cập nhật", null, async (_, _) => await CheckUpdateAsync(manual: true, ReleaseAppMutex));
        menu.Items.Add(opts);

        var startup = new ToolStripMenuItem("Chạy cùng Windows") { Checked = GetStartup() };
        startup.Click += (_, _) => { SetStartup(!startup.Checked); startup.Checked = GetStartup(); };
        menu.Items.Add(startup);

        menu.Items.Add("Mở thư mục ảnh", null, (_, _) => { Directory.CreateDirectory(Dir); System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{Dir}\"") { UseShellExecute = false }); });
        menu.Items.Add("Giới thiệu", null, (_, _) => ShowAbout());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Thoát", null, (_, _) => { exiting = true; ExitCts.Cancel(); tray.Visible = false; timer.Stop(); Application.Exit(); });

        tray = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application, Text = "WallShuffle", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += async (_, e) => { if (e.Button == MouseButtons.Left) await Change(Source.Any); };

        Point? savedPos = GetIntCfg("WidgetX", int.MinValue) is int wx && wx != int.MinValue && GetIntCfg("WidgetY", int.MinValue) is int wy && wy != int.MinValue
            ? new Point(wx, wy) : null;
        widget = new DesktopWidget(
            savedPos,
            p => { SetIntCfg("WidgetX", p.X); SetIntCfg("WidgetY", p.Y); },
            OpenInfo,
            async () => await Change(Source.Any),
            SaveFavorite,
            async () => await BlockCurrent());
        if (GetBoolCfg("ShowWidget", true)) widget.Show();

        SetInterval(savedInterval, save: false);
        try { if (File.Exists(InfoFile)) ApplyInfo(new JavaScriptSerializer().Deserialize<Info>(File.ReadAllText(InfoFile))); } catch { }

        if (GetBoolCfg("ChangeOnStart", false))
        {
            void OnFirstIdle(object? s, EventArgs e) { Application.Idle -= OnFirstIdle; _ = Change(Source.Any); }
            Application.Idle += OnFirstIdle;
        }

        var startupUpdateTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        startupUpdateTimer.Tick += async (_, _) =>
        {
            startupUpdateTimer.Stop();
            startupUpdateTimer.Dispose();
            await CheckUpdateAsync(manual: false, ReleaseAppMutex);
        };
        startupUpdateTimer.Start();

        var periodicUpdateTimer = new System.Windows.Forms.Timer { Interval = 6 * 60 * 60 * 1000 };
        periodicUpdateTimer.Tick += async (_, _) => await CheckUpdateAsync(manual: false, ReleaseAppMutex);
        periodicUpdateTimer.Start();

        Application.Run();
        ExitCts.Cancel();
        startupUpdateTimer.Dispose();
        periodicUpdateTimer.Dispose();
        widget.Dispose();
        hotkeyWin.Dispose();
        timer.Dispose();
        menu.Dispose();
        tray.Dispose();
        ReleaseAppMutex();
        ExitCts.Dispose();
    }

    static async Task CheckUpdateAsync(bool manual, Func<bool> releaseMutex)
    {
        if (updating || exiting) return;
        updating = true;
        try
        {
            bool applied = await UpdateService.CheckAndApplySilentAsync(
                () =>
                {
                    exiting = true;
                    tray.Visible = false;
                    timer.Stop();
                    hotkeyWin.TrySetEnabled(false);
                },
                releaseMutex,
                () => Application.Exit(),
                msg => { if (!exiting) tray.ShowBalloonTip(2000, "WallShuffle", msg, ToolTipIcon.Info); },
                ExitCts.Token);
            if (!applied && manual && !exiting)
                tray.ShowBalloonTip(2000, "WallShuffle", $"Đang ở bản mới nhất ({UpdateService.CurrentVersion}).", ToolTipIcon.Info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (manual && !exiting)
                tray.ShowBalloonTip(2500, "WallShuffle", "Lỗi kiểm tra cập nhật: " + ex.Message, ToolTipIcon.Warning);
        }
        finally { updating = false; }
    }

    static void ShowAbout()
    {
        var arch = Environment.Is64BitProcess ? "x64" : "x86";
        var msg = $"WallShuffle Win7 ({arch} / .NET Framework 4.7.2+)\n"
                + $"Phiên bản: v{UpdateService.CurrentVersion}\n"
                + "Tác giả: ThanhNguyenVN93\n"
                + "Nguồn ảnh: Bing, Picsum, NASA APOD, Wikimedia POTD, Yêu thích & Thư mục cá nhân\n"
                + "Phím tắt đổi nhanh: Ctrl + Alt + T\n"
                + "Phím tắt thẻ thông tin (?): Ctrl + Alt + I";
        MessageBox.Show(msg, "Giới thiệu WallShuffle", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    static bool IsLowSpecMachine()
    {
        var ram = Native.GetTotalPhysicalMemoryBytes();
        return Environment.ProcessorCount < 8 || (ram > 0 && ram < 15UL * 1024 * 1024 * 1024);
    }

    static bool ShouldSmartPause()
    {
        var ps = SystemInformation.PowerStatus;
        if (ps.PowerLineStatus == PowerLineStatus.Offline &&
            (ps.BatteryChargeStatus.HasFlag(BatteryChargeStatus.Low) ||
             ps.BatteryChargeStatus.HasFlag(BatteryChargeStatus.Critical) ||
             (ps.BatteryLifePercent >= 0f && ps.BatteryLifePercent < 0.20f)))
            return true;
        return IsLowSpecMachine() && Native.IsFullscreenOrBusy();
    }

    static bool PickLocalDir()
    {
        using var dlg = new FolderBrowserDialog { Description = "Chọn thư mục chứa ảnh nền cá nhân" };
        var cur = GetStrCfg("LocalDir");
        if (!string.IsNullOrEmpty(cur) && Directory.Exists(cur)) dlg.SelectedPath = cur;
        if (dlg.ShowDialog() != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return false;
        SetStrCfg("LocalDir", dlg.SelectedPath);
        return true;
    }

    static void SetInterval(int min, bool save)
    {
        int max = int.MaxValue / 60_000;
        intervalMin = min < 0 ? 0 : (min > max ? max : min);
        timer.Stop();
        if (save) SetIntCfg("Interval", intervalMin);
        if (intervalMin > 0) { timer.Interval = intervalMin * 60_000; timer.Start(); }
    }

    const string CfgKey = @"Software\WallShuffle";
    static int LoadInterval() { int v = GetIntCfg("Interval", 0); int max = int.MaxValue / 60_000; return v < 0 ? 0 : (v > max ? max : v); }
    static int GetIntCfg(string name, int def) { using var k = Registry.CurrentUser.OpenSubKey(CfgKey); return k?.GetValue(name) is int v ? v : def; }
    static void SetIntCfg(string name, int val) { try { using var k = Registry.CurrentUser.CreateSubKey(CfgKey); k.SetValue(name, val, RegistryValueKind.DWord); } catch { } }
    static bool GetBoolCfg(string name, bool def) => GetIntCfg(name, def ? 1 : 0) != 0;
    static void SetBoolCfg(string name, bool val) => SetIntCfg(name, val ? 1 : 0);
    static string GetStrCfg(string name) { using var k = Registry.CurrentUser.OpenSubKey(CfgKey); return k?.GetValue(name) as string ?? ""; }
    static void SetStrCfg(string name, string val) { try { using var k = Registry.CurrentUser.CreateSubKey(CfgKey); k.SetValue(name, val, RegistryValueKind.String); } catch { } }

    sealed class Info
    {
        public string Title { get; set; } = "";
        public string Desc { get; set; } = "";
        public string Link { get; set; } = "";
        public string? Id { get; set; }
        public string? File { get; set; }
        public Info() { }
        public Info(string title, string desc, string link, string? id = null, string? file = null)
        {
            Title = title; Desc = desc; Link = link; Id = id; File = file;
        }
    }

    static Info? current;
    static string InfoFile => Path.Combine(Dir, "current.json");

    static void ApplyInfo(Info? i)
    {
        if (i != null) i = new Info(i.Title ?? "", i.Desc ?? "", i.Link ?? "", i.Id, i.File);
        current = i;
        infoItem.Enabled = i != null && IsHttpUrl(i.Link);
        favItem.Enabled = i?.File != null && File.Exists(i.File) &&
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(i.File)), Path.GetFullPath(FavDir), StringComparison.OrdinalIgnoreCase);
        blockItem.Enabled = i != null && (!string.IsNullOrEmpty(i.Id) || (i.File != null && File.Exists(i.File)));
        infoItem.Text = i == null ? "↗ Mở nguồn ảnh" : "↗ " + Trunc(string.IsNullOrEmpty(i.Title) ? "Mở nguồn ảnh" : i.Title, 40);
        infoItem.ToolTipText = i?.Desc ?? "";
        tray.Text = i == null || string.IsNullOrEmpty(i.Title) ? "WallShuffle" : Trunc(i.Title, 60);
        widget.UpdateInfo(i?.Title ?? "WallShuffle", i?.Desc ?? "", infoItem.Enabled, favItem.Enabled, blockItem.Enabled);
        try { if (i != null) { Directory.CreateDirectory(Dir); File.WriteAllText(InfoFile, new JavaScriptSerializer().Serialize(i)); } } catch { }
    }
    static string Trunc(string? t, int n) => string.IsNullOrEmpty(t) ? "" : (t!.Length <= n ? t : t.Substring(0, n - 1) + "…");
    static bool IsHttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && string.IsNullOrEmpty(u.UserInfo) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    static bool IsAsciiAlnumOrDash(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-' || c == '_';

    static bool IsSafeDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttps || !u.IsDefaultPort || !string.IsNullOrEmpty(u.UserInfo)) return false;
        var host = u.Host;
        if (string.IsNullOrEmpty(host)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
            var b = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                if (b[0] == 10 || b[0] == 127 || b[0] == 0
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254))
                    return false;
            }
            else if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (b.Length > 0 && (b[0] & 0xFE) == 0xFC))
            {
                return false;
            }
        }
        return true;
    }

    static async Task<byte[]> DownloadBytesAsync(string url, long maxBytes, Action<System.Net.Http.Headers.HttpResponseHeaders>? onHeaders = null)
    {
        var currentUrl = url;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!IsSafeDownloadUrl(currentUrl))
                throw new InvalidOperationException("Blocked untrusted download URL.");
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ExitCts.Token);
            int code = (int)res.StatusCode;
            if ((code == 301 || code == 302 || code == 303 || code == 307 || code == 308) && res.Headers.Location != null)
            {
                var next = res.Headers.Location.IsAbsoluteUri ? res.Headers.Location : new Uri(new Uri(currentUrl), res.Headers.Location);
                currentUrl = next.AbsoluteUri;
                continue;
            }
            res.EnsureSuccessStatusCode();
            if (res.Content.Headers.ContentLength is long len && (len < 0 || len > maxBytes))
                throw new InvalidOperationException("Downloaded content exceeds maximum size.");
            onHeaders?.Invoke(res.Headers);
            using var stream = await res.Content.ReadAsStreamAsync();
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buf, 0, buf.Length, ExitCts.Token)) > 0)
            {
                if (ms.Length + read > maxBytes)
                    throw new InvalidOperationException("Downloaded content exceeds maximum size.");
                ms.Write(buf, 0, read);
            }
            return ms.ToArray();
        }
        throw new InvalidOperationException("Too many redirects.");
    }

    static async Task<string> DownloadStringAsync(string url, long maxBytes = MaxJsonBytes) =>
        Encoding.UTF8.GetString(await DownloadBytesAsync(url, maxBytes));

    static bool IsValidPicsumId(string? id) =>
        !string.IsNullOrEmpty(id) && id!.Length <= 32 && id.All(IsAsciiAlnumOrDash);

    static void ShowInfoPopup()
    {
        if (GetBoolCfg("ShowWidget", true))
        {
            if (!widget.Visible) widget.Show();
            widget.BringToFront();
        }
        widget.TogglePopup();
    }

    static void OpenInfo()
    {
        if (current == null || !Uri.TryCreate(current.Link, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    static void SaveFavorite()
    {
        if (current?.File == null || !File.Exists(current.File)) return;
        try
        {
            Directory.CreateDirectory(FavDir);
            var dest = Path.Combine(FavDir, Path.GetFileName(current.File));
            if (string.Equals(Path.GetFullPath(current.File), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase)) return;
            File.Copy(current.File, dest, overwrite: true);
            tray.ShowBalloonTip(2000, "WallShuffle", "Đã lưu ảnh vào thư mục Yêu thích.", ToolTipIcon.Info);
        }
        catch (Exception ex) { tray.ShowBalloonTip(2500, "WallShuffle", ex.Message, ToolTipIcon.Warning); }
    }

    static async Task BlockCurrent()
    {
        if (busy || exiting || current == null) return;
        try
        {
            Directory.CreateDirectory(Dir);
            if (!string.IsNullOrEmpty(current.Id))
                File.AppendAllText(BlockedFile, current.Id + Environment.NewLine);
            if (current.File != null && File.Exists(current.File) &&
                string.Equals(Path.GetDirectoryName(Path.GetFullPath(current.File)), Path.GetFullPath(Dir), StringComparison.OrdinalIgnoreCase))
                try { File.Delete(current.File); } catch { }
        }
        catch { }
        await Change(Source.Any);
    }

    static HashSet<string> LoadBlocked() => File.Exists(BlockedFile) ? File.ReadAllLines(BlockedFile).ToHashSet() : new HashSet<string>();

    enum Source { Bing, Picsum, Nasa, Wiki, Favorites, Local, Any }

    static Source PickAnyOnlineSource()
    {
        int r = NextRng(100);
        if (r < 50) return Source.Bing;
        if (r < 75) return Source.Picsum;
        if (r < 90) return Source.Wiki;
        return Source.Nasa;
    }

    static Task<(string? File, Info? Info)> FetchFromSource(Source src, int w, int h, HashSet<string> blocked) => src switch
    {
        Source.Bing => GetBing(w, h, blocked),
        Source.Picsum => GetPicsum(w, h, blocked),
        Source.Nasa => GetNasa(blocked),
        Source.Wiki => GetWiki(blocked),
        Source.Favorites => Task.FromResult(GetFromFolder(FavDir, "Ảnh Yêu thích", blocked)),
        Source.Local => Task.FromResult(GetFromFolder(GetStrCfg("LocalDir"), "Ảnh cá nhân", blocked)),
        _ => Task.FromResult<(string?, Info?)>((null, null))
    };

    static async Task<(string? File, Info? Info)> FetchWithFallback(Source requested, int w, int h, HashSet<string> blocked)
    {
        if (requested != Source.Any)
        {
            var res = await FetchFromSource(requested, w, h, blocked);
            if (res.File != null || requested == Source.Favorites || requested == Source.Local) return res;
        }
        var order = requested == Source.Any
            ? new[] { PickAnyOnlineSource(), Source.Bing, Source.Picsum, Source.Wiki, Source.Nasa }.Distinct()
            : new[] { Source.Bing, Source.Picsum, Source.Wiki, Source.Nasa }.Where(s => s != requested);

        foreach (var s in order)
        {
            var res = await FetchFromSource(s, w, h, blocked);
            if (res.File != null) return res;
        }
        return (null, null);
    }

    static async Task Change(Source src)
    {
        if (busy || exiting) return;
        busy = true;
        try
        {
            Directory.CreateDirectory(Dir);
            var blocked = LoadBlocked();
            bool usePerMonitor = GetBoolCfg("PerMonitor", true);
            var monitors = usePerMonitor ? Native.GetMonitorTargets() : new List<(string Id, int Width, int Height)>();

            if (monitors.Count > 1)
            {
                var tasks = monitors.Take(4).Select(m => FetchWithFallback(src, m.Width, m.Height, blocked));
                var results = await Task.WhenAll(tasks);
                if (exiting) return;

                var assignments = new List<(string MonitorId, string File)>();
                Info? lastInfo = null;
                for (int i = 0; i < Math.Min(monitors.Count, results.Length); i++)
                {
                    if (results[i].File is string f)
                    {
                        assignments.Add((monitors[i].Id, f));
                        lastInfo = results[i].Info;
                    }
                }
                if (assignments.Count == 0) { ShowNoImageTip(src); return; }

                bool ok = Native.SetPerMonitorWallpapers(assignments);
                if (!ok) ok = SetSingleWallpaper(assignments[0].File, assignments.Select(a => a.File));
                else CleanupOldImages(assignments.Select(a => a.File));

                if (!ok) { tray.ShowBalloonTip(2000, "WallShuffle", "Không đặt được hình nền.", ToolTipIcon.Warning); return; }
                ApplyInfo(lastInfo);
                return;
            }

            var (w, h) = ScreenSize();
            var (file, info) = await FetchWithFallback(src, w, h, blocked);
            if (exiting) return;
            if (file == null) { ShowNoImageTip(src); return; }
            if (!SetSingleWallpaper(file, new[] { file })) { tray.ShowBalloonTip(2000, "WallShuffle", "Không đặt được hình nền.", ToolTipIcon.Warning); return; }
            ApplyInfo(info);
        }
        catch (Exception ex) { if (!exiting) tray.ShowBalloonTip(3000, "WallShuffle", ex.Message, ToolTipIcon.Error); }
        finally { busy = false; }
    }

    static void ShowNoImageTip(Source src)
    {
        var msg = src switch
        {
            Source.Favorites => "Thư mục Yêu thích chưa có ảnh nào.",
            Source.Local => "Thư mục cá nhân không có ảnh hợp lệ.",
            _ => "Không tải được ảnh (kiểm tra mạng)."
        };
        tray.ShowBalloonTip(2000, "WallShuffle", msg, ToolTipIcon.Warning);
    }

    static string? DetectImageExt(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (b.Length >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
        return null;
    }

    static bool SaveImage(string path, byte[] bytes)
    {
        if (DetectImageExt(bytes) == null) return false;
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
            return true;
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    static string SanitizeId(string raw)
    {
        var cleaned = new string(raw.Where(IsAsciiAlnumOrDash).Take(80).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? ((uint)raw.GetHashCode()).ToString() : cleaned;
    }

    static string GetDictStr(Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v as string ?? "" : "";

    static async Task<(string? File, Info? Info)> GetBing(int w, int h, HashSet<string> blocked)
    {
        HashSet<string> seen;
        await HistoryLock.WaitAsync();
        try { seen = File.Exists(HistoryFile) ? File.ReadAllLines(HistoryFile).ToHashSet() : new HashSet<string>(); }
        catch { seen = new HashSet<string>(); }
        finally { HistoryLock.Release(); }

        var shuffledMarkets = Markets.OrderBy(_ => NextRng(int.MaxValue)).ToList();
        var pool = new List<(string id, string url, string title, string desc, string link)>();

        async Task FetchMarkets(IEnumerable<string> mkts)
        {
            var results = await Task.WhenAll(mkts.Select(async mkt =>
            {
                var list = new List<(string id, string url, string title, string desc, string link)>();
                try
                {
                    var json = await DownloadStringAsync($"https://www.bing.com/HPImageArchive.aspx?format=js&idx={NextRng(0, 8)}&n=8&mkt={mkt}&uhd=1&uhdwidth={w}&uhdheight={h}");
                    var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                    if (root == null || !root.TryGetValue("images", out var imgsObj) || imgsObj is not ArrayList imgs) return list;
                    foreach (var obj in imgs)
                    {
                        if (obj is not Dictionary<string, object> im) continue;
                        var urlbase = GetDictStr(im, "urlbase");
                        if (string.IsNullOrEmpty(urlbase) || !urlbase.StartsWith("/")) continue;
                        var imgUrl = "https://www.bing.com" + urlbase + $"_UHD.jpg&w={w}&h={h}&rs=1&c=4";
                        if (!Uri.TryCreate(imgUrl, UriKind.Absolute, out var bingUri) || !bingUri.Host.Equals("www.bing.com", StringComparison.OrdinalIgnoreCase)) continue;
                        var part = urlbase.Contains("OHR.") ? urlbase.Split(new[] { "OHR." }, StringSplitOptions.None).Last().Split('_')[0] : urlbase;
                        var id = SanitizeId(part);
                        list.Add((id, imgUrl, GetDictStr(im, "title"), GetDictStr(im, "copyright"), GetDictStr(im, "copyrightlink")));
                    }
                }
                catch { }
                return list;
            }));
            foreach (var r in results) pool.AddRange(r);
        }

        await FetchMarkets(shuffledMarkets.Take(4));
        var candidates = pool.GroupBy(p => p.id).Select(g => g.First()).Where(p => !blocked.Contains("bing:" + p.id)).ToList();
        var fresh = candidates.Where(p => !seen.Contains(p.id)).ToList();

        if (fresh.Count == 0 && shuffledMarkets.Count > 4)
        {
            await FetchMarkets(shuffledMarkets.Skip(4));
            candidates = pool.GroupBy(p => p.id).Select(g => g.First()).Where(p => !blocked.Contains("bing:" + p.id)).ToList();
            fresh = candidates.Where(p => !seen.Contains(p.id)).ToList();
        }
        if (candidates.Count == 0) return (null, null);

        bool resetHistory = fresh.Count == 0;
        if (resetHistory) fresh = candidates;

        var pick = fresh[NextRng(fresh.Count)];
        var path = Path.Combine(Dir, $"bing_{pick.id}.jpg");
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            try
            {
                var bytes = await DownloadBytesAsync(pick.url, MaxImageBytes);
                if (!SaveImage(path, bytes)) return (null, null);
            }
            catch { return (null, null); }
        }
        else
        {
            try { File.SetLastWriteTime(path, DateTime.Now); } catch { }
        }

        await HistoryLock.WaitAsync();
        try
        {
            if (resetHistory) File.Delete(HistoryFile);
            File.AppendAllText(HistoryFile, pick.id + Environment.NewLine);
        }
        catch { }
        finally { HistoryLock.Release(); }

        var link = IsHttpUrl(pick.link) ? pick.link : "https://www.bing.com/search?q=" + Uri.EscapeDataString(pick.title + " " + pick.desc);
        return (path, new Info(pick.title, pick.desc, link, "bing:" + pick.id, path));
    }

    static async Task<(string? File, Info? Info)> GetPicsum(int w, int h, HashSet<string> blocked)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                string? picId = null;
                var bytes = await DownloadBytesAsync(
                    $"https://picsum.photos/{w}/{h}.jpg?random={NextRng(int.MaxValue)}",
                    MaxImageBytes,
                    headers =>
                    {
                        if (headers.TryGetValues("picsum-id", out var ids))
                            picId = ids.FirstOrDefault();
                    });
                if (!IsValidPicsumId(picId)) picId = null;
                if (picId != null && blocked.Contains("picsum:" + picId)) continue;

                var path = Path.Combine(Dir, $"picsum_{DateTime.Now:yyyyMMdd_HHmmss_fff}_{NextRng(100, 999)}.jpg");
                if (!SaveImage(path, bytes)) return (null, null);

                var info = new Info("Ảnh ngẫu nhiên (Picsum)", "", "https://picsum.photos", picId != null ? "picsum:" + picId : null, path);
                if (picId != null)
                {
                    try
                    {
                        var infoJson = await DownloadStringAsync($"https://picsum.photos/id/{picId}/info");
                        var doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(infoJson);
                        if (doc != null)
                        {
                            var author = GetDictStr(doc, "author");
                            var url = GetDictStr(doc, "url");
                            info = new Info("Ảnh ngẫu nhiên (Picsum)", "© " + author + " (Unsplash)", IsHttpUrl(url) ? url : "https://picsum.photos", "picsum:" + picId, path);
                        }
                    }
                    catch { }
                }
                return (path, info);
            }
            catch { return (null, null); }
        }
        return (null, null);
    }

    static async Task<(string? File, Info? Info)> GetNasa(HashSet<string> blocked)
    {
        try
        {
            var json = await DownloadStringAsync("https://api.nasa.gov/planetary/apod?api_key=DEMO_KEY&count=5");
            var arr = new JavaScriptSerializer().Deserialize<ArrayList>(json);
            if (arr == null) return (null, null);
            var items = new List<(string date, string title, string desc, string imgUrl)>();
            foreach (var obj in arr)
            {
                if (obj is not Dictionary<string, object> el) continue;
                if (GetDictStr(el, "media_type") != "image") continue;
                var date = GetDictStr(el, "date");
                if (string.IsNullOrEmpty(date) || blocked.Contains("nasa:" + date)) continue;
                var imgUrl = GetDictStr(el, "hdurl");
                if (!IsSafeDownloadUrl(imgUrl)) imgUrl = GetDictStr(el, "url");
                if (!IsSafeDownloadUrl(imgUrl)) continue;
                var title = GetDictStr(el, "title");
                if (string.IsNullOrEmpty(title)) title = "NASA APOD";
                var copy = GetDictStr(el, "copyright");
                copy = string.IsNullOrEmpty(copy) ? "NASA APOD" : "© " + copy;
                items.Add((date, title, copy, imgUrl));
            }
            if (items.Count == 0) return (null, null);
            var pick = items[NextRng(items.Count)];
            var bytes = await DownloadBytesAsync(pick.imgUrl, MaxImageBytes);
            var ext = DetectImageExt(bytes);
            if (ext == null) return (null, null);
            var path = Path.Combine(Dir, $"nasa_{SanitizeId(pick.date)}{ext}");
            if (!SaveImage(path, bytes)) return (null, null);
            var pageDate = pick.date.Length == 10 ? pick.date.Substring(2).Replace("-", "") : "";
            var link = pageDate.Length == 6 ? $"https://apod.nasa.gov/apod/ap{pageDate}.html" : "https://apod.nasa.gov/apod/";
            return (path, new Info(pick.title, pick.desc, link, "nasa:" + pick.date, path));
        }
        catch { return (null, null); }
    }

    static async Task<(string? File, Info? Info)> GetWiki(HashSet<string> blocked)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var dt = DateTime.UtcNow.AddDays(-NextRng(1, 365));
                var dateKey = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (blocked.Contains("wiki:" + dateKey)) continue;

                var json = await DownloadStringAsync($"https://api.wikimedia.org/feed/v1/wikipedia/en/featured/{dt.ToString("yyyy'/'MM'/'dd", CultureInfo.InvariantCulture)}");
                var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                if (root == null || !root.TryGetValue("image", out var imgObj) || imgObj is not Dictionary<string, object> img) continue;
                if (!img.TryGetValue("image", out var fullObj) || fullObj is not Dictionary<string, object> full) continue;
                var imgUrl = GetDictStr(full, "source");
                if (!IsSafeDownloadUrl(imgUrl)) continue;

                var title = GetDictStr(img, "title");
                if (string.IsNullOrEmpty(title)) title = "Wikimedia POTD";
                var desc = img.TryGetValue("description", out var dObj) && dObj is Dictionary<string, object> d ? GetDictStr(d, "text") : "";
                var bytes = await DownloadBytesAsync(imgUrl, MaxImageBytes);
                var ext = DetectImageExt(bytes);
                if (ext == null) continue;

                var path = Path.Combine(Dir, $"wiki_{dateKey}{ext}");
                if (!SaveImage(path, bytes)) continue;
                var cleanTitle = title.StartsWith("File:", StringComparison.OrdinalIgnoreCase) ? title.Substring(5) : title;
                var link = "https://commons.wikimedia.org/wiki/" + Uri.EscapeDataString(title.Replace(' ', '_'));
                return (path, new Info(cleanTitle, desc, link, "wiki:" + dateKey, path));
            }
            catch { }
        }
        return (null, null);
    }

    static (string? File, Info? Info) GetFromFolder(string folder, string label, HashSet<string> blocked)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return (null, null);
        var files = Directory.EnumerateFiles(folder)
            .Where(f => ImageExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Where(f => !blocked.Contains("file:" + f))
            .ToList();
        if (files.Count == 0) return (null, null);
        if (files.Count > 1 && current?.File != null)
            files.RemoveAll(f => string.Equals(f, current.File, StringComparison.OrdinalIgnoreCase));
        var pick = files[NextRng(files.Count)];
        return (pick, new Info(Path.GetFileNameWithoutExtension(pick), label, "", "file:" + pick, pick));
    }

    static (int, int) ScreenSize()
    {
        var screens = Screen.AllScreens;
        int w = screens.Length > 0 ? screens.Max(s => s.Bounds.Width) : (Screen.PrimaryScreen?.Bounds.Width ?? 1920);
        int h = screens.Length > 0 ? screens.Max(s => s.Bounds.Height) : (Screen.PrimaryScreen?.Bounds.Height ?? 1080);
        return (Math.Min(w, 3840), Math.Min(h, 2160));
    }

    static bool SetSingleWallpaper(string file, IEnumerable<string> keepFiles)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", true))
        {
            if (k != null)
            {
                k.SetValue("WallpaperStyle", "10");
                k.SetValue("TileWallpaper", "0");
            }
        }
        if (!Native.SystemParametersInfo(0x14, 0, file, 0x01 | 0x02)) return false;
        CleanupOldImages(keepFiles);
        return true;
    }

    static void CleanupOldImages(IEnumerable<string> keepFiles)
    {
        var keep = new HashSet<string>(keepFiles, StringComparer.OrdinalIgnoreCase);
        var old = new DirectoryInfo(Dir).GetFiles()
            .Where(f => f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTime)
            .Skip(30);
        foreach (var f in old)
        {
            if (!keep.Contains(f.FullName))
                try { f.Delete(); } catch { }
        }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string TaskName = "WallShuffle";
    static string StartupLnk => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "WallShuffle.lnk");

    static bool GetStartup()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        if (k?.GetValue("WallShuffle") is string val && string.Equals(val.Trim('"'), Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            return true;
        return File.Exists(StartupLnk) || Schtasks($"/Query /TN {TaskName}", 2000) == 0;
    }

    static void SetStartup(bool on)
    {
        if (!on)
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(RunKey, true); k?.DeleteValue("WallShuffle", false); } catch { }
            Schtasks($"/Delete /TN {TaskName} /F", 2000);
            try { File.Delete(StartupLnk); } catch { }
            return;
        }
        var exe = Application.ExecutablePath;
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            k.SetValue("WallShuffle", $"\"{exe}\"");
            if ((k.GetValue("WallShuffle") as string) != null) return;
        }
        catch { }
        if (Schtasks($"/Create /TN {TaskName} /TR \"\\\"{exe}\\\"\" /SC ONLOGON /RL LIMITED /F") == 0) return;
        try
        {
            dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            var lnk = sh.CreateShortcut(StartupLnk);
            lnk.TargetPath = exe; lnk.WorkingDirectory = Path.GetDirectoryName(exe); lnk.Save();
            if (File.Exists(StartupLnk)) return;
        }
        catch { }
        tray.ShowBalloonTip(3000, "WallShuffle", "Không thể bật chạy cùng Windows.", ToolTipIcon.Warning);
    }

    static int Schtasks(string args, int timeoutMs = 8000)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(timeoutMs);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch { return -1; }
    }
}
