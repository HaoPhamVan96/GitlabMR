using System.IO.Compression;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace GitLabMR;

/// <summary>
/// Mã QR chuyển cấu hình 1 workspace GitLab (link group / repo, token, ★, branch) sang bản điện thoại (PWA),
/// khỏi nhập lại từ đầu. Nội dung "GLMR1:" + base64url(deflate-raw JSON) – cố ý KHÔNG phải link: chỉ quét được trong app
/// (⚙ → Quét QR), token không bao giờ vào lịch sử trình duyệt. Có token nên phải qua khoá app (mức 1, "secrets") mới hiện.
/// </summary>
public sealed partial class AppHost
{
    public const string QrPrefix = "GLMR1:";

    private void SendWsQr(string id)
    {
        var w = _cfg.Workspaces.FirstOrDefault(x => x.Id == id) ?? _ws;
        if (w.Kind != "gitlab") throw new GitLabException("Bản điện thoại chỉ dùng được workspace GitLab.");
        var token = AppConfig.GetToken(w);
        if (string.IsNullOrEmpty(token) || w.Sources.Count == 0) throw new GitLabException("Workspace này chưa kết nối (thiếu link hoặc token).");
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1, n = w.Name, s = w.Sources, t = token, i = w.IgnoreSsl, f = w.Favorites, sel = w.Selected,
            a = w.SourceBranch, b = w.TargetBranch, m = w.Mode, bb = w.BranchBase, bn = w.BranchName,
        });
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(json);
        var data = Convert.ToBase64String(ms.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var code = QrPrefix + data;
        if (code.Length > 2300) throw new GitLabException($"Workspace quá lớn để vừa 1 mã QR ({code.Length} ký tự) – bớt ★ / repo đã tick rồi thử lại.");
        using var gen = new QRCodeGenerator();
        using var qr = gen.CreateQrCode(code, QRCodeGenerator.ECCLevel.L);
        var png = new PngByteQRCode(qr).GetGraphic(6);
        Send(new { type = "wsQr", name = w.Name, img = "data:image/png;base64," + Convert.ToBase64String(png), size = code.Length });
        Log($"[{w.Name}] Hiện mã QR chuyển workspace sang điện thoại (có token – đừng để người khác chụp).", LogKind.Warn);
    }
}
