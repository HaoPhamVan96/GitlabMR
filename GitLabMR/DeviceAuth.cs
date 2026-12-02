using System.Runtime.InteropServices;
using System.Text;

namespace GitLabMR;

/// <summary>
/// Xác thực bằng thứ máy đang có (Windows): Windows Hello (khuôn mặt / vân tay / PIN) qua UserConsentVerifier;
/// máy không có Hello thì hỏi mật khẩu Windows (CredUI + LogonUser). App không lưu mật khẩu hay sinh trắc học:
/// Windows xác thực rồi chỉ trả đúng / sai. macOS: hộp xác thực gốc (Touch ID / Apple Watch / mật khẩu máy) qua osascript.
/// </summary>
internal static class DeviceAuth
{
    public static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public sealed record Result(bool Ok, bool Canceled, string Message);

    /// <summary>Nhật ký xác thực (%APPDATA%\GitLabMR\lock.log) để tìm lỗi khi hộp PIN không hiện / không mở được app.</summary>
    public static void Log(string text)
    {
        try
        {
            var path = Path.Combine(Platform.AppData, "GitLabMR", "lock.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > 200_000) File.Delete(path);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}");
        }
        catch { }
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);

    /// <summary>Windows Hello dùng được không (Detail: lý do nếu không).</summary>
    public static async Task<(bool Hello, string Detail)> CheckAsync()
    {
        if (OperatingSystem.IsMacOS()) return (File.Exists("/usr/bin/osascript"), "Touch ID / mật khẩu macOS");
#if WINDOWS
        try
        {
            var a = await Windows.Security.Credentials.UI.UserConsentVerifier.CheckAvailabilityAsync();
            return (a == Windows.Security.Credentials.UI.UserConsentVerifierAvailability.Available, a.ToString());
        }
        catch (Exception ex) { return (false, ex.Message); }
#else
        await Task.CompletedTask;
        return (false, "Chưa hỗ trợ hệ điều hành này");
#endif
    }

    /// <summary>passwordOnly: bỏ qua Hello, hỏi thẳng mật khẩu máy (dự phòng khi Hello hỏng / không nhận diện được).</summary>
    public static async Task<Result> VerifyAsync(string reason, IntPtr owner, bool passwordOnly = false)
    {
        if (OperatingSystem.IsMacOS()) return await Task.Run(() => MacPrompt(reason)); // hộp gốc của macOS luôn có ô mật khẩu
#if WINDOWS
        var (hello, detail) = passwordOnly ? (false, "chọn dùng mật khẩu") : await CheckAsync();
        Log($"Verify: passwordOnly={passwordOnly} hello={hello} ({detail}) owner=0x{owner.ToInt64():X}");
        if (hello)
        {
            try
            {
                // Đưa cửa sổ app lên trước rồi mở hộp PIN gắn vào đúng cửa sổ này (không gắn cửa sổ thì hộp hay nằm phía sau, không thấy)
                if (owner != IntPtr.Zero) { ShowWindow(owner, 5); SetForegroundWindow(owner); }
                var op = owner != IntPtr.Zero
                    ? Windows.Security.Credentials.UI.UserConsentVerifierInterop.RequestVerificationForWindowAsync(owner, reason)
                    : Windows.Security.Credentials.UI.UserConsentVerifier.RequestVerificationAsync(reason);
                var task = op.AsTask();
                if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromMinutes(2))) != task)
                {
                    Log("Verify: hết thời gian chờ hộp PIN");
                    return new Result(false, false, "Hết thời gian chờ – bấm Mở khoá để thử lại");
                }
                var r = await task;
                Log("Verify: kết quả " + r);
                return r switch
                {
                    Windows.Security.Credentials.UI.UserConsentVerificationResult.Verified => new Result(true, false, ""),
                    Windows.Security.Credentials.UI.UserConsentVerificationResult.Canceled => new Result(false, true, "Đã huỷ"),
                    Windows.Security.Credentials.UI.UserConsentVerificationResult.RetriesExhausted => new Result(false, false, "Nhập sai quá nhiều lần – thử lại sau hoặc bấm Dùng mật khẩu máy"),
                    _ => new Result(false, false, "Xác thực không thành công (" + r + ") – thử Dùng mật khẩu máy"),
                };
            }
            catch (Exception ex)
            {
                Log("Verify: lỗi " + ex);
                return new Result(false, false, "Hộp PIN lỗi: " + ex.Message + " – thử Dùng mật khẩu máy");
            }
        }
        // Không dùng được Hello / người dùng chọn mật khẩu: hỏi mật khẩu Windows
        var pr = await Task.Run(() => PasswordPrompt(reason, owner));
        Log($"Password: ok={pr.Ok} canceled={pr.Canceled} {pr.Message}");
        return pr;
#else
        await Task.CompletedTask;
        return new Result(false, false, "Chưa hỗ trợ hệ điều hành này");
#endif
    }

    // ---------------------------------------------------------------- macOS
    /// <summary>
    /// Hộp xác thực gốc của macOS (Touch ID, Apple Watch hoặc mật khẩu): "do shell script ... with administrator privileges".
    /// Chỉ chạy lệnh rỗng (exit 0), không đổi gì trên máy. Cần tài khoản quản trị (admin) – tài khoản thường sẽ báo không xác thực được.
    /// </summary>
    private static Result MacPrompt(string reason)
    {
        try
        {
            var msg = reason.Replace("\\", " ").Replace("\"", "'");
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add($"do shell script \"exit 0\" with prompt \"GitLab MR: {msg}\" with administrator privileges");
            using var p = System.Diagnostics.Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(120_000)) { try { p.Kill(); } catch { } return new Result(false, false, "Hết thời gian chờ xác thực"); }
            if (p.ExitCode == 0) return new Result(true, false, "");
            if (err.Contains("-128") || err.Contains("canceled", StringComparison.OrdinalIgnoreCase)) return new Result(false, true, "Đã huỷ");
            return new Result(false, false, "Xác thực không thành công (cần tài khoản admin): " + err.Trim());
        }
        catch (Exception ex) { return new Result(false, false, "Không mở được hộp xác thực: " + ex.Message); }
    }

    // ---------------------------------------------------------------- mật khẩu Windows (dự phòng khi không có Hello)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize; public IntPtr hwndParent; public string? pszMessageText; public string? pszCaptionText; public IntPtr hbmBanner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern uint CredUIPromptForWindowsCredentialsW(ref CREDUI_INFO ui, uint authError, ref uint authPackage,
        IntPtr inAuthBuffer, uint inSize, out IntPtr outAuthBuffer, out uint outSize, ref bool save, uint flags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern bool CredUnPackAuthenticationBufferW(uint flags, IntPtr authBuffer, uint authSize,
        StringBuilder user, ref int userLen, StringBuilder domain, ref int domainLen, StringBuilder pass, ref int passLen);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string? domain, string pass, int type, int provider, out IntPtr token);

    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr p);

    private static Result PasswordPrompt(string reason, IntPtr owner)
    {
        var info = new CREDUI_INFO { cbSize = Marshal.SizeOf<CREDUI_INFO>(), hwndParent = owner, pszCaptionText = "GitLab MR", pszMessageText = reason };
        uint pkg = 0; var save = false;
        var rc = CredUIPromptForWindowsCredentialsW(ref info, 0, ref pkg, IntPtr.Zero, 0, out var buf, out var size, ref save, 0x200 /*CURRENT_USER*/);
        if (rc == 1223) return new Result(false, true, "Đã huỷ");
        if (rc != 0) return new Result(false, false, $"Không mở được hộp mật khẩu (mã {rc})");
        try
        {
            int ul = 256, dl = 256, pl = 256;
            var u = new StringBuilder(ul); var d = new StringBuilder(dl); var p = new StringBuilder(pl);
            if (!CredUnPackAuthenticationBufferW(0, buf, size, u, ref ul, d, ref dl, p, ref pl))
                return new Result(false, false, "Không đọc được thông tin đăng nhập");
            if (!LogonUserW(u.ToString(), d.Length > 0 ? d.ToString() : null, p.ToString(), 2 /*INTERACTIVE*/, 0, out var token))
                return new Result(false, false, "Sai mật khẩu Windows");
            CloseHandle(token);
            return new Result(true, false, "");
        }
        finally { CoTaskMemFree(buf); }
    }
}
