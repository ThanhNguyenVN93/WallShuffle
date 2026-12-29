using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace WallShuffle;

sealed record ReleaseInfo(Version Version, string Tag, string ExeUrl, string ShaUrl);

static class UpdateService
{
    public const string DefaultReleaseApiUrl = "https://api.github.com/repos/ThanhNguyenVN93/WallShuffle/releases/latest";
    public const string DefaultAllowedAssetPrefix = "https://github.com/ThanhNguyenVN93/WallShuffle/releases/download/";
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
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s[1..];
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        int dash = s.IndexOf('-');
        if (dash >= 0) s = s[..dash];
        if (!Version.TryParse(s, out var parsed) || parsed == null) return false;
        version = new Version(parsed.Major, Math.Max(0, parsed.Minor), Math.Max(0, parsed.Build));
        return true;
    }

    public static bool IsNewer(Version remote, Version current) => remote > current;

    public static ReleaseInfo? ParseRelease(string json, string allowedAssetPrefix = DefaultAllowedAssetPrefix, bool allowInsecureLocalhost = false)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        if (!root.TryGetProperty("tag_name", out var tagEl)) return null;
        var tag = tagEl.GetString();
        if (!TryParseVersion(tag, out var ver)) return null;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        string? exeUrl = null, shaUrl = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url)) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var assetUri) || !IsTrustedUrl(assetUri, allowInsecureLocalhost)) continue;
            if (assetUri.Scheme == Uri.UriSchemeHttps && !assetUri.IsDefaultPort) continue;
            if (!assetUri.AbsoluteUri.StartsWith(allowedAssetPrefix, StringComparison.OrdinalIgnoreCase)) continue;

            if (string.Equals(name, "WallShuffle.exe", StringComparison.OrdinalIgnoreCase)) exeUrl = assetUri.AbsoluteUri;
            else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) shaUrl = assetUri.AbsoluteUri;
        }
        if (exeUrl == null || shaUrl == null) return null;
        return new ReleaseInfo(ver, tag!, exeUrl, shaUrl);
    }

    public static string? ParseSha256(string sumsText, string targetFileName = "WallShuffle.exe")
    {
        foreach (var line in sumsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim().TrimStart('\uFEFF');
            int sep = trimmed.IndexOfAny(new[] { ' ', '\t' });
            if (sep <= 0) continue;
            var hex = trimmed[..sep].Trim();
            var name = trimmed[(sep + 1)..].Trim().TrimStart('*');
            if (!string.Equals(Path.GetFileName(name), targetFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (hex.Length == 64 && hex.All(Uri.IsHexDigit)) return hex.ToLowerInvariant();
        }
        return null;
    }

    public static bool VerifySha256(string filePath, string expectedHex)
    {
        if (!File.Exists(filePath) || expectedHex.Length != 64) return false;
        using var fs = File.OpenRead(filePath);
        var hash = SHA256.HashData(fs);
        var actualHex = Convert.ToHexString(hash).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(actualHex),
            System.Text.Encoding.ASCII.GetBytes(expectedHex.ToLowerInvariant()));
    }

    public static bool IsTrustedUrl(Uri uri, bool allowInsecureLocalhost = false)
    {
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Scheme == Uri.UriSchemeHttp)
            return allowInsecureLocalhost && (uri.Host is "127.0.0.1" or "localhost");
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
            if (code is 301 or 302 or 303 or 307 or 308 && res.Headers.Location != null)
            {
                var next = res.Headers.Location.IsAbsoluteUri ? res.Headers.Location : new Uri(uri, res.Headers.Location);
                current = next.AbsoluteUri;
                continue;
            }
            res.EnsureSuccessStatusCode();
            if (res.Content.Headers.ContentLength is long len && (len < 0 || len > maxBytes))
                throw new InvalidOperationException("Update asset exceeds maximum size.");

            using var stream = await res.Content.ReadAsStreamAsync(token);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buf, token)) > 0)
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
        _ = Task.Run(async () =>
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
        var rel = ParseRelease(System.Text.Encoding.UTF8.GetString(jsonBytes), allowedAssetPrefix, allowInsecureLocalhost);
        if (rel == null || !IsNewer(rel.Version, CurrentVersion)) return false;

        var shaBytes = await DownloadTrustedBytesAsync(rel.ShaUrl, MaxShaBytes, allowInsecureLocalhost, ct);
        var expectedHex = ParseSha256(System.Text.Encoding.UTF8.GetString(shaBytes))
            ?? throw new InvalidDataException("SHA256SUMS.txt missing WallShuffle.exe checksum.");

        var exeBytes = await DownloadTrustedBytesAsync(rel.ExeUrl, MaxExeBytes, allowInsecureLocalhost, ct);
        ct.ThrowIfCancellationRequested();

        var currentExe = Environment.ProcessPath!;
        var dir = Path.GetDirectoryName(currentExe)!;
        var stagedPath = Path.Combine(dir, $"WallShuffle.{Guid.NewGuid():N}.update.tmp");
        try
        {
            await File.WriteAllBytesAsync(stagedPath, exeBytes, ct);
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

            File.Move(currentExe, oldPath, overwrite: true);
            try
            {
                File.Move(stagedPath, currentExe, overwrite: true);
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
                // Khôi phục binary cũ và thoát gọn để không chạy tiếp thiếu Mutex
                if (File.Exists(oldPath))
                {
                    try { File.Move(oldPath, currentExe, overwrite: true); } catch { }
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
