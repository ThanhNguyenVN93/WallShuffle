using System.Collections;
using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace WallShuffle;

sealed class ReleaseInfo
{
    public Version Version { get; }
    public string Tag { get; }
    public string ExeUrl { get; }
    public string ShaUrl { get; }
    public ReleaseInfo(Version version, string tag, string exeUrl, string shaUrl)
    {
        Version = version; Tag = tag; ExeUrl = exeUrl; ShaUrl = shaUrl;
    }
}

static class UpdateService
{
    public const string DefaultReleaseApiUrl = "https://api.github.com/repos/ThanhNguyenVN93/WallShuffle/releases/latest";
    public const string DefaultAllowedAssetPrefix = "https://github.com/ThanhNguyenVN93/WallShuffle/releases/download/";
    public const string TargetAssetName = "WallShuffle-Win7-x86.exe";
    const long MaxExeBytes = 150L * 1024 * 1024;
    const long MaxShaBytes = 64L * 1024;

    static readonly HttpClient NoRedirectHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    static UpdateService()
    {
        NoRedirectHttp.DefaultRequestHeaders.UserAgent.ParseAdd("WallShuffle/1.0");
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version is Version v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(1, 0, 0);

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (raw == null || string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw!.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s.Substring(0, plus);
        int dash = s.IndexOf('-');
        if (dash >= 0) s = s.Substring(0, dash);
        if (!Version.TryParse(s, out var parsed) || parsed is null) return false;
        version = new Version(parsed!.Major, Math.Max(0, parsed.Minor), Math.Max(0, parsed.Build));
        return true;
    }

    public static bool IsNewer(Version remote, Version current) => remote > current;

    public static ReleaseInfo? ParseRelease(string json, string allowedAssetPrefix = DefaultAllowedAssetPrefix, bool allowInsecureLocalhost = false)
    {
        var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        if (root == null) return null;
        if (root.TryGetValue("draft", out var d) && d is bool db && db) return null;
        if (root.TryGetValue("prerelease", out var p) && p is bool pb && pb) return null;
        if (!root.TryGetValue("tag_name", out var tagObj) || tagObj is not string tag) return null;
        if (!TryParseVersion(tag, out var ver)) return null;
        if (!root.TryGetValue("assets", out var assetsObj) || assetsObj is not ArrayList assets) return null;

        string? exeUrl = null, shaUrl = null;
        foreach (var item in assets)
        {
            if (item is not Dictionary<string, object> asset) continue;
            var name = asset.TryGetValue("name", out var n) ? n as string : null;
            var url = asset.TryGetValue("browser_download_url", out var u) ? u as string : null;
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var assetUri) || !IsTrustedUrl(assetUri, allowInsecureLocalhost)) continue;
            if (assetUri.Scheme == Uri.UriSchemeHttps && !assetUri.IsDefaultPort) continue;
            if (!assetUri.AbsoluteUri.StartsWith(allowedAssetPrefix, StringComparison.OrdinalIgnoreCase)) continue;

            if (string.Equals(name, TargetAssetName, StringComparison.OrdinalIgnoreCase)) exeUrl = assetUri.AbsoluteUri;
            else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) shaUrl = assetUri.AbsoluteUri;
        }
        if (exeUrl == null || shaUrl == null) return null;
        return new ReleaseInfo(ver, tag, exeUrl, shaUrl);
    }

    public static string? ParseSha256(string sumsText, string targetFileName = TargetAssetName)
    {
        foreach (var line in sumsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim().TrimStart('\uFEFF');
            int sep = trimmed.IndexOfAny(new[] { ' ', '\t' });
            if (sep <= 0) continue;
            var hex = trimmed.Substring(0, sep).Trim();
            var name = trimmed.Substring(sep + 1).Trim().TrimStart('*');
            if (!string.Equals(Path.GetFileName(name), targetFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (hex.Length == 64 && hex.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                return hex.ToLowerInvariant();
        }
        return null;
    }

    public static bool VerifySha256(string filePath, string expectedHex)
    {
        if (!File.Exists(filePath) || expectedHex.Length != 64) return false;
        using var fs = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        var actualHex = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        var target = expectedHex.ToLowerInvariant();
        int diff = actualHex.Length ^ target.Length;
        for (int i = 0; i < actualHex.Length && i < target.Length; i++) diff |= actualHex[i] ^ target[i];
        return diff == 0;
    }

    public static bool IsTrustedUrl(Uri uri, bool allowInsecureLocalhost = false)
    {
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Scheme == Uri.UriSchemeHttp)
            return allowInsecureLocalhost && (uri.Host == "127.0.0.1" || uri.Host == "localhost");
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort) return false;
        var host = uri.Host;
        return host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<byte[]> DownloadTrustedBytesAsync(string url, long maxBytes, bool allowInsecureLocalhost = false, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeoutCts.Token;

        var current = url;
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!Uri.TryCreate(current, UriKind.Absolute, out var uri) || !IsTrustedUrl(uri, allowInsecureLocalhost))
                throw new InvalidOperationException("Blocked untrusted update URL.");

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var res = await NoRedirectHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            int code = (int)res.StatusCode;
            if ((code == 301 || code == 302 || code == 303 || code == 307 || code == 308) && res.Headers.Location != null)
            {
                var next = res.Headers.Location.IsAbsoluteUri ? res.Headers.Location : new Uri(uri, res.Headers.Location);
                current = next.AbsoluteUri;
                continue;
            }
            res.EnsureSuccessStatusCode();
            if (res.Content.Headers.ContentLength is long len && (len < 0 || len > maxBytes))
                throw new InvalidOperationException("Update asset exceeds maximum size.");

            using var stream = await res.Content.ReadAsStreamAsync();
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buf, 0, buf.Length, token)) > 0)
            {
                if (ms.Length + read > maxBytes)
                    throw new InvalidOperationException("Update asset exceeds maximum size.");
                ms.Write(buf, 0, read);
            }
            return ms.ToArray();
        }
        throw new InvalidOperationException("Too many redirects while downloading update.");
    }

    public static void CleanupOldBinary(string currentExePath)
    {
        Task.Run(async () =>
        {
            var dir = Path.GetDirectoryName(currentExePath);
            var exeName = Path.GetFileName(currentExePath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(exeName)) return;

            for (int attempt = 0; attempt < 6; attempt++)
            {
                bool anyLeft = false;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, exeName + "*.old"))
                    {
                        try { File.Delete(f); }
                        catch { anyLeft = true; }
                    }
                }
                catch { }
                if (!anyLeft) return;
                await Task.Delay(500);
            }
        });
    }

    static void MoveOverwrite(string src, string dst)
    {
        if (File.Exists(dst)) File.Delete(dst);
        File.Move(src, dst);
    }

    public static async Task<bool> CheckAndApplySilentAsync(
        Action prepareRestart,
        Func<bool> releaseMutex,
        Action exitApp,
        Action<string>? notify = null,
        CancellationToken ct = default,
        string releaseApiUrl = DefaultReleaseApiUrl,
        string allowedAssetPrefix = DefaultAllowedAssetPrefix,
        bool allowInsecureLocalhost = false)
    {
        var jsonBytes = await DownloadTrustedBytesAsync(releaseApiUrl, 512 * 1024, allowInsecureLocalhost, ct);
        var rel = ParseRelease(Encoding.UTF8.GetString(jsonBytes), allowedAssetPrefix, allowInsecureLocalhost);
        if (rel == null || !IsNewer(rel.Version, CurrentVersion)) return false;

        var shaBytes = await DownloadTrustedBytesAsync(rel.ShaUrl, MaxShaBytes, allowInsecureLocalhost, ct);
        var expectedHex = ParseSha256(Encoding.UTF8.GetString(shaBytes))
            ?? throw new InvalidDataException("SHA256SUMS.txt missing WallShuffle.exe checksum.");

        var exeBytes = await DownloadTrustedBytesAsync(rel.ExeUrl, MaxExeBytes, allowInsecureLocalhost, ct);
        ct.ThrowIfCancellationRequested();

        var currentExe = Application.ExecutablePath;
        var dir = Path.GetDirectoryName(currentExe)!;
        var stagedPath = Path.Combine(dir, $"WallShuffle.{Guid.NewGuid():N}.update.tmp");
        try
        {
            File.WriteAllBytes(stagedPath, exeBytes);
            if (!VerifySha256(stagedPath, expectedHex))
                throw new InvalidDataException("SHA-256 verification failed for downloaded update.");

            ct.ThrowIfCancellationRequested();
            notify?.Invoke($"Đang tự cập nhật lên {rel.Tag}...");

            var oldPath = currentExe + ".old";
            if (File.Exists(oldPath))
            {
                try { File.Delete(oldPath); }
                catch { oldPath = $"{currentExe}.{Guid.NewGuid():N}.old"; }
            }

            MoveOverwrite(currentExe, oldPath);
            try
            {
                MoveOverwrite(stagedPath, currentExe);
            }
            catch
            {
                if (!File.Exists(currentExe) && File.Exists(oldPath))
                    try { File.Move(oldPath, currentExe); } catch { }
                throw;
            }

            prepareRestart();
            bool released = releaseMutex();
            try
            {
                using var proc = Process.Start(new ProcessStartInfo(currentExe)
                {
                    UseShellExecute = false,
                    WorkingDirectory = dir
                });
                if (proc == null) throw new InvalidOperationException("Failed to start updated executable.");
            }
            catch
            {
                if (File.Exists(oldPath))
                {
                    try { MoveOverwrite(oldPath, currentExe); } catch { }
                }
                if (released) exitApp();
                throw;
            }

            exitApp();
            return true;
        }
        finally
        {
            if (File.Exists(stagedPath)) try { File.Delete(stagedPath); } catch { }
        }
    }
}
