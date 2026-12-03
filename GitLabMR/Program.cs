using System.Reflection;
using Photino.NET;
using Velopack;

namespace GitLabMR;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Phải chạy đầu tiên: xử lý hook cài / gỡ / cập nhật của Velopack.
        // Tắt tự áp dụng lúc mở app: Velopack sẽ đóng cưỡng bức các cửa sổ khác của app (có thể đang chạy batch).
        // Bản mới được áp dụng khi đóng app (Updater.ApplyOnExit) hoặc khi bấm nút Cập nhật.
        // App không cài qua Velopack (macOS, chạy exe trực tiếp) thì không làm gì.
        try { VelopackApp.Build().SetAutoApplyOnStartup(false).Run(); } catch { }

        // 1 máy chỉ chạy 1 app: mở lần nữa thì đưa cửa sổ đang chạy lên trước rồi thoát
        // (2 app cùng chạy Auto sẽ submit / merge / báo Zalo trùng và giành tin nhắn của bot).
        // Chờ ngắn để bản cũ kịp thoát khi tự cập nhật khởi động lại.
        using var single = new Mutex(false, @"Local\GitLabMR.SingleInstance" + InstanceSuffix);
        bool owned;
        try { owned = single.WaitOne(TimeSpan.FromSeconds(3)); }
        catch (AbandonedMutexException) { owned = true; } // bản trước bị tắt ngang: vẫn nhận được
        if (!owned)
        {
            // App đang chạy (có thể đang ẩn ở khay): báo nó hiện cửa sổ lên
            try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); }
            catch { ActivateRunning(); }
            return;
        }

        string html;
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ui.html")!)
        using (var reader = new StreamReader(stream))
            html = reader.ReadToEnd();

        // Mở lại đúng kích thước lần trước; mặc định đủ rộng cho tên branch dài
        var saved = AppConfig.Load();
        var width = saved.WindowWidth >= 600 ? Math.Min(saved.WindowWidth, 4000) : 900;
        var height = saved.WindowHeight >= 460 ? Math.Min(saved.WindowHeight, 3000) : 640;
        // Kích thước đã lưu có thể lớn hơn màn hình hiện tại (kéo giữa 2 màn hình khác độ phân giải, đổi màn hình): thanh tab và nút
        // phía dưới trôi ra ngoài. Giới hạn trong vùng làm việc của màn hình chính.
        if (WorkArea() is { } wa) { width = Math.Min(width, Math.Max(600, wa.W - 40)); height = Math.Min(height, Math.Max(460, wa.H - 40)); }

        var window = new PhotinoWindow()
            .SetTitle("GitLab MR")
            .SetUseOsDefaultSize(false)
            .SetSize(width, height)
            .SetMinSize(600, 460)
            .SetResizable(true)
            .SetContextMenuEnabled(true)
#if !DEBUG
            .SetDevToolsEnabled(false)
#endif
            .Center();

        // Icon cửa sổ / taskbar (Windows cần file .ico trên đĩa; macOS lấy icon từ .app bundle)
        var iconPath = OperatingSystem.IsWindows() ? ExtractIcon() : null;
        if (iconPath != null) window.SetIconFile(iconPath);

        if (saved.WindowMaximized) window.SetMaximized(true);

        var host = new AppHost(window);
        window.RegisterSizeChangedHandler((_, size) => host.RememberWindow(size.Width, size.Height, SafeMaximized(window)));
        window.RegisterWebMessageReceivedHandler((_, message) => host.OnMessage(message));

        // Windows: bấm ✕ thì ẩn xuống khay hệ thống, app vẫn chạy nền (Auto, Zalo, pipeline…). Thoát hẳn từ menu khay.
        TrayIcon? tray = null;
        System.Threading.Timer? refresh = null;
        var quitting = false;
        var told = false;
        void ShowRaw() => window.Invoke(() =>
        {
            var h = window.WindowHandle;
            ShowWindow(h, 5 /*SW_SHOW*/);
            if (IsIconic(h)) ShowWindow(h, 9 /*SW_RESTORE*/);
            SetForegroundWindow(h);
        });
        void ShowWin() { host.LockOnTrayRestore(); /* mở lại từ khay / mở app lần nữa: khoá lại (nếu bật) trước khi hiện */ ShowRaw(); }
        host.ShowMainWindow = ShowRaw; // thao tác từ khay cần hộp mật khẩu app: hiện cửa sổ nhưng không khoá lại
        void Quit() { quitting = true; window.Invoke(() => window.Close()); }
        if (OperatingSystem.IsWindows())
        {
            tray = new TrayIcon(iconPath, host.TrayTooltip, () => host.TrayMenu(ShowWin, Quit), ShowWin);
            tray.Start();
            window.RegisterWindowClosingHandler((_, _) =>
            {
                if (quitting) return false;
                ShowWindow(window.WindowHandle, 0 /*SW_HIDE*/);
                if (!told) { told = true; tray.Balloon("GitLab MR vẫn chạy nền", "Auto vẫn quét Gerrit, merge GitLab, báo Zalo. Bấm icon ở khay để xem, chọn \"Thoát hẳn\" để tắt."); }
                return true; // không đóng
            });
            // Mở app lần nữa (shortcut / Start) khi đang ẩn: hiện lại cửa sổ
            var showEv = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            new Thread(() => { while (showEv.WaitOne()) ShowWin(); }) { IsBackground = true, Name = "ShowSignal" }.Start();
            // Icon cửa sổ/taskbar: đặt thẳng từ icon nhúng trong exe (không phụ thuộc file trong %TEMP% bị dọn), đặt lại định kỳ
            void ApplyIcon() { try { window.Invoke(() => SetWindowIcon(window.WindowHandle)); } catch { } }
            refresh = new System.Threading.Timer(_ => { tray.Refresh(); ApplyIcon(); }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15));
        }

        window.LoadRawString(html);
        window.WaitForClose();
        refresh?.Dispose();
        tray?.Dispose();
        host.Shutdown();
        single.ReleaseMutex();
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint n);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")] private static extern IntPtr SetClassLongPtr(IntPtr h, int idx, IntPtr v);
    private static IntPtr _bigIcon, _smallIcon;

    /// <summary>Gắn icon của exe vào cửa sổ (WM_SETICON) để taskbar không bị trắng khi file icon tạm mất.</summary>
    private static void SetWindowIcon(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || Environment.ProcessPath is not { } exe) return;
        if (_bigIcon == IntPtr.Zero)
        {
            var l = new IntPtr[1]; var sm = new IntPtr[1];
            if (ExtractIconEx(exe, 0, l, sm, 1) == 0) return;
            _bigIcon = l[0]; _smallIcon = sm[0];
        }
        SendMessage(hwnd, 0x0080 /*WM_SETICON*/, (IntPtr)1, _bigIcon);
        SendMessage(hwnd, 0x0080, IntPtr.Zero, _smallIcon != IntPtr.Zero ? _smallIcon : _bigIcon);
        // taskbar có lúc lấy icon của window class (mặc định = icon "cửa sổ xanh" của Windows): đặt luôn cả class
        SetClassLongPtr(hwnd, -14 /*GCLP_HICON*/, _bigIcon);
        SetClassLongPtr(hwnd, -34 /*GCLP_HICONSM*/, _smallIcon != IntPtr.Zero ? _smallIcon : _bigIcon);
    }

    private static string ShowEventName => @"Local\GitLabMR.Show" + InstanceSuffix;
    /// <summary>Chỉ để test: GITLABMR_INSTANCE=x chạy 1 bản riêng song song với bản đang dùng.</summary>
    private static string InstanceSuffix => Environment.GetEnvironmentVariable("GITLABMR_INSTANCE") is { Length: > 0 } x ? "." + x : "";

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int L, T, R, B; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint param, ref RECT rect, uint winIni);

    /// <summary>Vùng làm việc (không tính thanh taskbar) của màn hình chính, Windows. null = không biết.</summary>
    private static (int W, int H)? WorkArea()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var r = new RECT();
            return SystemParametersInfo(0x0030 /*SPI_GETWORKAREA*/, 0, ref r, 0) && r.R > r.L && r.B > r.T ? (r.R - r.L, r.B - r.T) : null;
        }
        catch { return null; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);

    /// <summary>Đưa cửa sổ GitLab MR đang chạy lên trước (Windows). macOS tự lo việc chỉ mở 1 app.</summary>
    private static void ActivateRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(me.ProcessName))
            {
                using (p)
                {
                    if (p.Id == me.Id || p.MainWindowHandle == IntPtr.Zero) continue;
                    if (IsIconic(p.MainWindowHandle)) ShowWindow(p.MainWindowHandle, 9); // SW_RESTORE
                    SetForegroundWindow(p.MainWindowHandle);
                    return;
                }
            }
        }
        catch { /* không đưa lên được thì thôi */ }
    }

    private static bool SafeMaximized(PhotinoWindow w)
    {
        try { return w.Maximized; } catch { return false; }
    }

    private static string? ExtractIcon()
    {
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "GitLabMR");
            Directory.CreateDirectory(dir);
            using var src = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico");
            if (src == null) return null;
            // Cửa sổ khác đang chạy (hoặc bản thử) có thể đang giữ icon.ico: file đúng kích thước thì dùng luôn,
            // không ghi đè được thì ghi sang tên riêng theo process, để không bao giờ mất icon.
            var path = Path.Combine(dir, "icon.ico");
            if (File.Exists(path) && new FileInfo(path).Length == src.Length) return path;
            foreach (var name in new[] { "icon.ico", $"icon-{Environment.ProcessId}.ico" })
            {
                try
                {
                    path = Path.Combine(dir, name);
                    src.Position = 0;
                    using (var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) src.CopyTo(dst);
                    return path;
                }
                catch { /* thử tên kế tiếp */ }
            }
            return null;
        }
        catch
        {
            return null; // thiếu icon thì dùng icon mặc định, không sao
        }
    }
}
