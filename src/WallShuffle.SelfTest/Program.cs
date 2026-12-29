using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using WallShuffle;

void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("ASSERTION FAILED: " + msg);
}

// 1. TryParseVersion & IsNewer
Assert(UpdateService.TryParseVersion("v1.0.3", out var v103) && v103 == new Version(1, 0, 3), "parse v1.0.3");
Assert(UpdateService.TryParseVersion("1.0.2", out var v102) && v102 == new Version(1, 0, 2), "parse 1.0.2");
Assert(UpdateService.IsNewer(v103, v102), "1.0.3 > 1.0.2");
Assert(!UpdateService.IsNewer(v102, v103), "1.0.2 not > 1.0.3");
Assert(!UpdateService.TryParseVersion("invalid", out _), "reject invalid version");

// 2. ParseRelease (valid, draft, prerelease, untrusted URL, path traversal)
var validJson = """
{
  "tag_name": "v1.0.3",
  "draft": false,
  "prerelease": false,
  "assets": [
    { "name": "WallShuffle.exe", "browser_download_url": "https://github.com/ThanhNguyenVN93/WallShuffle/releases/download/v1.0.3/WallShuffle.exe" },
    { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/ThanhNguyenVN93/WallShuffle/releases/download/v1.0.3/SHA256SUMS.txt" }
  ]
}
""";
var rel = UpdateService.ParseRelease(validJson);
Assert(rel != null && rel.Version == new Version(1, 0, 3), "ParseRelease valid");
Assert(UpdateService.ParseRelease(validJson.Replace("\"draft\": false", "\"draft\": true")) == null, "reject draft");
Assert(UpdateService.ParseRelease(validJson.Replace("\"prerelease\": false", "\"prerelease\": true")) == null, "reject prerelease");
Assert(UpdateService.ParseRelease(validJson.Replace("https://github.com/ThanhNguyenVN93/WallShuffle/releases/download/", "https://evil.com/dl/")) == null, "reject untrusted asset prefix");

var traversalJson = validJson.Replace(
    "https://github.com/ThanhNguyenVN93/WallShuffle/releases/download/v1.0.3/WallShuffle.exe",
    "https://github.com/ThanhNguyenVN93/WallShuffle/releases/download/../../Attacker/Repo/releases/download/v1.0/WallShuffle.exe");
Assert(UpdateService.ParseRelease(traversalJson) == null, "reject path traversal prefix bypass");

// 3. ParseSha256 (including UTF-8 BOM) & VerifySha256
var tmp = Path.GetTempFileName();
try
{
    var data = Encoding.UTF8.GetBytes("test-binary-payload");
    File.WriteAllBytes(tmp, data);
    var expectedHex = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    var sums = $"\uFEFF{expectedHex}  WallShuffle.exe\n0000000000000000000000000000000000000000000000000000000000000000  Other.exe\n";
    Assert(UpdateService.ParseSha256(sums) == expectedHex, "ParseSha256 with BOM");
    Assert(UpdateService.VerifySha256(tmp, expectedHex), "VerifySha256 valid");
    Assert(!UpdateService.VerifySha256(tmp, new string('a', 64)), "VerifySha256 mismatch");
}
finally
{
    if (File.Exists(tmp)) File.Delete(tmp);
}

// 4. IsTrustedUrl
Assert(UpdateService.IsTrustedUrl(new Uri("https://github.com/a/b")), "allow github.com https");
Assert(UpdateService.IsTrustedUrl(new Uri("https://objects.githubusercontent.com/a/b")), "allow githubusercontent https");
Assert(!UpdateService.IsTrustedUrl(new Uri("http://github.com/a/b")), "block http downgrade");
Assert(!UpdateService.IsTrustedUrl(new Uri("https://evil.com/a/b")), "block non-github host");
Assert(!UpdateService.IsTrustedUrl(new Uri("https://user@github.com/a/b")), "block userinfo in url");
Assert(!UpdateService.IsTrustedUrl(new Uri("https://github.com:8443/a/b")), "block non-default port");

// 5. DownloadTrustedBytesAsync (redirect blocking, size cap, valid fetch)
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;

var serverTask = Task.Run(async () =>
{
    for (int i = 0; i < 3; i++)
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        var buf = new byte[4096];
        int read = await stream.ReadAsync(buf);
        var reqText = Encoding.ASCII.GetString(buf, 0, read);
        string resp;
        if (reqText.Contains("GET /redir-evil "))
            resp = "HTTP/1.1 302 Found\r\nLocation: https://evil.com/bad.exe\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        else if (reqText.Contains("GET /big "))
            resp = "HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\n" + new string('A', 100);
        else
            resp = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp));
    }
});

bool threwRedir = false;
try { await UpdateService.DownloadTrustedBytesAsync($"http://127.0.0.1:{port}/redir-evil", 1024, allowInsecureLocalhost: true); }
catch (InvalidOperationException) { threwRedir = true; }
Assert(threwRedir, "block 302 redirect to untrusted host");

bool threwSize = false;
try { await UpdateService.DownloadTrustedBytesAsync($"http://127.0.0.1:{port}/big", 10, allowInsecureLocalhost: true); }
catch (InvalidOperationException) { threwSize = true; }
Assert(threwSize, "enforce maxBytes");

var okBytes = await UpdateService.DownloadTrustedBytesAsync($"http://127.0.0.1:{port}/ok", 1024, allowInsecureLocalhost: true);
Assert(Encoding.ASCII.GetString(okBytes) == "OK", "valid localhost download");

await serverTask;
Console.WriteLine("All WallShuffle.SelfTest checks PASSED.");
