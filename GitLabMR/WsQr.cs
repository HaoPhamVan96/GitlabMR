using System.IO.Compression;
using System.Text;
using System.Text.Json;
using QRCoder;

namespace GitLabMR;

/// <summary>
/// Mã QR chuyển cấu hình mọi workspace GitLab (link group / repo, token, ★, branch) sang bản điện thoại (PWA),
/// khỏi nhập lại từ đầu. Nội dung "GLMR1:" + base64url(deflate-raw JSON) – cố ý KHÔNG phải link: chỉ quét được trong app
/// (⚙ → Quét QR), token không bao giờ vào lịch sử trình duyệt. Có token nên phải qua khoá app (mức 1, "secrets") mới hiện.
/// </summary>
public sealed partial class AppHost
{
    public const string QrPrefix = "GLMR1:";

    private void SendWsQr(string id)
    {
        // Gói MỌI workspace GitLab đã kết nối vào 1 mã (workspace đang mở đứng đầu -> điện thoại mở nó sau khi quét)
        var list = _cfg.Workspaces.Where(x => x.Kind == "gitlab" && x.Sources.Count > 0)
            .OrderBy(x => x.Id == id ? 0 : 1)
            .Select(x => (w: x, token: AppConfig.GetToken(x)))
            .Where(x => !string.IsNullOrEmpty(x.token)).ToList();
        if (list.Count == 0) throw new GitLabException("Chưa có workspace GitLab nào kết nối (thiếu link hoặc token).");
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 2,
            w = list.Select(x => new
            {
                n = x.w.Name, s = x.w.Sources, t = x.token, i = x.w.IgnoreSsl, f = x.w.Favorites, sel = x.w.Selected,
                a = x.w.SourceBranch, b = x.w.TargetBranch, m = x.w.Mode, bb = x.w.BranchBase, bn = x.w.BranchName,
            }),
        });
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(json);
        var data = Convert.ToBase64String(ms.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var code = QrPrefix + data;
        if (code.Length > 2300) throw new GitLabException($"{list.Count} workspace quá lớn để vừa 1 mã QR ({code.Length} ký tự) – bớt ★ / repo đã tick rồi thử lại.");
        using var gen = new QRCodeGenerator();
        using var qr = gen.CreateQrCode(code, QRCodeGenerator.ECCLevel.L);
        var png = new PngByteQRCode(qr).GetGraphic(6);
        var names = list.Select(x => x.w.Name).ToList();
        Send(new { type = "wsQr", names, img = "data:image/png;base64," + Convert.ToBase64String(png), size = code.Length });
        Log($"Hiện mã QR chuyển {names.Count} workspace sang điện thoại ({string.Join(", ", names)}) – có token, đừng để người khác chụp.", LogKind.Warn);
    }
}
