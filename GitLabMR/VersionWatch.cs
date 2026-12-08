using System.Net;
using System.Text.RegularExpressions;

namespace GitLabMR;

/// <summary>
/// Bản đã lên môi trường chưa – không cần Argo: pipeline của branch trong VersionSites (vd uat) pass thì gọi API version
/// của site (vd https://px-uat.fpt.com/api/pr-version → "0.0.1689+uat.261207"); số giữa = IID pipeline đang chạy trên site.
/// Bằng (hoặc lớn hơn) IID pipeline vừa pass = đã lên. Site cần đăng nhập (Kong OIDC): cookie lấy bằng WebLogin.
/// </summary>
public sealed partial class AppHost
{
    private static readonly TimeSpan VerEvery = TimeSpan.FromSeconds(20), VerLate = TimeSpan.FromMinutes(15), VerMax = TimeSpan.FromMinutes(60);
    private static readonly Regex VerRx = new(@"^\s*""?\d+\.\d+\.(\d+)\+", RegexOptions.Compiled);
    private bool _verLoop;
    private readonly HashSet<string> _verNeedLogin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _verSilentTried = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HttpClient VerHttp = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    private static Dictionary<string, string> ParsePairs(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2 && p[0].Trim().Length > 0 && p[1].Trim().Length > 0)
            .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First()[1].Trim().TrimEnd('/'), StringComparer.OrdinalIgnoreCase);

    private Dictionary<string, string> VerSites() => ParsePairs(_cfg.VersionSites ?? "");
    private Dictionary<string, string> VerMap() => ParsePairs(_cfg.VersionMap ?? "");
    private static string RepoName(string path) => path.Contains('/') ? path[(path.LastIndexOf('/') + 1)..] : path;
    private static string CookieKey(string host) => "web:" + host;

    private string? GetWebCookie(string host) =>
        _cfg.WebCookies.TryGetValue(host, out var s) ? Platform.UnprotectToken(CookieKey(host), s) : null;

    private void SetWebCookie(string host, string? cookie)
    {
        if (cookie == null) _cfg.WebCookies.Remove(host);
        else _cfg.WebCookies[host] = Platform.ProtectToken(CookieKey(host), cookie);
        try { _cfg.Save(); } catch { }
    }

    /// <summary>GET {site}/api/{endpoint} bằng cookie đã lưu. null = cần đăng nhập. Ném lỗi khi mạng / máy chủ lỗi.</summary>
    private async Task<string?> VerGetAsync(string site, string endpoint, string? cookie, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{site}/api/{endpoint}");
        if (cookie != null) req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.TryAddWithoutValidation("Accept", "text/plain, application/json, */*");
        using var res = await VerHttp.SendAsync(req, ct);
        if (WebLogin.IsLoginResponse(res) || (int)res.StatusCode is >= 300 and < 400) return null;
        if (cookie != null)
        {
            var merged = WebLogin.MergeSetCookie(cookie, res);
            if (merged != cookie) SetWebCookie(new Uri(site).Host, merged);
        }
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"{endpoint}: HTTP {(int)res.StatusCode}");
        return body.Trim();
    }

    /// <summary>Lúc pipeline chạy xong (giờ máy); thiếu giờ chạy thì lấy lúc thêm dòng vào panel.</summary>
    private static DateTime PipeFinished(PipeItem i) =>
        i.Started is { } st && i.Duration is { } d ? (st.Kind == DateTimeKind.Utc ? st.ToLocalTime() : st).AddSeconds(d) : i.Since;

    private static long? VerIid(string? body) => body != null && VerRx.Match(body) is { Success: true } m && long.TryParse(m.Groups[1].Value, out var n) ? n : null;

    /// <summary>Đăng nhập (hiện cửa sổ trình duyệt) cho site của branch, bấm từ UI.</summary>
    private async Task WebLoginUiAsync(string branch)
    {
        var sites = VerSites();
        var site = sites.TryGetValue(branch, out var s0) ? s0 : sites.Values.FirstOrDefault();
        if (site == null) { Send(new { type = "toast", text = "Chưa cấu hình site kiểm tra version (VersionSites)", err = true }); return; }
        Send(new { type = "toast", text = $"Đăng nhập {new Uri(site).Host} trong cửa sổ trình duyệt vừa mở…" });
        try
        {
            var ok = await LoginSiteAsync(site, headless: false);
            Send(new { type = "toast", text = ok ? $"Đã đăng nhập {new Uri(site).Host}" : "Chưa đăng nhập được (hết 5 phút hoặc đã đóng cửa sổ)", err = !ok });
            if (ok) WakeVersion();
        }
        catch (Exception ex) { Send(new { type = "toast", text = Describe(ex), err = true }); }
    }

    private async Task<bool> LoginSiteAsync(string site, bool headless)
    {
        var host = new Uri(site).Host;
        var probe = VerMap().Values.FirstOrDefault() ?? "_version";
        WebLogin.Prefer = _cfg.WebBrowser ?? "";
        var cookie = await WebLogin.LoginAsync(site + "/", headless,
            async c => { try { return await VerGetAsync(site, probe, c, _life.Token) != null; } catch { return false; } },
            t => Log("[Version] " + t, LogKind.Warn), _life.Token);
        if (cookie == null) return false;
        SetWebCookie(host, cookie);
        lock (_verNeedLogin) _verNeedLogin.Remove(host);
        Log($"[Version] Đã đăng nhập {host}" + (headless ? " (tự làm mới phiên)" : ""), LogKind.Success);
        return true;
    }

    private readonly SemaphoreSlim _verWake = new(0, 1);
    private void WakeVersion() { try { if (_verWake.CurrentCount == 0) _verWake.Release(); } catch (SemaphoreFullException) { } }

    private void StartVersionWatch()
    {
        if (_verLoop) return;
        _verLoop = true;
        _ = Task.Run(async () =>
        {
            while (!_life.IsCancellationRequested)
            {
                try { await VersionTickAsync(); }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Log($"[Version] Lỗi: {Describe(ex)}", LogKind.Warn); }
                try { await _verWake.WaitAsync(VerEvery, _life.Token); } catch (OperationCanceledException) { return; }
            }
        });
    }

    private async Task VersionTickAsync()
    {
        var sites = VerSites();
        var map = VerMap();
        if (sites.Count == 0 || map.Count == 0) return;
        var now = DateTime.Now;
        foreach (var ws in _cfg.Workspaces.Where(w => w.Kind == "gitlab").ToList())
        {
            // Dòng cần kiểm tra: pipeline pass ở branch có site, repo có endpoint. Đã lên (ok / newer) hoặc quá 60 phút (gone) thì thôi.
            List<(PipeItem It, string Site, string Ep)> todo;
            lock (_rounds)
            {
                // Dòng lưu từ bản cũ chưa có Num: lấy số trong chữ "#1689 · uat"
                foreach (var i in RoundsOf(ws.Id).SelectMany(r => r.Items))
                    if (i.Num == null && i.Pid != null && Regex.Match(i.Text, @"^#(\d+)") is { Success: true } mm) i.Num = long.Parse(mm.Groups[1].Value);
                todo = RoundsOf(ws.Id).SelectMany(r => r.Items)
                    .Where(i => i.Status == "success" && i.Final && i.Num != null && i.Ref != null && sites.ContainsKey(i.Ref) && map.ContainsKey(RepoName(i.Path))
                                && i.VerState is null or "wait" or "late" or "login")
                    .Select(i => (i, sites[i.Ref!], map[RepoName(i.Path)])).ToList();
                foreach (var t in todo) if (t.It.VerState == null) { t.It.VerState = "wait"; t.It.VerSince = PipeFinished(t.It); }
            }
            if (todo.Count == 0) continue;

            var changed = false;
            var msgs = new List<(string Title, string Text, string? Url, bool Bad)>();
            foreach (var g in todo.GroupBy(t => t.Site))
            {
                var site = g.Key; var host = new Uri(site).Host;
                var cookie = GetWebCookie(host);
                // Gọi mỗi endpoint 1 lần cho cả lượt (nhiều repo trùng endpoint)
                var got = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                var needLogin = false;
                foreach (var ep in g.Select(t => t.Ep).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try { got[ep] = await VerGetAsync(site, ep, cookie, _life.Token); if (got[ep] == null) { needLogin = true; break; } }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { Log($"[Version] {host}/{ep}: {Describe(ex)}", LogKind.Warn); }
                }
                if (needLogin)
                {
                    // Phiên hết hạn: thử chạy ẩn (Microsoft còn nhớ đăng nhập) tối đa 10 phút / lần; không được thì nhờ bấm Đăng nhập
                    bool tried;
                    lock (_verNeedLogin) tried = _verSilentTried.TryGetValue(host, out var at) && now - at < TimeSpan.FromMinutes(10);
                    if (!tried)
                    {
                        lock (_verNeedLogin) _verSilentTried[host] = now;
                        var ok = false;
                        try { ok = await LoginSiteAsync(site, headless: true); } catch (Exception ex) { Log($"[Version] Tự đăng nhập {host} không được: {Describe(ex)}", LogKind.Warn); }
                        if (ok) { WakeVersion(); continue; }
                    }
                    bool first;
                    lock (_verNeedLogin) first = _verNeedLogin.Add(host);
                    lock (_rounds) foreach (var t in g) if (t.It.VerState != "login") { t.It.VerState = "login"; changed = true; }
                    if (first)
                    {
                        Log($"[Version] {host} cần đăng nhập để kiểm tra bản đã lên chưa – bấm \"Đăng nhập\" ở dòng pipeline.", LogKind.Warn);
                        Send(new { type = "toast", text = $"Đăng nhập {host} để kiểm tra bản đã lên chưa", err = true });
                    }
                    continue;
                }
                foreach (var t in g)
                {
                    if (!got.TryGetValue(t.Ep, out var body)) continue;
                    var live = VerIid(body);
                    string? next;
                    lock (_rounds)
                    {
                        var it = t.It;
                        if (live != null && it.VerNow != live) { it.VerNow = live; changed = true; }
                        // Mốc 15 / 60 phút tính từ lúc pipeline xong (pipeline cũ nạp lại thì ra kết quả ngay)
                        var age = now - (it.VerSince ?? now);
                        next = live == null ? it.VerState
                             : live == it.Num ? "ok"
                             : live > it.Num ? "newer"
                             : age > VerMax ? "gone"
                             : age > VerLate ? "late" : "wait";
                        if (next == "login") next = "wait";
                        if (next == it.VerState) continue;
                        it.VerState = next; changed = true;
                        // Chỉ báo khi đang theo dõi trực tiếp (pipeline vừa xong); pipeline cũ nạp lại chỉ hiện nhãn
                        if (age > VerMax + TimeSpan.FromMinutes(5)) continue;
                        var name = RepoName(it.Path);
                        if (next is "ok" or "newer")
                            msgs.Add(($"{name} #{it.Num} đã lên {it.Ref}", $"{name}: {host} đang chạy #{live}" + (next == "newer" ? $" (mới hơn #{it.Num})" : ""), it.Url, false));
                        else if (next == "late")
                            msgs.Add(($"{name} #{it.Num} chưa lên {it.Ref} sau {VerLate.TotalMinutes:0} phút", $"{name}: {host} vẫn chạy #{live} – xem Argo / pod", it.Url, true));
                        else if (next == "gone")
                            msgs.Add(($"{name} #{it.Num} không lên {it.Ref}", $"{name}: sau {VerMax.TotalMinutes:0} phút {host} vẫn chạy #{live} – thôi theo dõi", it.Url, true));
                    }
                }
            }
            if (changed) { SavePipes(ws.Id); SendPipes(ws.Id); }
            foreach (var m in msgs)
            {
                Log($"[Version] {m.Title} – {m.Text}", m.Bad ? LogKind.Warn : LogKind.Success);
                Send(new { type = "toast", text = m.Title, err = m.Bad });
                if (!AutoOwner()) continue;
                // Zalo của tab Gerrit có Auto nối với workspace này; không có thì Zalo chung (tab Gerrit đầu tiên có Zalo)
                var gw = ZaloWsFor(ws) ?? _cfg.Workspaces.FirstOrDefault(w => w.Kind == "gerrit" && w.Auto?.ZaloToken != null);
                if (gw != null) await ChannelsAsync(gw, m.Title, m.Text, m.Url, m.Bad, m.Bad ? "⚠️" : "🚀");
            }
        }
    }
}
