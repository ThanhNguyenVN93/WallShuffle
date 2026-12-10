using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace WallShuffle;

// Tray tool: đổi hình nền từ Bing (nhiều thị trường = nhiều ảnh) + Picsum.
// Tải đúng độ phân giải màn hình, đặt style Fill => không vỡ, không méo.
static class Program
{
    static readonly string[] Markets = { "en-US", "ja-JP", "de-DE", "fr-FR", "en-GB", "en-AU", "en-IN", "zh-CN", "pt-BR", "it-IT", "es-ES", "en-CA" };
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "WallShuffle");
    static readonly string HistoryFile = Path.Combine(Dir, "seen.txt");
    static NotifyIcon tray = null!;
    static System.Windows.Forms.Timer timer = null!;
    static bool busy;
    static int intervalMin;   // 0 = tắt tự động

    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "WallShuffle_single", out bool first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        Directory.CreateDirectory(Dir);
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("WallShuffle/1.0");

        timer = new System.Windows.Forms.Timer();
        timer.Tick += async (_, _) => await Change(Source.Any);
        int saved = LoadInterval();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Ảnh Bing mới", null, async (_, _) => await Change(Source.Bing));
        menu.Items.Add("Ảnh ngẫu nhiên (Picsum)", null, async (_, _) => await Change(Source.Picsum));
        menu.Items.Add("Bất kỳ nguồn nào", null, async (_, _) => await Change(Source.Any));
        menu.Items.Add(new ToolStripSeparator());
        infoItem = new ToolStripMenuItem("? Thông tin ảnh hiện tại") { Enabled = false };
        infoItem.Click += (_, _) => OpenInfo();
        menu.Items.Add(infoItem);
        var auto = new ToolStripMenuItem("Tự đổi");
        foreach (var (label, m) in new[] { ("Tắt", 0), ("15 phút", 15), ("30 phút", 30), ("1 giờ", 60), ("3 giờ", 180), ("Mỗi ngày", 1440) })
        {
            var it = new ToolStripMenuItem(label) { Tag = m, Checked = m == saved };
            it.Click += (_, _) => { SetInterval(m, save: true); foreach (ToolStripMenuItem x in auto.DropDownItems) x.Checked = (int)x.Tag! == m; };
            auto.DropDownItems.Add(it);
        }
        menu.Items.Add(auto);
        var startup = new ToolStripMenuItem("Chạy cùng Windows") { Checked = GetStartup() };
        startup.Click += (_, _) => { SetStartup(!startup.Checked); startup.Checked = GetStartup(); };
        menu.Items.Add(startup);
        menu.Items.Add("Mở thư mục ảnh", null, (_, _) => { Directory.CreateDirectory(Dir); System.Diagnostics.Process.Start("explorer.exe", Dir); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Thoát", null, (_, _) => { exiting = true; tray.Visible = false; timer.Stop(); Application.Exit(); });

        tray = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application, Text = "WallShuffle", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += async (_, e) => { if (e.Button == MouseButtons.Left) await Change(Source.Any); };

        SetInterval(saved, save: false);
        try { if (File.Exists(InfoFile)) ApplyInfo(JsonSerializer.Deserialize<Info>(File.ReadAllText(InfoFile))); } catch { }
        Application.Run();
        timer.Dispose();
        menu.Dispose();
        tray.Dispose();
    }

    static bool exiting;

    static void SetInterval(int min, bool save)
    {
        intervalMin = Math.Clamp(min, 0, int.MaxValue / 60_000);
        timer.Stop();
        if (save) SaveInterval(intervalMin);
        if (intervalMin > 0) { timer.Interval = intervalMin * 60_000; timer.Start(); }
    }

    const string CfgKey = @"Software\WallShuffle";
    static int LoadInterval() { using var k = Registry.CurrentUser.OpenSubKey(CfgKey); return k?.GetValue("Interval") is int v && v >= 0 ? Math.Min(v, int.MaxValue / 60_000) : 0; }
    static void SaveInterval(int m) { try { using var k = Registry.CurrentUser.CreateSubKey(CfgKey); k.SetValue("Interval", m, RegistryValueKind.DWord); } catch { } }

    record Info(string Title, string Desc, string Link);
    static Info? current;
    static ToolStripMenuItem infoItem = null!;
    static string InfoFile => Path.Combine(Dir, "current.json");

    static void ApplyInfo(Info? i)
    {
        if (i != null) i = new Info(i.Title ?? "", i.Desc ?? "", i.Link ?? "");
        current = i;
        infoItem.Enabled = i != null && IsHttpUrl(i.Link);
        infoItem.Text = i == null ? "? Thông tin ảnh hiện tại" : "? " + Trunc(string.IsNullOrEmpty(i.Title) ? "Thông tin ảnh" : i.Title, 40);
        infoItem.ToolTipText = i?.Desc ?? "";
        tray.Text = i == null || string.IsNullOrEmpty(i.Title) ? "WallShuffle" : Trunc(i.Title, 60);
        try { if (i != null) { Directory.CreateDirectory(Dir); File.WriteAllText(InfoFile, JsonSerializer.Serialize(i)); } } catch { }
    }
    static string Trunc(string? t, int n) => string.IsNullOrEmpty(t) ? "" : (t.Length <= n ? t : t[..(n - 1)] + "…");
    static bool IsHttpUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    // Chỉ mở khi người dùng bấm vào mục này.
    static void OpenInfo()
    {
        if (current == null || !Uri.TryCreate(current.Link, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    enum Source { Bing, Picsum, Any }

    static async Task Change(Source src)
    {
        if (busy || exiting) return; busy = true;
        try
        {
            Directory.CreateDirectory(Dir);
            bool allowFallback = src == Source.Any || src == Source.Bing;
            if (src == Source.Any) src = Random.Shared.Next(3) == 0 ? Source.Picsum : Source.Bing;
            var (w, h) = ScreenSize();
            var (file, info) = src == Source.Bing ? await GetBing(w, h) : await GetPicsum(w, h);
            if (exiting) return;
            if (file == null && allowFallback)
                (file, info) = src == Source.Bing ? await GetPicsum(w, h) : await GetBing(w, h);
            if (exiting) return;
            if (file == null) { tray.ShowBalloonTip(2000, "WallShuffle", "Không tải được ảnh (kiểm tra mạng).", ToolTipIcon.Warning); return; }
            if (!SetWallpaper(file)) { tray.ShowBalloonTip(2000, "WallShuffle", "Không đặt được hình nền.", ToolTipIcon.Warning); return; }
            ApplyInfo(info);
        }
        catch (Exception ex) { if (!exiting) tray.ShowBalloonTip(3000, "WallShuffle", ex.Message, ToolTipIcon.Error); }
        finally { busy = false; }
    }

    static bool IsJpeg(byte[] b) => b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    static async Task<bool> SaveJpegAsync(string path, byte[] bytes)
    {
        if (!IsJpeg(bytes)) return false;
        var tmp = path + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
        return true;
    }

    static string SanitizeId(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Where(c => !invalid.Contains(c)).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? ((uint)raw.GetHashCode()).ToString() : cleaned;
    }

    // Bing: mỗi thị trường trả 8 ảnh gần nhất; gộp nhiều thị trường rồi chọn ảnh chưa dùng.
    static async Task<(string? File, Info? Info)> GetBing(int w, int h)
    {
        var seen = File.Exists(HistoryFile) ? File.ReadAllLines(HistoryFile).ToHashSet() : new HashSet<string>();
        var shuffledMarkets = Markets.OrderBy(_ => Random.Shared.Next()).ToList();
        var pool = new List<(string id, string url, string title, string desc, string link)>();

        async Task FetchMarkets(IEnumerable<string> mkts)
        {
            var results = await Task.WhenAll(mkts.Select(async mkt =>
            {
                var list = new List<(string id, string url, string title, string desc, string link)>();
                try
                {
                    var json = await Http.GetStringAsync($"https://www.bing.com/HPImageArchive.aspx?format=js&idx={Random.Shared.Next(0, 8)}&n=8&mkt={mkt}&uhd=1&uhdwidth={w}&uhdheight={h}");
                    using var doc = JsonDocument.Parse(json);
                    foreach (var im in doc.RootElement.GetProperty("images").EnumerateArray())
                    {
                        if (!im.TryGetProperty("urlbase", out var ub)) continue;
                        var urlbase = ub.GetString();
                        if (string.IsNullOrEmpty(urlbase) || !urlbase.StartsWith('/')) continue;
                        var part = urlbase.Contains("OHR.") ? urlbase.Split("OHR.").Last().Split('_')[0] : urlbase;
                        var id = SanitizeId(part);   // trùng ảnh giữa các thị trường
                        string Str(string n) => im.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "";
                        list.Add((id, "https://www.bing.com" + urlbase + $"_UHD.jpg&w={w}&h={h}&rs=1&c=4", Str("title"), Str("copyright"), Str("copyrightlink")));
                    }
                }
                catch { }
                return list;
            }));
            foreach (var r in results) pool.AddRange(r);
        }

        await FetchMarkets(shuffledMarkets.Take(4));
        var fresh = pool.DistinctBy(p => p.id).Where(p => !seen.Contains(p.id)).ToList();
        // Nếu 4 thị trường đầu đều đã xem, thử các thị trường còn lại trước khi xóa lịch sử.
        if (fresh.Count == 0 && shuffledMarkets.Count > 4)
        {
            await FetchMarkets(shuffledMarkets.Skip(4));
            fresh = pool.DistinctBy(p => p.id).Where(p => !seen.Contains(p.id)).ToList();
        }
        if (pool.Count == 0) return (null, null);
        if (fresh.Count == 0) { try { File.Delete(HistoryFile); } catch { } fresh = pool.DistinctBy(p => p.id).ToList(); }

        var pick = fresh[Random.Shared.Next(fresh.Count)];
        var path = Path.Combine(Dir, $"bing_{pick.id}.jpg");
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            try
            {
                var bytes = await Http.GetByteArrayAsync(pick.url);
                if (!await SaveJpegAsync(path, bytes)) return (null, null);
            }
            catch { return (null, null); }
        }
        else
        {
            // Làm mới thời gian ghi để ảnh vừa dùng lại không bị xóa nhầm khi dọn dẹp.
            try { File.SetLastWriteTime(path, DateTime.Now); } catch { }
        }
        File.AppendAllText(HistoryFile, pick.id + Environment.NewLine);
        var link = IsHttpUrl(pick.link) ? pick.link : "https://www.bing.com/search?q=" + Uri.EscapeDataString(pick.title + " " + pick.desc);
        return (path, new Info(pick.title, pick.desc, link));
    }

    // Picsum: ảnh ngẫu nhiên, yêu cầu đúng kích thước màn hình.
    static async Task<(string? File, Info? Info)> GetPicsum(int w, int h)
    {
        try
        {
            var path = Path.Combine(Dir, $"picsum_{DateTime.Now:yyyyMMdd_HHmmss_fff}.jpg");
            using var res = await Http.GetAsync($"https://picsum.photos/{w}/{h}.jpg?random={Random.Shared.Next()}");
            res.EnsureSuccessStatusCode();
            var bytes = await res.Content.ReadAsByteArrayAsync();
            if (!await SaveJpegAsync(path, bytes)) return (null, null);
            var info = new Info("Ảnh ngẫu nhiên (Picsum)", "", "https://picsum.photos");
            if (res.Headers.TryGetValues("picsum-id", out var ids))
            {
                try
                {
                    using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://picsum.photos/id/{ids.First()}/info"));
                    var author = doc.RootElement.GetProperty("author").GetString() ?? "";
                    var url = doc.RootElement.GetProperty("url").GetString();
                    info = new Info("Ảnh ngẫu nhiên (Picsum)", "© " + author + " (Unsplash)", IsHttpUrl(url) ? url! : "https://picsum.photos");
                }
                catch { }
            }
            return (path, info);
        }
        catch { return (null, null); }
    }

    static (int, int) ScreenSize()
    {
        var screens = Screen.AllScreens;
        int w = screens.Length > 0 ? screens.Max(s => s.Bounds.Width) : (Screen.PrimaryScreen?.Bounds.Width ?? 1920);
        int h = screens.Length > 0 ? screens.Max(s => s.Bounds.Height) : (Screen.PrimaryScreen?.Bounds.Height ?? 1080);
        // DPI-aware => Bounds là pixel thật. Giới hạn 3840x2160 để không tải quá nặng.
        return (Math.Min(w, 3840), Math.Min(h, 2160));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SystemParametersInfo(int action, int param, string value, int flags);

    static bool SetWallpaper(string file)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", true))
        {
            if (k != null)
            {
                k.SetValue("WallpaperStyle", "10"); // Fill: phủ kín, giữ tỉ lệ, không kéo giãn
                k.SetValue("TileWallpaper", "0");
            }
        }
        if (!SystemParametersInfo(0x14 /*SETDESKWALLPAPER*/, 0, file, 0x01 | 0x02)) return false;
        // Dọn bớt: giữ 30 ảnh mới nhất (luôn giữ lại file vừa đặt).
        foreach (var f in new DirectoryInfo(Dir).GetFiles("*.jpg").OrderByDescending(f => f.LastWriteTime).Skip(30))
        {
            if (!string.Equals(f.FullName, file, StringComparison.OrdinalIgnoreCase))
                try { f.Delete(); } catch { }
        }
        return true;
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string TaskName = "WallShuffle";
    static string StartupLnk => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "WallShuffle.lnk");

    static bool GetStartup()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        if (k?.GetValue("WallShuffle") is string val && string.Equals(val.Trim('"'), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            return true;
        return File.Exists(StartupLnk) || Schtasks($"/Query /TN {TaskName}", 2000) == 0;
    }

    // Ưu tiên khóa Run; nếu ghi lỗi (bị chặn/GPO) thì fallback: Task Scheduler -> shortcut Startup.
    static void SetStartup(bool on)
    {
        if (!on)
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(RunKey, true); k?.DeleteValue("WallShuffle", false); } catch { }
            Schtasks($"/Delete /TN {TaskName} /F");
            try { File.Delete(StartupLnk); } catch { }
            return;
        }
        var exe = Environment.ProcessPath!;
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            k.SetValue("WallShuffle", $"\"{exe}\"");
            if ((k.GetValue("WallShuffle") as string) != null) return;
        }
        catch { }
        // Fallback 1: Task Scheduler (cần quyền admin để tạo trigger đăng nhập)
        if (Schtasks($"/Create /TN {TaskName} /TR \"\\\"{exe}\\\"\" /SC ONLOGON /RL LIMITED /F") == 0) return;
        // Fallback 2: shortcut trong thư mục Startup (không cần admin)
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
