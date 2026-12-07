using System.Text;
using System.Text.Json.Nodes;

namespace GitLabMR;

/// <summary>
/// Cập nhật file proxy bằng 1 thao tác: thả file mới vào app → so với file trên branch proxy (Gerrit) →
/// tạo change sửa file qua REST, +2 &amp; Submit → chờ code sync sang GitLab → tạo / merge MR branch proxy → branch đích
/// (vd testing2) → pipeline hiện trong panel Pipeline. Không cần git ở máy.
/// Cấu hình nằm trong Auto của tab Gerrit (tab Proxy); repo GitLab lấy theo workspace GitLab của Auto.
/// </summary>
public sealed partial class AppHost
{
    private static readonly string[] ProxySteps =
    {
        "Tạo change trên Gerrit", "+2 và Submit", "Chờ code sync sang GitLab", "Merge sang branch đích", "Pipeline",
    };

    private int _proxyRun;

    private IEnumerable<(Workspace Ws, int Idx, ProxyProfile P)> AllProxies() =>
        _cfg.Workspaces.Where(w => w.Kind == "gerrit" && w.Auto?.Proxies.Count > 0)
            .SelectMany(w => w.Auto!.Proxies.Select((p, i) => (w, i, p)));

    private void SendProxyProfiles() => Send(new
    {
        type = "proxyProfiles",
        items = AllProxies().Select(x => new
        {
            key = $"{x.Ws.Id}|{x.Idx}", ws = x.Ws.Name, project = x.P.Project, branch = x.P.Branch, path = x.P.Path,
            target = x.P.Target, gitlab = _cfg.Workspaces.FirstOrDefault(w => w.Id == x.Ws.Auto!.GitLabWs)?.Name,
        }).ToList(),
    });

    private (Workspace Ws, ProxyProfile P) ProxyOf(string key)
    {
        var parts = key.Split('|');
        var ws = _cfg.Workspaces.FirstOrDefault(w => w.Id == parts[0] && w.Kind == "gerrit");
        if (ws?.Auto == null || parts.Length < 2 || !int.TryParse(parts[1], out var i) || i < 0 || i >= ws.Auto.Proxies.Count)
            throw new GitLabException("Không còn cấu hình proxy này – mở ⚡ Auto → Proxy để xem lại.");
        return (ws, ws.Auto.Proxies[i]);
    }

    private GerritClient ProxyGerrit(Workspace ws) => AutoGerrit(ws, AutoOf(ws.Id));

    /// <summary>
    /// Workspace GitLab cho Proxy: đã chọn ở ⚡ Auto → GitLab thì dùng (không cần branch đích của Auto – mỗi proxy có branch đích riêng);
    /// chưa chọn thì tự tìm workspace GitLab (đã mở tab 1 lần) có đúng 1 repo ứng với repo Gerrit. 0 hoặc nhiều workspace khớp thì báo, không đoán.
    /// </summary>
    private (Workspace Ws, GitLabClient Gl, List<CachedProject> Projects, CachedProject Project) ProxyGitLab(Workspace ws, string project)
    {
        var a = AutoOf(ws.Id);
        if (ws.Auto?.GitLabWs is { Length: > 0 } id)
        {
            var gws = _cfg.Workspaces.FirstOrDefault(w => w.Id == id && w.Kind == "gitlab")
                      ?? throw new GitLabException("Workspace GitLab đã chọn ở ⚡ Auto → GitLab không còn – chọn lại.");
            var g = GitLabOf(gws, a);
            var cp = MapProject(g.Projects, project) ?? throw new GitLabException($"Không thấy repo GitLab ứng với {project} trong '{gws.Name}'.");
            return (g.Ws, g.Gl, g.Projects, cp);
        }
        var gitlabs = _cfg.Workspaces.Where(w => w.Kind == "gitlab").ToList();
        if (gitlabs.Count == 0) throw new GitLabException("Chưa có workspace GitLab – thêm tab GitLab trước.");
        var hits = gitlabs.Select(w => (W: w, P: WsCache.Load(w.Id)?.Projects)).Where(x => x.P != null)
                          .Select(x => (x.W, x.P, Cp: MapProject(x.P!, project))).Where(x => x.Cp != null).ToList();
        if (hits.Count == 1) { var g = GitLabOf(hits[0].W, a); return (g.Ws, g.Gl, g.Projects, hits[0].Cp!); }
        if (hits.Count > 1)
            throw new GitLabException($"Repo {project} có ở nhiều workspace GitLab ({string.Join(", ", hits.Select(x => x.W.Name))}) – chọn 1 ở ⚡ Auto → GitLab.");
        throw new GitLabException($"Không thấy repo GitLab ứng với {project} – mở tab GitLab chứa repo này 1 lần để app tải danh sách repo.");
    }

    private readonly Dictionary<string, (DateTime At, List<string> Files, string Ref)> _repoFiles = new();

    /// <summary>Mọi file của repo (bên GitLab, bản sync của Gerrit) ở branch proxy, không có thì branch đích. Nhớ 5 phút.</summary>
    private async Task<(List<string> Files, string Ref)> RepoFilesAsync(Workspace ws, ProxyProfile p, CancellationToken ct)
    {
        var g = ProxyGitLab(ws, p.Project);
        var cp = g.Project;
        foreach (var r in new[] { p.Branch, p.Target }.Where(x => x.Length > 0).Distinct())
        {
            var k = $"{cp.Id}|{r}";
            lock (_repoFiles) if (_repoFiles.TryGetValue(k, out var c) && DateTime.Now - c.At < TimeSpan.FromMinutes(5)) return (c.Files, c.Ref);
            try
            {
                var files = await g.Gl.GetFilesAsync(cp.Id, r, ct);
                lock (_repoFiles) _repoFiles[k] = (DateTime.Now, files, r);
                return (files, r);
            }
            catch (GitLabException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound) { }
        }
        throw new GitLabException($"Repo {cp.Path} trên GitLab chưa có branch {p.Branch} / {p.Target}.");
    }

    /// <summary>
    /// File thả vào → tìm file cùng tên trong repo (lần trước đã chọn thì dùng lại), đọc bản đang có trên branch proxy để UI so diff.
    /// Nhiều file cùng tên: gửi danh sách để chọn.
    /// </summary>
    private async Task ProxyLoadAsync(JsonNode m)
    {
        var key = Str(m, "key");
        var name = Str(m, "name");
        try
        {
            var (ws, p) = ProxyOf(key);
            var path = Str(m, "path") is { Length: > 0 } chosen ? chosen.TrimStart('/') : null;
            var gc = ProxyGerrit(ws);
            byte[]? known = null;
            // Nhanh: file proxy đã ghi đè lần trước còn trên branch thì dùng luôn, không tải danh sách file của repo
            if (path == null && p.Path.Length > 0 && (known = await gc.GetBranchFileAsync(p.Project, p.Branch, p.Path, _life.Token)) != null) path = p.Path;
            if (path == null)
            {
                var (files, r) = await RepoFilesAsync(ws, p, _life.Token);
                var has = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
                var hits = files.Where(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                // File proxy đang có: tên có chữ "proxy", cùng đuôi với file thả vào
                var ext = Path.GetExtension(name);
                var proxies = files.Where(f => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                                               && Path.GetFileName(f).Contains("proxy", StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count == 1) path = hits[0];                                   // 1. trùng tên
                else if (p.Path.Length > 0 && has.Contains(p.Path)) path = p.Path;      // 2. file đã ghi đè lần trước
                else if (hits.Count == 0 && proxies.Count == 1) path = proxies[0];      // 3. file proxy duy nhất của repo
                else
                {
                    // 4. Hỏi 1 lần: file trùng tên + file proxy lên đầu, rồi mọi file cùng đuôi
                    var order = hits.Concat(proxies).Concat(files.Where(f => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
                    Send(new { type = "proxyCurrent", key, name, choices = order, guessed = hits.Concat(proxies).Distinct().Count() });
                    return;
                }
            }
            var bytes = known ?? await gc.GetBranchFileAsync(p.Project, p.Branch, path, _life.Token);
            if (bytes == null && await gc.GetBranchRevisionAsync(p.Project, p.Branch, _life.Token) == null)
                throw new GitLabException($"Gerrit không có branch {p.Branch} trong {p.Project}.");
            Send(new { type = "proxyCurrent", key, name, path, exists = bytes != null, content = bytes == null ? "" : Encoding.UTF8.GetString(bytes) });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Send(new { type = "proxyCurrent", key, name, error = Describe(ex) });
        }
    }

    private static string? DirOf(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var i = path.LastIndexOf('/');
        return i < 0 ? "" : path[..i];
    }

    private static string Join(string dir, string name) => dir.Length == 0 ? name : dir.TrimEnd('/') + "/" + name;

    /// <summary>Đẩy file mới: chạy các bước ở nền, gửi trạng thái từng bước lên UI. from: chạy lại từ bước này (bước trước đã xong).</summary>
    private void ProxyPush(JsonNode m)
    {
        var key = Str(m, "key");
        var (ws, p) = ProxyOf(key);
        var content = (string?)m["content"] ?? "";
        if (content.Trim().Length == 0) throw new GitLabException("File rỗng.");
        var path = Str(m, "path").TrimStart('/');
        if (path.Length == 0) throw new GitLabException("Chưa biết file cần ghi đè trong repo.");
        if (p.Path != path) { p.Path = path; TrySave(); } // nhớ cho lần sau
        var from = Math.Clamp((int?)m["from"] ?? 0, 0, ProxySteps.Length - 1);
        var run = Interlocked.Increment(ref _proxyRun);
        var change = (long?)m["change"];
        _ = Task.Run(() => ProxyRunAsync(key, run, ws, p, Encoding.UTF8.GetBytes(content), from, change));
    }

    private async Task ProxyRunAsync(string key, int run, Workspace ws, ProxyProfile p, byte[] content, int from, long? change)
    {
        void ProxyStep(int run, int step, string state, string text, string? url = null, long? change = null) =>
            Send(new { type = "proxyStep", key, run, step, state, text, url, change });
        string? mrUrl = null;
        var ct = _life.Token;
        var tag = $"[Proxy {ws.Name}]";
        var step = from;
        try
        {
            var gc = ProxyGerrit(ws);
            var f = ws.Auto!;
            var fileName = Path.GetFileName(p.Path);

            // 1. Tạo change sửa file
            if (step == 0)
            {
                ProxyStep(run, 0, "run", $"Đang tạo change trên {p.Branch}…");
                var cur = await gc.GetBranchFileAsync(p.Project, p.Branch, p.Path, ct);
                if (cur != null && cur.AsSpan().SequenceEqual(content))
                    throw new GitLabException($"File giống hệt bản đang có trên {p.Branch} – không có gì để đẩy.");
                var c = await gc.CreateChangeAsync(p.Project, p.Branch, cur == null ? $"Thêm proxy {fileName}" : $"Cập nhật proxy {fileName}", ct);
                change = c.Number;
                ProxyStep(run, 0, "run", $"Change #{c.Number}: đang ghi file…", gc.ChangeUrl(p.Project, c.Number), change);
                await gc.EditAndPublishAsync(p.Project, c.Number, p.Path, content, ct);
                Log($"{tag} Change #{c.Number} sửa {p.Path} trên {p.Branch}", LogKind.Info);
                ProxyStep(run, 0, "done", $"Change #{c.Number} · sửa {fileName}", gc.ChangeUrl(p.Project, c.Number), change);
                step = 1;
            }
            if (change == null) throw new GitLabException("Không rõ change – chạy lại từ đầu.");
            var url = gc.ChangeUrl(p.Project, change.Value);

            // 2. +2 & Submit
            if (step == 1)
            {
                ProxyStep(run, 1, "run", "Đang +2 và Submit…", url, change);
                await gc.ApproveAsync(p.Project, change.Value, ct);
                try { await gc.SubmitAsync(p.Project, change.Value, ct); }
                catch (GitLabException ex)
                {
                    var info = await gc.GetChangeAsync(p.Project, change.Value, ct);
                    if (info.Status != "MERGED")
                        throw new GitLabException($"Đã +2 nhưng chưa Submit được: {ex.Message} (cần Verified / CI? bấm Thử lại khi change đủ điều kiện)");
                }
                Log($"{tag} Change #{change} đã submit vào {p.Branch}", LogKind.Success);
                ProxyStep(run, 1, "done", $"Đã submit vào {p.Branch}", url, change);
                step = 2;
            }

            // 3. Chờ sync sang GitLab
            var g = ProxyGitLab(ws, p.Project);
            var cp = g.Project;
            var gp = ToGl(cp);
            if (step == 2)
            {
                var sha = await gc.GetBranchRevisionAsync(p.Project, p.Branch, ct) ?? throw new GitLabException($"Không thấy branch {p.Branch} trên Gerrit.");
                ProxyStep(run, 2, "run", $"Chờ commit {sha[..8]} sang GitLab…", url, change);
                var until = DateTime.Now + SyncWait;
                while (!await g.Gl.CommitExistsAsync(gp.Id, sha, ct))
                {
                    if (DateTime.Now > until) throw new GitLabException($"Sau {SyncWait.TotalMinutes:0} phút chưa thấy commit {sha[..8]} trên GitLab – bấm Thử lại sau.");
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                ProxyStep(run, 2, "done", $"Commit {sha[..8]} đã có trên GitLab", url, change);
                step = 3;
            }

            // 4. MR branch proxy → branch đích
            ProxyStep(run, 3, "run", $"Tạo MR {p.Branch} → {p.Target}…", null, change);
            var opts = new MrOptions(p.Branch, p.Target, _cfg.TitleTemplate, $"Cập nhật proxy {p.Path} (Gerrit change {change})", true, _cfg.AutoMerge, false, _cfg.Squash);
            var res = await MrWorkflow.RunAsync(g.Gl, gp, opts, (msg, k) => Log($"{tag} [{gp.PathWithNamespace}] {msg}", k), ct);
            mrUrl = res.Url;
            if (res.Outcome is not (MrOutcome.Merged or MrOutcome.AutoMerge)) throw new GitLabException(res.Message);
            ProxyStep(run, 3, "done", res.Message, res.Url, change);

            // 5. Pipeline: theo dõi trong panel Pipeline
            AddRound(g.Ws, new PipeRound
            {
                Title = $"Proxy {fileName}: {p.Branch} → {p.Target}",
                Group = $"proxy|{fileName}|{p.Branch}|{p.Target}",
                Items = new() { new PipeItem { ProjectId = gp.Id, Path = gp.PathWithNamespace, Kind = "mr", MrUrl = res.Url, Outcome = res.Outcome.ToString(), Status = "wait", Text = "Đang tìm pipeline…" } },
            });
            ProxyStep(run, 4, "done", "Xem trong panel Pipeline", res.Url, change);
            Log($"{tag} {p.Project} {p.Path}: xong – {res.Message}", LogKind.Success);
            if (f.NotifySuccess || res.Outcome == MrOutcome.AutoMerge)
                await NotifyAsync(ws, "Đã cập nhật proxy", $"{p.Project}: {p.Path}\nGerrit #{change} → {p.Branch}\n{res.Message}", res.Url, pending: res.Outcome == MrOutcome.AutoMerge);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            var msg = Describe(ex);
            ProxyStep(run, step, "error", msg, step == 3 ? mrUrl : null, change);
            Log($"{tag} {p.Project} {p.Path}: {ProxySteps[step]} lỗi – {msg}", LogKind.Error);
        }
    }

    // ---------------------------------------------------------------- cấu hình (tab Proxy trong popup Auto, chọn bằng ô chọn)
    private static List<ProxyProfile> ParseProxyList(JsonArray arr)
    {
        var list = new List<ProxyProfile>();
        foreach (var n in arr)
        {
            var p = new ProxyProfile
            {
                Project = ((string?)n?["project"] ?? "").Trim().Trim('/'),
                Branch = ((string?)n?["branch"] ?? "").Trim(),
                Path = ((string?)n?["path"] ?? "").Trim().TrimStart('/'),
                Target = ((string?)n?["target"] ?? "").Trim(),
            };
            if (p.Project.Length == 0) throw new GitLabException("Proxy: nhóm nào đó chưa chọn repo.");
            if (p.Branch.Length == 0) throw new GitLabException($"Proxy {p.Project}: chưa chọn branch proxy.");
            if (p.Target.Length == 0) throw new GitLabException($"Proxy {p.Project}: chưa chọn branch đích (vd testing2).");
            if (!list.Any(x => x.Project == p.Project && x.Branch == p.Branch && x.Target == p.Target)) list.Add(p);
        }
        return list;
    }

    /// <summary>File cấu hình (json / yaml / conf…) trong repo để chọn trong tab Proxy. Đọc cây file bên GitLab (bản sync của Gerrit).</summary>
    private async Task ProxyFilesAsync(JsonNode m)
    {
        var project = Str(m, "project");
        var refs = new[] { Str(m, "branch"), Str(m, "target") }.Where(x => x.Length > 0).Distinct().ToList();
        try
        {
            var g = ProxyGitLab(_ws, project);
            var cp = g.Project;
            List<string>? files = null;
            string? used = null;
            foreach (var r in refs)
            {
                try { files = await g.Gl.GetFilesAsync(cp.Id, r, _life.Token); used = r; break; }
                catch (GitLabException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound) { }
            }
            if (files == null) throw new GitLabException($"Repo {cp.Path} chưa có branch {string.Join(" / ", refs)}.");
            // Mọi file (UI duyệt theo thư mục), bỏ thư mục build / thư viện
            var list = files.Where(f => !f.Contains("node_modules/") && !f.StartsWith("bin/") && !f.Contains("/bin/") && !f.StartsWith("obj/") && !f.Contains("/obj/"))
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Take(5000).ToList();
            Send(new { type = "proxyFiles", project, @ref = used, files = list });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Send(new { type = "proxyFiles", project, error = Describe(ex), files = Array.Empty<string>() });
        }
    }

    // ---------------------------------------------------------------- cấu hình cũ (dạng chữ)
    /// <summary>Mỗi dòng: repo Gerrit | branch proxy | đường dẫn file | branch đích GitLab (trống = branch đích của Auto).</summary>
    private static List<ProxyProfile> ParseProxies(string text, string? defTarget)
    {
        var list = new List<ProxyProfile>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split('|').Select(x => x.Trim()).ToArray();
            if (parts.Length < 3 || parts[..3].Any(x => x.Length == 0))
                throw new GitLabException($"Dòng proxy \"{line}\" sai – cần: repo | branch proxy | đường dẫn file | branch đích");
            var target = parts.Length > 3 && parts[3].Length > 0 ? parts[3] : defTarget;
            if (string.IsNullOrEmpty(target)) throw new GitLabException($"Dòng proxy \"{line}\" thiếu branch đích (vd testing2).");
            list.Add(new ProxyProfile { Project = parts[0].Trim('/'), Branch = parts[1], Path = parts[2].TrimStart('/'), Target = target });
        }
        return list;
    }

    private static string ProxiesText(List<ProxyProfile> list) =>
        string.Join("\n", list.Select(p => $"{p.Project} | {p.Branch} | {p.Path} | {p.Target}"));
}
