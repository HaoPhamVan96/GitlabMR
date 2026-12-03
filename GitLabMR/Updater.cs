using System.Reflection;
using Velopack;

namespace GitLabMR;

/// <summary>
/// Tự cập nhật qua Velopack.
/// - Bản cài bằng Setup.exe (Windows): kiểm tra GitHub Releases, tải ngầm bản mới; bấm "Cập nhật" là khởi động lại
///   vào bản mới, không bấm thì bản mới được cài khi đóng app (ApplyOnExit).
/// - Bản không cài qua Velopack (macOS, exe chạy trực tiếp, bản build tay): chỉ báo có bản mới + link tải.
/// Không dùng GitHub API (bị giới hạn 60 lần/giờ theo IP công ty) mà đọc thẳng file qua link releases/latest/download.
/// Mọi lỗi đều nuốt: cập nhật hỏng không bao giờ được làm hỏng app.
/// </summary>
public sealed class Updater
{
    public const string RepoUrl = "https://github.com/HaoPhamVan96/GitlabMR";
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private readonly Action<object> _send;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UpdateManager? _mgr;
    private VelopackAsset? _ready;      // đã tải xong, chờ khởi động lại
    private object _last;               // trạng thái gửi UI gần nhất (gửi lại khi UI nạp lại)
    private readonly string? _macApp;   // macOS cài bằng zip (kéo đè Applications): đường dẫn GitLabMR.app, tự thay được
    private string? _availVer;          // bản mới báo ở nhánh không-Velopack
    private bool _zipBusy;

    public Updater(Action<object> send)
    {
        _send = send;
        _macApp = FindMacApp();
        _last = State("idle");
        try
        {
            // GITLABMR_UPDATE_URL: trỏ sang thư mục / URL khác để test
            var feed = Environment.GetEnvironmentVariable("GITLABMR_UPDATE_URL");
            var mgr = new UpdateManager(string.IsNullOrWhiteSpace(feed) ? RepoUrl + "/releases/latest/download" : feed.Trim());
            if (mgr.IsInstalled) _mgr = mgr;
        }
        catch { _mgr = null; }
    }

    /// <summary>true = cài qua Velopack, tự cập nhật được; false = chỉ báo có bản mới.</summary>
    public bool CanSelfUpdate => _mgr != null;
    /// <summary>macOS cài bằng zip: tự tải zip bản mới, thay GitLabMR.app rồi mở lại (không cần Velopack / .pkg).</summary>
    public bool CanZipUpdate => _mgr == null && _macApp != null;

    private static string? FindMacApp()
    {
        try
        {
            if (!OperatingSystem.IsMacOS() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64) return null;
            var exe = Environment.ProcessPath ?? "";
            var i = exe.IndexOf(".app/Contents/", StringComparison.Ordinal);
            if (i < 0) return null;
            var app = exe[..(i + 4)];
            var probe = Path.Combine(Path.GetDirectoryName(app)!, ".gitlabmr-w" + Environment.ProcessId);   // thư mục chứa app phải ghi được
            File.WriteAllText(probe, ""); File.Delete(probe);
            return app;
        }
        catch { return null; }
    }

    public string CurrentVersion
    {
        get
        {
            try { if (_mgr?.CurrentVersion is { } v) return v.ToString(); } catch { }
            var a = Assembly.GetExecutingAssembly().GetName().Version;
            return a == null ? "0.0.0" : $"{a.Major}.{a.Minor}.{Math.Max(0, a.Build)}";
        }
    }

    private object State(string state, string? version = null, int progress = 0, string? error = null) => new
    {
        type = "update", state, current = CurrentVersion, version, progress, error,
        canSelfUpdate = CanSelfUpdate, zipUpdate = CanZipUpdate, url = RepoUrl + "/releases/latest",
    };

    private void Emit(object s) { _last = s; _send(s); }
    public void Resend() => _send(_last);

    /// <summary>Kiểm tra lần đầu sau vài giây rồi định kỳ mỗi 6 giờ.</summary>
    public void Start(CancellationToken stop) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), stop);
            while (!stop.IsCancellationRequested)
            {
                await CheckAsync(manual: false);
                await Task.Delay(Interval, stop);
            }
        }
        catch (OperationCanceledException) { }
    });

    public async Task CheckAsync(bool manual)
    {
        if (!await _gate.WaitAsync(0)) return; // đang kiểm tra / đang tải
        try
        {
            if (_ready != null) { Emit(State("ready", _ready.Version.ToString())); return; }
            if (manual) Emit(State("checking"));
            if (_mgr != null) await CheckVelopackAsync(manual);
            else await CheckLatestTagAsync(manual);
        }
        catch (Exception ex)
        {
            // Tự kiểm tra lỗi (mất mạng, chặn GitHub…) thì im lặng; chỉ báo khi người dùng bấm kiểm tra
            Emit(manual ? State("error", error: ex.Message) : State("idle"));
        }
        finally { _gate.Release(); }
    }

    private async Task CheckVelopackAsync(bool manual)
    {
        var mgr = _mgr!;
        if (mgr.UpdatePendingRestart is { } pending) // đã tải ở lần trước, chưa áp dụng
        {
            _ready = pending;
            Emit(State("ready", pending.Version.ToString()));
            return;
        }
        var info = await mgr.CheckForUpdatesAsync();
        if (info == null) { Emit(State(manual ? "latest" : "idle")); return; }

        var ver = info.TargetFullRelease.Version.ToString();
        var lastPct = -1;
        Emit(State("downloading", ver));
        await mgr.DownloadUpdatesAsync(info, p =>
        {
            if (p - lastPct < 5 && p < 100) return; // giảm số lần gửi UI
            lastPct = p;
            Emit(State("downloading", ver, p));
        });
        _ready = info.TargetFullRelease;
        Emit(State("ready", ver));
    }

    /// <summary>Không cài qua Velopack: lấy tag của release mới nhất qua redirect của /releases/latest.</summary>
    private async Task CheckLatestTagAsync(bool manual)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GitLabMR-updater");
        using var req = new HttpRequestMessage(HttpMethod.Head, RepoUrl + "/releases/latest");
        using var res = await http.SendAsync(req);
        var final = res.RequestMessage?.RequestUri?.AbsolutePath ?? "";
        var tag = final[(final.LastIndexOf('/') + 1)..].TrimStart('v', 'V');
        if (Version.TryParse(tag, out var latest) && Version.TryParse(CurrentVersion, out var cur) && latest > cur)
            { _availVer = latest.ToString(); Emit(State("available", _availVer)); }
        else
            Emit(State(manual ? "latest" : "idle"));
    }

    /// <summary>
    /// Gọi lúc đóng app: có bản đã tải xong thì để Update.exe áp dụng ngay sau khi process thoát (không mở lại app).
    /// Bỏ qua nếu còn cửa sổ GitLab MR khác đang chạy, vì Velopack sẽ đóng cưỡng bức chúng; để lần đóng sau.
    /// </summary>
    public void ApplyOnExit()
    {
        try
        {
            if (_mgr == null || _ready == null || OtherInstancesRunning()) return;
            _mgr.WaitExitThenApplyUpdates(_ready, silent: true, restart: false);
        }
        catch { /* lần đóng sau thử lại */ }
    }

    private static bool OtherInstancesRunning()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(me.ProcessName))
        {
            using (p)
            {
                if (p.Id == me.Id) continue;
                try
                {
                    if (string.Equals(Path.GetDirectoryName(p.MainModule?.FileName), dir, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { return true; } // không đọc được đường dẫn -> coi như đang chạy cho chắc
            }
        }
        return false;
    }

    /// <summary>Thoát và khởi động lại vào bản mới. Trả false nếu chưa có gì để áp dụng.</summary>
    public bool ApplyAndRestart()
    {
        if (_mgr == null)
        {
            if (_macApp == null || _availVer == null || _zipBusy) return false;
            _zipBusy = true;
            _ = Task.Run(MacZipUpdateAsync);
            return true;
        }
        if (_ready == null) return false;
        _mgr.ApplyUpdatesAndRestart(_ready);
        return true;
    }

    /// <summary>macOS (zip): tải zip release mới nhất, giải nén, rồi script nền đợi app thoát -> thay .app -> mở lại.</summary>
    private async Task MacZipUpdateAsync()
    {
        var ver = _availVer ?? "";
        var tmp = Path.Combine(Path.GetTempPath(), "GitLabMR-upd-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tmp);
            Emit(State("downloading", ver));
            var zip = Path.Combine(tmp, "app.zip");
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("GitLabMR-updater");
                using var res = await http.GetAsync(RepoUrl + "/releases/latest/download/GitLabMR-osx-arm64.zip", HttpCompletionOption.ResponseHeadersRead);
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? 0; long got = 0; var lastPct = -1;
                await using var src = await res.Content.ReadAsStreamAsync();
                await using var dst = File.Create(zip);
                var buf = new byte[81920]; int n;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n)); got += n;
                    var pct = total > 0 ? (int)(got * 100 / total) : 0;
                    if (pct - lastPct >= 5) { lastPct = pct; Emit(State("downloading", ver, pct)); }
                }
            }
            var outDir = Path.Combine(tmp, "x");
            var unzip = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/ditto") { ArgumentList = { "-x", "-k", zip, outDir }, UseShellExecute = false })!;
            await unzip.WaitForExitAsync();
            var newApp = Path.Combine(outDir, "GitLabMR.app");
            if (unzip.ExitCode != 0 || !File.Exists(Path.Combine(newApp, "Contents", "MacOS", "GitLabMR"))) throw new InvalidOperationException("Zip không hợp lệ");
            var sh = Path.Combine(tmp, "swap.sh");
            File.WriteAllText(sh, string.Join("\n", new[]
            {
                "#!/bin/sh",
                "PID=\"$1\"; APP=\"$2\"; NEW=\"$3\"",
                "while kill -0 \"$PID\" 2>/dev/null; do sleep 0.3; done",
                "rm -rf \"$APP.old\"",
                "if mv \"$APP\" \"$APP.old\" && mv \"$NEW\" \"$APP\"; then rm -rf \"$APP.old\"; else [ -d \"$APP.old\" ] && [ ! -d \"$APP\" ] && mv \"$APP.old\" \"$APP\"; fi",
                "xattr -dr com.apple.quarantine \"$APP\" 2>/dev/null",
                "open \"$APP\"",
                ""
            }));
            var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            foreach (var a in new[] { "-c", "nohup /bin/sh \"$0\" \"$1\" \"$2\" \"$3\" >/dev/null 2>&1 &", sh, Environment.ProcessId.ToString(), _macApp!, newApp }) psi.ArgumentList.Add(a);
            System.Diagnostics.Process.Start(psi);
            await Task.Delay(500);
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            _zipBusy = false;
            Emit(State("error", error: "Tự cập nhật lỗi (" + ex.Message + ") – tải tay ở trang release"));
            Emit(State("available", ver));
        }
    }
}
