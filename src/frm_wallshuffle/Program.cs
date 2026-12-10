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
    static readonly Random Rng = new();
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
            it.Click += (_, _) => { SetInterval(m); foreach (ToolStripMenuItem x in auto.DropDownItems) x.Checked = (int)x.Tag! == m; };
            auto.DropDownItems.Add(it);
        }
        menu.Items.Add(auto);
        var startup = new ToolStripMenuItem("Chạy cùng Windows") { Checked = GetStartup() };
        startup.Click += (_, _) => { SetStartup(!startup.Checked); startup.Checked = GetStartup(); };
        menu.Items.Add(startup);
        menu.Items.Add("Mở thư mục ảnh", null, (_, _) => System.Diagnostics.Process.Start("explorer.exe", Dir));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Thoát", null, (_, _) => { tray.Visible = false; Application.Exit(); });

        tray = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application, Text = "WallShuffle", ContextMenuStrip = menu, Visible = true };
        tray.MouseClick += async (_, e) => { if (e.Button == MouseButtons.Left) await Change(Source.Any); };

        SetInterval(saved);
        try { if (File.Exists(InfoFile)) ApplyInfo(JsonSerializer.Deserialize<Info>(File.ReadAllText(InfoFile))); } catch { }
        Application.Run();
    }

    static void SetInterval(int min)
    {
        intervalMin = min; timer.Stop(); SaveInterval(min);
        if (min > 0) { timer.Interval = min * 60_000; timer.Start(); }
    }

    const string CfgKey = @"Software\WallShuffle";
    static int LoadInterval() { using var k = Registry.CurrentUser.OpenSubKey(CfgKey); return k?.GetValue("Interval") is int v && v >= 0 ? v : 0; }
    static void SaveInterval(int m) { try { using var k = Registry.CurrentUser.CreateSubKey(CfgKey); k.SetValue("Interval", m, RegistryValueKind.DWord); } catch { } }

    record Info(string Title, string Desc, string Link);
    static Info? pending, current;
    static ToolStripMenuItem infoItem = null!;
    static string InfoFile => Path.Combine(Dir, "current.json");

    static void ApplyInfo(Info? i)
    {
        current = i;
        infoItem.Enabled = i != null;
        infoItem.Text = i == null ? "? Thông tin ảnh hiện tại" : "? " + Trunc(i.Title, 40);
        infoItem.ToolTipText = i?.Desc ?? "";
        tray.Text = i == null ? "WallShuffle" : Trunc(i.Title, 60);
        try { if (i != null) File.WriteAllText(InfoFile, JsonSerializer.Serialize(i)); } catch { }
    }
    static string Trunc(string t, int n) => t.Length <= n ? t : t[..(n - 1)] + "…";

    // Chỉ mở khi người dùng bấm vào mục này.
    static void OpenInfo()
    {
        if (current == null) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(current.Link) { UseShellExecute = true }); } catch { }
    }

    enum Source { Bing, Picsum, Any }

    static async Task Change(Source src)
    {
        if (busy) return; busy = true;
        try
        {
            if (src == Source.Any) src = Rng.Next(3) == 0 ? Source.Picsum : Source.Bing;
            var (w, h) = ScreenSize();
            string? file = src == Source.Bing ? await GetBing(w, h) : await GetPicsum(w, h);
            if (file == null && src == Source.Bing) file = await GetPicsum(w, h);
            if (file == null) { tray.ShowBalloonTip(2000, "WallShuffle", "Không tải được ảnh (kiểm tra mạng).", ToolTipIcon.Warning); return; }
            SetWallpaper(file);
            ApplyInfo(pending);
        }
        catch (Exception ex) { tray.ShowBalloonTip(3000, "WallShuffle", ex.Message, ToolTipIcon.Error); }
        finally { busy = false; }
    }

    // Bing: mỗi thị trường trả 8 ảnh gần nhất; gộp nhiều thị trường rồi chọn ảnh chưa dùng.
    static async Task<string?> GetBing(int w, int h)
    {
        var seen = File.Exists(HistoryFile) ? File.ReadAllLines(HistoryFile).ToHashSet() : new HashSet<string>();
        var pool = new List<(string id, string url, string title, string desc, string link)>();
        foreach (var mkt in Markets.OrderBy(_ => Rng.Next()).Take(4))
        {
            try
            {
                var json = await Http.GetStringAsync($"https://www.bing.com/HPImageArchive.aspx?format=js&idx={Rng.Next(0, 8)}&n=8&mkt={mkt}&uhd=1&uhdwidth={w}&uhdheight={h}");
                using var doc = JsonDocument.Parse(json);
                foreach (var im in doc.RootElement.GetProperty("images").EnumerateArray())
                {
                    var urlbase = im.GetProperty("urlbase").GetString()!;
                    var id = urlbase.Split("OHR.").Last().Split('_')[0];   // trùng ảnh giữa các thị trường
                    string Str(string n) => im.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "";
                    pool.Add((id, "https://www.bing.com" + urlbase + $"_UHD.jpg&w={w}&h={h}&rs=1&c=4", Str("title"), Str("copyright"), Str("copyrightlink")));
                }
            }
            catch { }
        }
        var fresh = pool.DistinctBy(p => p.id).Where(p => !seen.Contains(p.id)).ToList();
        if (fresh.Count == 0) { File.Delete(HistoryFile); fresh = pool.DistinctBy(p => p.id).ToList(); }
        if (fresh.Count == 0) return null;
        var pick = fresh[Rng.Next(fresh.Count)];
        var path = Path.Combine(Dir, $"bing_{pick.id}.jpg");
        if (!File.Exists(path)) await File.WriteAllBytesAsync(path, await Http.GetByteArrayAsync(pick.url));
        File.AppendAllText(HistoryFile, pick.id + Environment.NewLine);
        var link = string.IsNullOrEmpty(pick.link) ? "https://www.bing.com/search?q=" + Uri.EscapeDataString(pick.title + " " + pick.desc) : pick.link;
        pending = new Info(pick.title, pick.desc, link);
        return path;
    }

    // Picsum: ảnh ngẫu nhiên, yêu cầu đúng kích thước màn hình.
    static async Task<string?> GetPicsum(int w, int h)
    {
        try
        {
            var path = Path.Combine(Dir, $"picsum_{DateTime.Now:yyyyMMdd_HHmmss}.jpg");
            using var res = await Http.GetAsync($"https://picsum.photos/{w}/{h}.jpg?random={Rng.Next()}");
            res.EnsureSuccessStatusCode();
            await File.WriteAllBytesAsync(path, await res.Content.ReadAsByteArrayAsync());
            pending = new Info("Ảnh ngẫu nhiên (Picsum)", "", "https://picsum.photos");
            if (res.Headers.TryGetValues("picsum-id", out var ids))
            {
                try
                {
                    using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://picsum.photos/id/{ids.First()}/info"));
                    var author = doc.RootElement.GetProperty("author").GetString() ?? "";
                    var url = doc.RootElement.GetProperty("url").GetString() ?? "https://picsum.photos";
                    pending = new Info("Ảnh ngẫu nhiên (Picsum)", "© " + author + " (Unsplash)", url);
                }
                catch { }
            }
            return path;
        }
        catch { return null; }
    }

    static (int, int) ScreenSize()
    {
        var b = Screen.PrimaryScreen!.Bounds;
        // DPI-aware => b là pixel thật. Giới hạn 3840x2160 để không tải quá nặng.
        return (Math.Min(b.Width, 3840), Math.Min(b.Height, 2160));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SystemParametersInfo(int action, int param, string value, int flags);

    static void SetWallpaper(string file)
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", true)!)
        {
            k.SetValue("WallpaperStyle", "10"); // Fill: phủ kín, giữ tỉ lệ, không kéo giãn
            k.SetValue("TileWallpaper", "0");
        }
        SystemParametersInfo(0x14 /*SETDESKWALLPAPER*/, 0, file, 0x01 | 0x02);
        // Dọn bớt: giữ 30 ảnh mới nhất
        foreach (var f in new DirectoryInfo(Dir).GetFiles("*.jpg").OrderByDescending(f => f.LastWriteTime).Skip(30)) try { f.Delete(); } catch { }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string TaskName = "WallShuffle";
    static string StartupLnk => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "WallShuffle.lnk");

    static bool GetStartup()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("WallShuffle") != null || File.Exists(StartupLnk) || Schtasks($"/Query /TN {TaskName}") == 0;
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
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true)!;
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

    static int Schtasks(string args)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit(8000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch { return -1; }
    }
}
