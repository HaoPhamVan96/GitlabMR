using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GitLabMR;

/// <summary>
/// Đăng nhập web (vd px-uat sau Kong OIDC / Microsoft) để app gọi được API cần cookie phiên.
/// Photino không lấy được cookie HttpOnly, nên mở Edge / Chrome có sẵn với profile riêng (Platform.AppData/GitLabMR/weblogin)
/// + cổng debug ngẫu nhiên chỉ trên 127.0.0.1, đọc cookie qua CDP (Storage.getCookies) khi trang đã vào được, rồi đóng trình duyệt.
/// Profile giữ phiên Microsoft nên lần sau thử chạy ẩn (headless) trước, chỉ hiện cửa sổ khi phải đăng nhập lại.
/// </summary>
public static class WebLogin
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Trình duyệt ưu tiên: "" / "edge" = Edge trước (tự đăng nhập bằng tài khoản Windows), "chrome" = Chrome trước.</summary>
    public static string Prefer { get; set; } = "";
    private static string? _exe;
    private static bool IsChrome(string exe) => exe.Contains("Chrome", StringComparison.OrdinalIgnoreCase);
    /// <summary>Profile riêng của app (không đụng profile hằng ngày); Chrome và Edge mỗi cái 1 thư mục.</summary>
    public static string ProfileDir => Path.Combine(Platform.AppData, "GitLabMR", _exe != null && IsChrome(_exe) ? "weblogin-chrome" : "weblogin");

    public static string? FindBrowser()
    {
        var list = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
            {
                if (string.IsNullOrEmpty(root)) continue;
                list.Add(Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"));
                list.Add(Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"));
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var apps in new[] { "/Applications", Path.Combine(home, "Applications") })
            {
                list.Add(Path.Combine(apps, "Microsoft Edge.app", "Contents", "MacOS", "Microsoft Edge"));
                list.Add(Path.Combine(apps, "Google Chrome.app", "Contents", "MacOS", "Google Chrome"));
            }
        }
        var found = list.Where(File.Exists).ToList();
        return Prefer.Equals("chrome", StringComparison.OrdinalIgnoreCase)
            ? found.FirstOrDefault(IsChrome) ?? found.FirstOrDefault()
            : found.FirstOrDefault(x => !IsChrome(x)) ?? found.FirstOrDefault();
    }

    /// <summary>
    /// Mở trình duyệt tới <paramref name="baseUrl"/>, chờ tới khi <paramref name="test"/> (gọi bằng chuỗi cookie) trả true.
    /// Trả chuỗi header Cookie cho host của baseUrl, hoặc null (hết giờ / người dùng đóng cửa sổ).
    /// </summary>
    public static async Task<string?> LoginAsync(string baseUrl, bool headless, Func<string, Task<bool>> test, Action<string>? log, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(headless ? TimeSpan.Zero : TimeSpan.FromSeconds(1), ct))
            throw new InvalidOperationException("Đang mở cửa sổ đăng nhập rồi.");
        string exe;
        try { exe = _exe = FindBrowser() ?? throw new InvalidOperationException("Không thấy Microsoft Edge / Google Chrome trên máy – cần 1 trong 2 để đăng nhập."); }
        catch { Gate.Release(); throw; }
        Process? proc = null;
        try
        {
            Directory.CreateDirectory(ProfileDir);
            var portFile = Path.Combine(ProfileDir, "DevToolsActivePort");
            // Lần trước bị bỏ dở (app tắt / cập nhật giữa chừng): trình duyệt cũ còn giữ profile thì lần mở mới thoát ngay → đóng nó trước
            await CloseStaleAsync(portFile, ct);
            try { File.Delete(portFile); } catch { }
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in new[]
            {
                "--user-data-dir=" + ProfileDir, "--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1",
                "--no-first-run", "--no-default-browser-check", "--disable-sync",
            }) psi.ArgumentList.Add(a);
            if (headless) { psi.ArgumentList.Add("--headless=new"); psi.ArgumentList.Add(baseUrl); }
            else { psi.ArgumentList.Add("--app=" + baseUrl); psi.ArgumentList.Add("--window-size=520,720"); }
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Không mở được trình duyệt.");

            // Cổng debug: trình duyệt ghi vào DevToolsActivePort (dòng 1) khi đã sẵn sàng
            int port = 0;
            for (var i = 0; i < 100 && port == 0; i++)
            {
                await Task.Delay(150, ct);
                try { if (File.Exists(portFile)) int.TryParse(File.ReadLines(portFile).FirstOrDefault(), out port); } catch { }
                if (proc.HasExited) throw new InvalidOperationException("Trình duyệt tắt ngay khi mở (profile đăng nhập đang bị cửa sổ khác giữ?).");
            }
            if (port == 0) throw new InvalidOperationException("Không đọc được cổng debug của trình duyệt.");

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var ver = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/version", ct));
            var wsUrl = (string?)ver?["webSocketDebuggerUrl"] ?? throw new InvalidOperationException("Trình duyệt không trả địa chỉ CDP.");
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(wsUrl), ct);
            var host = new Uri(baseUrl).Host;
            var until = DateTime.Now + (headless ? TimeSpan.FromSeconds(45) : TimeSpan.FromMinutes(5));
            var id = 0;
            string? last = null;
            while (DateTime.Now < until && !proc.HasExited)
            {
                await Task.Delay(1500, ct);
                var res = await CallAsync(ws, ++id, "Storage.getCookies", ct);
                var cookies = (res?["cookies"] as JsonArray ?? new JsonArray())
                    .Select(c => (Name: (string?)c?["name"] ?? "", Value: (string?)c?["value"] ?? "", Domain: ((string?)c?["domain"] ?? "").TrimStart('.')))
                    .Where(c => c.Name.Length > 0 && (host.Equals(c.Domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + c.Domain, StringComparison.OrdinalIgnoreCase)))
                    .GroupBy(c => c.Name).Select(g => g.OrderByDescending(c => c.Domain.Length).First())
                    .Select(c => $"{c.Name}={c.Value}").ToList();
                if (cookies.Count == 0) continue;
                var header = string.Join("; ", cookies);
                if (header == last) continue;
                last = header;
                if (await test(header))
                {
                    try { await CallAsync(ws, ++id, "Browser.close", ct); } catch { }
                    return header;
                }
            }
            if (proc.HasExited && !headless) log?.Invoke("Cửa sổ đăng nhập đã đóng trước khi vào được trang.");
            return null;
        }
        finally
        {
            try { if (proc is { HasExited: false }) { if (!proc.WaitForExit(3000)) proc.Kill(true); } } catch { }
            proc?.Dispose();
            Gate.Release();
        }
    }

    /// <summary>Đóng trình duyệt cũ còn chạy với profile đăng nhập (chỉ tiến trình dùng đúng thư mục ProfileDir).</summary>
    private static async Task CloseStaleAsync(string portFile, CancellationToken ct)
    {
        if (!InUse()) return;
        // Còn cổng debug: xin đóng nhẹ nhàng qua CDP
        try
        {
            if (File.Exists(portFile) && int.TryParse(File.ReadLines(portFile).FirstOrDefault(), out var port) && port > 0)
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                var ver = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/version", ct));
                if ((string?)ver?["webSocketDebuggerUrl"] is { } u)
                {
                    using var ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri(u), ct);
                    try { await CallAsync(ws, 1, "Browser.close", ct); } catch { }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        for (var i = 0; i < 20 && InUse(); i++) await Task.Delay(250, ct);
        if (!InUse()) return;
        // Không đóng được: dừng hẳn các tiến trình trình duyệt có --user-data-dir là thư mục này
        try
        {
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                var dir = ProfileDir.Replace("'", "''");
                psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command",
                    $"Get-CimInstance Win32_Process -Filter \"Name='msedge.exe' OR Name='chrome.exe'\" | Where-Object {{ ($_.CommandLine + ' ') -like '*{dir}[\" ]*' }} | ForEach-Object {{ Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }}" })
                    psi.ArgumentList.Add(a);
            }
            else
            {
                psi = new ProcessStartInfo("/usr/bin/pkill") { UseShellExecute = false };
                psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("--user-data-dir=" + ProfileDir);
            }
            using var p = Process.Start(psi);
            if (p != null) await p.WaitForExitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        for (var i = 0; i < 20 && InUse(); i++) await Task.Delay(250, ct);
        if (!OperatingSystem.IsWindows()) try { File.Delete(Path.Combine(ProfileDir, "SingletonLock")); } catch { }
    }

    /// <summary>Profile đang bị 1 trình duyệt giữ? Windows: file "lockfile" bị khoá; macOS / Linux: còn "SingletonLock".</summary>
    private static bool InUse()
    {
        if (OperatingSystem.IsWindows())
        {
            var lf = Path.Combine(ProfileDir, "lockfile");
            if (!File.Exists(lf)) return false;
            try { using var f = new FileStream(lf, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
            catch (IOException) { return true; }
            catch { return false; }
        }
        return new FileInfo(Path.Combine(ProfileDir, "SingletonLock")).LinkTarget != null || File.Exists(Path.Combine(ProfileDir, "SingletonLock"));
    }

    private static async Task<JsonNode?> CallAsync(ClientWebSocket ws, int id, string method, CancellationToken ct)
    {
        var req = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id, method }));
        await ws.SendAsync(req, WebSocketMessageType.Text, true, ct);
        var buf = new byte[64 * 1024];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do { r = await ws.ReceiveAsync(buf, cts.Token); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
            if (r.MessageType == WebSocketMessageType.Close) throw new WebSocketException("CDP đóng kết nối");
            var msg = JsonNode.Parse(ms.ToArray());
            if ((int?)msg?["id"] != id) continue;   // sự kiện / trả lời khác
            if (msg?["error"] is { } err) throw new InvalidOperationException("CDP: " + (string?)err["message"]);
            return msg?["result"];
        }
    }

    /// <summary>Gộp Set-Cookie của response vào chuỗi cookie đang có (Kong làm mới phiên qua Set-Cookie).</summary>
    public static string MergeSetCookie(string header, HttpResponseMessage res)
    {
        if (!res.Headers.TryGetValues("Set-Cookie", out var sets)) return header;
        var dict = header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        var order = dict.Keys.ToList();
        foreach (var s in sets)
        {
            var first = s.Split(';')[0].Split('=', 2);
            if (first.Length != 2) continue;
            var name = first[0].Trim();
            var expired = s.Contains("Max-Age=0", StringComparison.OrdinalIgnoreCase) || s.Contains("01 Jan 1970", StringComparison.OrdinalIgnoreCase);
            if (expired) { dict.Remove(name); order.Remove(name); continue; }
            if (!dict.ContainsKey(name)) order.Add(name);
            dict[name] = first[1].Trim();
        }
        return string.Join("; ", order.Where(dict.ContainsKey).Select(k => $"{k}={dict[k]}"));
    }

    public static bool IsLoginResponse(HttpResponseMessage res) =>
        res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
        || ((int)res.StatusCode is >= 300 and < 400 && res.Headers.Location?.Host.Contains("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase) == true);
}
