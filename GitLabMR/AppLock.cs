using System.Text.Json.Nodes;

namespace GitLabMR;

/// <summary>Cấu hình khoá app (toàn app, lưu trong config.json). Mặc định tắt.</summary>
public sealed class LockConfig
{
    public bool Enabled { get; set; }
    public bool OnStart { get; set; } = true;       // mở app
    public bool OnTray { get; set; } = true;        // mở lại từ khay
    public bool OnWinLock { get; set; } = true;     // khoá màn hình / ngủ
    public bool IdleEnabled { get; set; } = true;
    public int IdleMin { get; set; } = 15;          // không thao tác
    public int GraceMin { get; set; } = 30;         // nhớ xác thực cho thao tác mức 2 (1440 = tới khi khoá lại)
    /// <summary>Cách xác thực: device = PIN / mật khẩu máy; app = mật khẩu tự đặt cho app; either = chọn 1 trong 2 khi mở.</summary>
    public string Mode { get; set; } = "device";
    /// <summary>Mật khẩu app đã băm (PBKDF2-SHA256, không lưu chữ thật): "pbkdf2$vòng$salt$hash".</summary>
    public string? AppPasswordHash { get; set; }
    /// <summary>Từng thao tác nhạy cảm bật / tắt (thiếu = bật).</summary>
    public Dictionary<string, bool> Actions { get; set; } = new();
}

/// <summary>
/// Khoá app bằng xác thực của máy (Windows Hello / Touch ID / mật khẩu máy). Khoá chỉ che giao diện và chặn thao tác của người dùng,
/// Auto và bot Zalo vẫn chạy nền. Mức 1: luôn hỏi (đổi quyền truy cập). Mức 2: hỏi, nhớ vài phút (ghi lên Gerrit / GitLab).
/// Lối thoát nếu hỏng: biến môi trường GITLABMR_NOLOCK=1, hoặc xoá mục "Lock" trong config.json.
/// </summary>
public sealed partial class AppHost
{
    private static readonly string[] LockTier1 = { "autoReal", "secrets", "autoRules", "claude", "zalo", "lockcfg" };
    private static readonly string[] LockTier2 = { "merge", "submit", "proxy", "pipeline", "auto", "update", "trayPause", "trayQuit" };

    private volatile bool _locked;
    private readonly SemaphoreSlim _appAuthGate = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<JsonNode>> _authReplies = new();
    private int _pwFails; private DateTime _pwBlockedUntil = DateTime.MinValue;
    /// <summary>Gọi từ Program: đưa cửa sổ chính lên trước (thao tác từ khay cần hộp mật khẩu app).</summary>
    public Action? ShowMainWindow { get; set; }

    private bool HasAppPassword => !string.IsNullOrEmpty(_cfg.Lock.AppPasswordHash);
    /// <summary>Chế độ đang dùng: chưa đặt mật khẩu app thì luôn là PIN / mật khẩu máy.</summary>
    private string LockMode => HasAppPassword && _cfg.Lock.Mode is "app" or "either" ? _cfg.Lock.Mode : "device";

    private static string HashPassword(string pw)
    {
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        const int iter = 200_000;
        var h = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(pw, salt, iter, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${iter}${Convert.ToBase64String(salt)}${Convert.ToBase64String(h)}";
    }

    private static bool VerifyPassword(string pw, string? stored)
    {
        try
        {
            var p = (stored ?? "").Split('$');
            if (p.Length != 4 || p[0] != "pbkdf2") return false;
            var h = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(pw, Convert.FromBase64String(p[2]), int.Parse(p[1]), System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(h, Convert.FromBase64String(p[3]));
        }
        catch { return false; }
    }
    private DateTime _authAt = DateTime.MinValue;
    private bool _lockInit;
    private readonly SemaphoreSlim _authGate = new(1, 1);

    private static bool LockDisabledByEnv => Environment.GetEnvironmentVariable("GITLABMR_NOLOCK") == "1";
    public bool LockActive => !LockDisabledByEnv && _cfg.Lock.Enabled && (DeviceAuth.Supported || LockMode == "app");
    /// <summary>Mặc định "Gọn" cho thao tác chưa cấu hình: chỉ hỏi khi tắt Chạy thử, sửa token, đổi cấu hình khoá (đỡ phiền); còn lại do tuỳ chọn người dùng.</summary>
    private static readonly string[] LockDefaultOn = { "autoReal", "secrets", "lockcfg" };
    private bool ActionOn(string id) => _cfg.Lock.Actions.TryGetValue(id, out var v) ? v : LockDefaultOn.Contains(id);

    private void SendLockState(bool prompt = false) =>
        Send(new { type = "lock", locked = _locked && LockActive, active = LockActive, prompt, idleOn = _cfg.Lock.IdleEnabled, idleMin = _cfg.Lock.IdleMin, mode = LockMode });

    private async Task SendLockCfgAsync()
    {
        var (hello, detail) = DeviceAuth.Supported ? await DeviceAuth.CheckAsync() : (false, "Chưa hỗ trợ hệ điều hành này");
        var c = _cfg.Lock;
        Send(new
        {
            type = "lockCfg", supported = DeviceAuth.Supported, hello, detail, mac = OperatingSystem.IsMacOS(), env = LockDisabledByEnv,
            cfg = new { c.Enabled, c.OnStart, c.OnTray, c.OnWinLock, c.IdleEnabled, c.IdleMin, c.GraceMin, c.Mode, hasAppPassword = HasAppPassword, actions = LockTier1.Concat(LockTier2).ToDictionary(x => x, ActionOn) },
            tier1 = LockTier1, tier2 = LockTier2,
        });
    }

    /// <summary>Gọi lúc UI sẵn sàng: mở app thì khoá ngay (nếu bật).</summary>
    private void InitLock()
    {
        if (!_lockInit)
        {
            _lockInit = true;
            _locked = LockActive && _cfg.Lock.OnStart;
            if (DeviceAuth.Supported) HookSessionEvents();
        }
        SendLockState(prompt: _locked);
        _ = SendLockCfgAsync();
    }

    /// <summary>Khoá ngay (idle, Win+L, mở lại từ khay…). prompt: tự bật hộp xác thực khi hiện lại.</summary>
    public void LockNow(string why, bool prompt = false)
    {
        if (!LockActive) return;
        _locked = true;
        _authAt = DateTime.MinValue;
        Log($"[Khoá] Đã khoá ({why})", LogKind.Info);
        SendLockState(prompt);
    }

    public void LockOnTrayRestore() { if (LockActive && _cfg.Lock.OnTray) LockNow("mở lại từ khay", prompt: true); }

    private bool _sessionHooked;
    private void HookSessionEvents()
    {
        if (_sessionHooked || !OperatingSystem.IsWindows()) return;
        _sessionHooked = true;
#if WINDOWS
        try
        {
            Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
            {
                if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect
                    && LockActive && _cfg.Lock.OnWinLock) LockNow("Windows khoá màn hình");
            };
            Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
            {
                if (e.Mode == Microsoft.Win32.PowerModes.Suspend && LockActive && _cfg.Lock.OnWinLock) LockNow("máy ngủ");
            };
        }
        catch { /* không nghe được sự kiện Windows thì vẫn còn khoá theo idle / mở app */ }
#endif
    }

    /// <summary>Hộp xác thực của máy. Thành công thì mở khoá và nhớ lúc xác thực.</summary>
    private string _lastAuthMsg = "";

    /// <summary>Xác thực theo chế độ đã chọn: PIN / mật khẩu máy, mật khẩu app, hoặc cả hai (người dùng chọn 1).</summary>
    private async Task<bool> AuthenticateAsync(string reason, bool passwordOnly = false)
    {
        var mode = LockMode;
        if (mode == "device") return await DeviceAuthenticateAsync(reason, passwordOnly);
        _lastAuthMsg = "";
        await _appAuthGate.WaitAsync();
        try { return await AppAuthenticateAsync(reason, allowDevice: mode == "either"); }
        finally { _appAuthGate.Release(); }
    }

    /// <summary>Hộp nhập mật khẩu app trong giao diện (có nút dùng PIN / mật khẩu máy nếu chế độ "cả hai").</summary>
    private async Task<bool> AppAuthenticateAsync(string reason, bool allowDevice)
    {
        if ((DateTime.Now - _authAt).TotalSeconds < 2 && !_locked) return true;
        var id = Guid.NewGuid().ToString("N")[..8];
        var tcs = new TaskCompletionSource<JsonNode>();
        lock (_authReplies) _authReplies[id] = tcs;
        try
        {
            Send(new { type = "authPrompt", id, reason, allowDevice, locked = _locked, canForgot = DeviceAuth.Supported });
            while (true)
            {
                var done = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMinutes(5)));
                if (done != tcs.Task) { _lastAuthMsg = "Hết thời gian chờ"; return false; }
                var reply = tcs.Task.Result;
                if (Bool(reply, "cancel")) { _lastAuthMsg = "Đã huỷ"; return false; }
                if (Bool(reply, "device") && allowDevice) return await DeviceAuthenticateAsync(reason, false);
                if (Bool(reply, "forgot") && DeviceAuth.Supported)
                {
                    // Quên mật khẩu app: xác nhận bằng PIN / mật khẩu máy, đúng thì xoá mật khẩu app và về chế độ PIN máy (đặt lại trong 🔒)
                    if (await DeviceAuthenticateAsync("Quên mật khẩu app – xác nhận bằng PIN / mật khẩu máy", false))
                    {
                        _cfg.Lock.AppPasswordHash = null; _cfg.Lock.Mode = "device"; TrySave();
                        DeviceAuth.Log("App password: đã xoá sau khi xác nhận bằng PIN máy (quên mật khẩu)");
                        SendLockState(); await SendLockCfgAsync();
                        Send(new { type = "toast", text = "Đã xoá mật khẩu app – đặt lại trong 🔒" });
                        return true;
                    }
                    Send(new { type = "authError", id, text = _lastAuthMsg.Length > 0 ? _lastAuthMsg : "Chưa xác nhận được bằng PIN máy" });
                    tcs = new TaskCompletionSource<JsonNode>();
                    lock (_authReplies) _authReplies[id] = tcs;
                    continue;
                }
                var wait = (_pwBlockedUntil - DateTime.Now).TotalSeconds;
                if (wait > 0) { Send(new { type = "authError", id, text = $"Nhập sai quá nhiều lần – thử lại sau {Math.Ceiling(wait)} giây" }); }
                else if (VerifyPassword((string?)reply["pwd"] ?? "", _cfg.Lock.AppPasswordHash))
                {
                    _pwFails = 0; _locked = false; _authAt = DateTime.Now;
                    DeviceAuth.Log("App password: OK");
                    SendLockState();
                    return true;
                }
                else
                {
                    _pwFails++;
                    DeviceAuth.Log($"App password: sai ({_pwFails})");
                    if (_pwFails >= 5) { _pwBlockedUntil = DateTime.Now.AddSeconds(30); _pwFails = 0; }
                    Send(new { type = "authError", id, text = _pwFails == 0 ? "Sai 5 lần – thử lại sau 30 giây" : "Sai mật khẩu" });
                }
                tcs = new TaskCompletionSource<JsonNode>();
                lock (_authReplies) _authReplies[id] = tcs;
            }
        }
        finally
        {
            lock (_authReplies) _authReplies.Remove(id);
            Send(new { type = "authDone", id });
        }
    }

    private async Task<bool> DeviceAuthenticateAsync(string reason, bool passwordOnly = false)
    {
        _lastAuthMsg = "";
        DeviceAuth.Log($"Authenticate: \"{reason}\" passwordOnly={passwordOnly} locked={_locked}");
        await _authGate.WaitAsync();
        try
        {
            if ((DateTime.Now - _authAt).TotalSeconds < 2 && !_locked) return true; // vừa xác thực xong cho thao tác khác
            try { _window.Invoke(() => { }); } catch { }
            var r = await DeviceAuth.VerifyAsync(reason, SafeWindowHandle(), passwordOnly);
            if (r.Ok)
            {
                _locked = false; _authAt = DateTime.Now;
                SendLockState();
                return true;
            }
            DeviceAuth.Log($"Authenticate: thất bại – canceled={r.Canceled} {r.Message}");
            _lastAuthMsg = r.Canceled ? "Đã huỷ – bấm Mở khoá để thử lại" : r.Message;
            if (!r.Canceled) Send(new { type = "toast", text = r.Message, err = true });
            return false;
        }
        finally { _authGate.Release(); }
    }

    private IntPtr SafeWindowHandle() { try { return _window.WindowHandle; } catch { return IntPtr.Zero; } }

    /// <summary>Thao tác cần xác thực chưa? Mức 1 luôn hỏi; mức 2 hỏi trừ khi còn trong thời gian nhớ.</summary>
    public async Task<bool> RequireAsync(string actionId, string reason)
    {
        if (!LockActive || !ActionOn(actionId)) return true;
        var tier1 = LockTier1.Contains(actionId);
        if (!_locked && !tier1 && _cfg.Lock.GraceMin > 0 && (DateTime.Now - _authAt).TotalMinutes < _cfg.Lock.GraceMin) return true;
        return await AuthenticateAsync(reason);
    }

    // ---------------------------------------------------------------- gắn thao tác nhạy cảm theo tin nhắn từ UI
    private static string Norm(IEnumerable<string> l) => string.Join(",", l.Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).OrderBy(x => x));

    private List<string> SensitiveIds(string type, JsonNode m)
    {
        var ids = new List<string>();
        switch (type)
        {
            case "run": if (!Bool(m, "dryRun")) ids.Add("merge"); break;
            case "schedAdd": case "schedRun": ids.Add("merge"); break;
            case "submitChanges": ids.Add("submit"); break;
            case "proxyPush": ids.Add("proxy"); break;
            case "pipeRun": case "pipeRerun": case "pipeCancel": case "pipeRetry": case "jobRetry": case "pipeRetryFailed": ids.Add("pipeline"); break;
            case "autoRun": ids.Add("auto"); break;
            case "applyUpdate": ids.Add("update"); break;
            case "deleteWs": case "wsQr": ids.Add("secrets"); break;
            case "connect": if (Str(m, "token").Length > 0) ids.Add("secrets"); break;
            case "lockSave": if (LockActive) ids.Add("lockcfg"); break;
            case "autoSave":
            {
                var f = _ws.Auto;
                if (f == null || Bool(m, "enabled") != f.Enabled) ids.Add("auto");
                if (!Bool(m, "dryRun") && (f?.DryRun ?? true)) ids.Add("autoReal");
                if (f != null)
                {
                    if (Norm(SplitList(Str(m, "reviewers"))) != Norm(f.Reviewers) || Norm(SplitList(Str(m, "owners"))) != Norm(f.Owners)
                        || (m["xlsxRepos"] != null && Norm(SplitList(Str(m, "xlsxRepos"))) != Norm(f.XlsxRepos))
                        || Str(m, "branch") != (f.Branch ?? "") || Str(m, "gitlabWs") != (f.GitLabWs ?? "")
                        || Str(m, "gitlabTarget") != (f.GitLabTarget ?? "") || Str(m, "gitlabSource") != f.GitLabSource)
                        ids.Add("autoRules");
                    try
                    {
                        if (m["proxyList"] is JsonArray pl)
                        {
                            var now = ParseProxyList(pl).Select(x => $"{x.Project}|{x.Branch}|{x.Target}");
                            if (Norm(now) != Norm(f.Proxies.Select(x => $"{x.Project}|{x.Branch}|{x.Target}"))) ids.Add("autoRules");
                        }
                    }
                    catch { ids.Add("autoRules"); }
                    if (Bool(m, "conflictFix") != f.ConflictFix || Str(m, "claudePath") != (f.ClaudePath ?? "")) ids.Add("claude");
                    var chats = ParseChatsSafe(m);
                    if (Str(m, "zaloToken").Length > 0 || Bool(m, "clearZalo") || Norm(chats) != Norm(f.ChatList.Select(c => c.Id))) ids.Add("zalo");
                    if (Str(m, "argoSecret").Length > 0 || (m["argoUrl"] != null && Str(m, "argoUrl") != (f.ArgoUrl ?? "")) || (m["argoUser"] != null && Str(m, "argoUser") != (f.ArgoUser ?? "")))
                        ids.Add("secrets");
                }
                break;
            }
        }
        return ids.Where(ActionOn).Distinct().ToList();
    }

    private static List<string> ParseChatsSafe(JsonNode m)
    {
        try { return ParseChats(m).Select(c => c.Id).ToList(); } catch { return new(); }
    }

    private static string LockReason(string type, List<string> ids) => type switch
    {
        "run" => "Tạo MR / merge / tạo branch",
        "submitChanges" => "+2 và Submit change",
        "proxyPush" => "Đẩy file proxy",
        "pipeRun" => "Chạy pipeline mới",
        "pipeRerun" => "Chạy lại step",
        "pipeCancel" or "pipeRetry" => "Thao tác pipeline",
        "autoRun" => "Quét Auto ngay",
        "applyUpdate" => "Cập nhật và khởi động lại",
        "deleteWs" or "connect" => "Đổi token / workspace",
        "wsQr" => "Hiện mã QR workspace (có token)",
        "lockSave" => "Đổi cấu hình khoá",
        "autoSave" => ids.Contains("autoReal") ? "Chuyển Auto sang chạy thật" : "Lưu cấu hình Auto",
        _ => "Xác thực",
    };

    /// <summary>true = cho chạy tiếp. Cần xác thực mà không qua thì chặn và báo UI.</summary>
    private async Task<bool> GateAsync(string type, JsonNode m)
    {
        if (!LockActive) return true;
        var ids = SensitiveIds(type, m);
        if (ids.Count == 0) return true;
        var strongest = ids.FirstOrDefault(LockTier1.Contains) ?? ids[0];
        if (await RequireAsync(strongest, LockReason(type, ids))) return true;
        Send(new { type = "lockDenied", action = type });
        return false;
    }

    // ---------------------------------------------------------------- tin nhắn khoá từ UI (không qua gate)
    private async Task LockMessageAsync(string type, JsonNode m)
    {
        switch (type)
        {
            case "authReply":
            {
                TaskCompletionSource<JsonNode>? t;
                lock (_authReplies) _authReplies.TryGetValue(Str(m, "id"), out t);
                t?.TrySetResult(m);
                break;
            }
            case "unlock":
                var okUnlock = await AuthenticateAsync("Mở khoá GitLab MR", passwordOnly: Bool(m, "pwd")); // pwd: dùng mật khẩu máy thay Hello
                SendLockState();
                Send(new { type = "unlockResult", ok = okUnlock, text = _lastAuthMsg });
                break;
            case "lockNow":
                LockNow("không thao tác");
                break;
            case "lockTest":
            {
                var r = await DeviceAuth.VerifyAsync("Thử xác thực GitLab MR", SafeWindowHandle());
                Send(new { type = "lockTestResult", ok = r.Ok, text = r.Ok ? "Xác thực OK" : r.Canceled ? "Đã huỷ" : r.Message });
                break;
            }
            case "lockSave":
            {
                var wasActive = LockActive;
                var enable = Bool(m, "enabled");
                var mode = Str(m, "mode") is "app" or "either" ? Str(m, "mode") : "device";
                var newPw = (string?)m["newPassword"] ?? "";
                if (newPw.Length > 0 && newPw.Length < 4) throw new GitLabException("Mật khẩu app tối thiểu 4 ký tự.");
                if (Bool(m, "clearPassword") && newPw.Length == 0 && mode != "device") throw new GitLabException("Muốn xoá mật khẩu app thì chọn chế độ \"Chỉ PIN / mật khẩu máy\".");
                if (mode != "device" && newPw.Length == 0 && !HasAppPassword) throw new GitLabException("Đặt mật khẩu app trước (ô Mật khẩu mới).");
                if (enable && mode != "app" && !DeviceAuth.Supported) throw new GitLabException("Hệ điều hành này chưa hỗ trợ khoá bằng xác thực máy.");
                if (enable && !wasActive && mode != "app")
                {
                    // Bật lần đầu: phải xác thực được ngay, tránh tự khoá mình ngoài app
                    var r = await DeviceAuth.VerifyAsync("Bật khoá GitLab MR", SafeWindowHandle());
                    if (!r.Ok) throw new GitLabException("Chưa bật khoá: " + (r.Canceled ? "bạn đã huỷ xác thực" : r.Message));
                }
                var c = _cfg.Lock;
                c.Mode = mode;
                if (newPw.Length > 0) c.AppPasswordHash = HashPassword(newPw);
                else if (Bool(m, "clearPassword")) c.AppPasswordHash = null;
                c.Enabled = enable;
                c.OnStart = Bool(m, "onStart"); c.OnTray = Bool(m, "onTray"); c.OnWinLock = Bool(m, "onWinLock");
                c.IdleEnabled = Bool(m, "idleEnabled"); c.IdleMin = Math.Clamp((int?)m["idleMin"] ?? 15, 1, 600);
                c.GraceMin = Math.Clamp((int?)m["graceMin"] ?? 30, 0, 1440);
                if (m["actions"] is JsonObject ao)
                    foreach (var id in LockTier1.Concat(LockTier2)) c.Actions[id] = ao[id] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : LockDefaultOn.Contains(id);
                if (enable && !wasActive) { _authAt = DateTime.Now; _locked = false; }
                if (!enable) _locked = false;
                TrySave();
                SendLockState();
                await SendLockCfgAsync();
                Send(new { type = "toast", text = enable ? "Đã bật khoá app" : "Đã tắt khoá app" });
                break;
            }
        }
    }
}
