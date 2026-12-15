using System.Text.Json;
using System.Text.Json.Nodes;

namespace GitLabMR;

/// <summary>
/// Panel Pipeline: mỗi lần Tạo MR / Tạo &amp; merge / Chạy pipeline là 1 "lượt". Lượt mới không dừng lượt cũ.
/// Một vòng lặp nền ~8 giây hỏi GitLab cho mọi pipeline chưa xong (của mọi tab), gửi lên UI và lưu file
/// (mở lại / cập nhật app vẫn thấy). Không khoá app: vẫn tạo / merge lượt khác bình thường.
///  - Pipeline vừa chạy: đọc đúng pipeline đó.
///  - MR đã merge: pipeline trên branch đích theo commit merge.
///  - MR chưa merge (mới tạo / chờ auto-merge): pipeline của MR (head_pipeline).
/// </summary>
public sealed partial class AppHost
{
    private sealed class PipeRound
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string Title { get; set; } = "";
        public DateTime At { get; set; } = DateTime.Now;
        /// <summary>Cùng khoá + cùng workspace + trong 30 phút = gộp vào 1 lượt (vd Proxy đẩy nhiều repo cùng 1 file, mỗi repo xong lúc khác nhau).</summary>
        public string? Group { get; set; }
        public List<PipeItem> Items { get; set; } = new();
    }

    private sealed class PipeItem
    {
        public long ProjectId { get; set; }
        public string Path { get; set; } = "";
        public string Kind { get; set; } = "run";      // run = pipeline tự chạy, mr = theo MR
        public string? MrUrl { get; set; }
        public string? Outcome { get; set; }           // kết quả MR (Merged, AutoMerge, Created…)
        public string? Ref { get; set; }               // branch để Chạy lại
        public long? Pid { get; set; }
        public string Status { get; set; } = "wait";   // creating, wait + trạng thái pipeline GitLab, none, error
        public string? Url { get; set; }
        public string Text { get; set; } = "";
        public DateTime? Started { get; set; }
        public double? Duration { get; set; }
        public bool Final { get; set; }
        /// <summary>Pipeline đang hiện đã chạy xong (đồng hồ dừng), dù dòng còn chờ (vd chờ auto-merge).</summary>
        public bool Done { get; set; }
        public DateTime Since { get; set; } = DateTime.Now;
        public List<JsonObject>? Jobs { get; set; }
        /// <summary>Lúc phát hiện pipeline fail (để tự kiểm tra lại nhẹ nhàng, phòng khi retry trên web GitLab).</summary>
        public DateTime? FailSince { get; set; }
        public DateTime? Checked { get; set; }
        /// <summary>Đã báo "pipeline xong" cho dòng này (theo branch trong cấu hình PipeNotify).</summary>
        public bool Notified { get; set; }
        /// <summary>IID pipeline (#số trên GitLab).</summary>
        public long? Num { get; set; }
        /// <summary>Kiểm tra version trên site (VersionSites): null = không áp dụng, wait / late / ok / newer / login / gone.</summary>
        public string? VerState { get; set; }
        /// <summary>IID đang chạy trên site (đọc từ API version).</summary>
        public long? VerNow { get; set; }
        public DateTime? VerSince { get; set; }
    }

    private const int MaxRounds = 12;
    /// <summary>Pipeline fail: kiểm tra lại mỗi phút trong 1 giờ đầu (bạn retry job trên web thì panel tự thấy đang chạy lại).</summary>
    private static readonly TimeSpan FailWatch = TimeSpan.FromHours(1), FailEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UiPipeEvery = TimeSpan.FromSeconds(5), UiPipeMax = TimeSpan.FromHours(3);
    /// <summary>
    /// GitLab có lúc kẹt pipeline ở "canceling" dù không còn job nào chạy: coi như "canceled" để hết đếm giờ / quay.
    /// Job cũng có thể kẹt "canceling" (runner không xác nhận huỷ, vd coverity) – tính là đã dừng; chỉ job còn running / pending thật mới giữ.
    /// </summary>
    private static string EffectiveStatus(string status, List<JsonObject>? jobs)
    {
        if (jobs is not { Count: > 0 }) return status;
        if (status == "canceling"
            && jobs.All(j => (string?)j["st"] is not ("running" or "pending" or "preparing" or "waiting_for_resource" or "waiting_for_callback")))
            return "canceled";
        // GitLab báo "running" nhưng không job nào chạy, chỉ còn job pending (hết runner, vd staging): hiện "chờ runner" cho khỏi tưởng đang chạy
        if (status == "running" && !jobs.Any(j => (string?)j["st"] is "running" or "preparing")
            && jobs.Any(j => (string?)j["st"] is "pending" or "waiting_for_resource"))
            return "waiting_for_resource";
        return status;
    }

    private static readonly HashSet<string> UiPipeDone = new() { "success", "failed", "canceled", "skipped" };
    /// <summary>Merge xong quá chừng này chưa thấy pipeline trên branch đích thì thôi chờ.</summary>
    private static readonly TimeSpan NoPipeAfterMerge = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, List<PipeRound>> _rounds = new();   // wsId -> lượt (mới nhất trước); khoá bằng chính dict
    private readonly Dictionary<string, (string Key, GitLabClient Gl)> _pipeGl = new();
    private readonly SemaphoreSlim _pipeWake = new(0, 1);
    private bool _pipeLoop;

    private static string PipeFile(string wsId) => Path.Combine(Platform.AppData, "GitLabMR", "pipelines", wsId + ".json");

    private List<PipeRound> RoundsOf(string wsId)
    {
        lock (_rounds)
        {
            if (_rounds.TryGetValue(wsId, out var list)) return list;
            try
            {
                var path = PipeFile(wsId);
                list = File.Exists(path) ? JsonSerializer.Deserialize<List<PipeRound>>(File.ReadAllText(path)) ?? new() : new();
            }
            catch { list = new(); }
            // App tắt giữa lúc đang tạo pipeline: không biết đã tạo chưa
            foreach (var it in list.SelectMany(r => r.Items).Where(i => i.Status is "creating" or "finding"))
            { it.Text = "App closed mid-way – retry"; it.Status = "error"; it.Final = true; }
            _rounds[wsId] = list;
            DedupeRounds(wsId);   // file của bản cũ có thể còn lượt trùng pipeline
            return list;
        }
    }

    private void SavePipes(string wsId)
    {
        try
        {
            string json;
            lock (_rounds) json = JsonSerializer.Serialize(RoundsOf(wsId));
            var path = PipeFile(wsId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, true);
        }
        catch { /* không ghi được thì vẫn chạy trong bộ nhớ */ }
    }

    private void SendPipes(string wsId)
    {
        object rounds;
        lock (_rounds)
            rounds = RoundsOf(wsId).Select(r => new
            {
                id = r.Id, title = r.Title, at = r.At,
                items = r.Items.Select(i => new
                {
                    id = i.ProjectId, path = i.Path, kind = i.Kind, mrUrl = i.MrUrl, status = i.Status, url = i.Url, text = i.Text,
                    pid = i.Pid, @ref = i.Ref, started = i.Started, duration = i.Duration, final = i.Final, done = i.Done, jobs = i.Jobs,
                    num = i.Num, ver = i.VerState, verNow = i.VerNow,
                }).ToList(),
            }).ToList();
        Send(new { type = "pipeRounds", wsId, rounds });
        // Tab Gerrit có Auto merge sang tab GitLab này: panel Pipeline ở tab Gerrit cũng hiện các lượt này
        foreach (var g in _cfg.Workspaces.Where(w => w.Kind == "gerrit" && w.Auto?.GitLabWs == wsId))
            Send(new { type = "pipeRounds", wsId = g.Id, rounds, via = _cfg.Workspaces.FirstOrDefault(w => w.Id == wsId)?.Name });
    }

    /// <summary>Tab GitLab mà panel Pipeline của tab này hiển thị (tab Gerrit: tab GitLab đã chọn trong Auto).</summary>
    private string? PipeWsOf(Workspace ws) =>
        ws.Kind == "gitlab" ? ws.Id
        : ws.Auto?.GitLabWs is { Length: > 0 } g && _cfg.Workspaces.Any(w => w.Id == g && w.Kind == "gitlab") ? g : null;

    private void AddRound(Workspace ws, PipeRound round)
    {
        lock (_rounds)
        {
            var list = RoundsOf(ws.Id);
            var same = round.Group == null ? null : list.FirstOrDefault(r => r.Group == round.Group && (DateTime.Now - r.At).TotalMinutes <= 30);
            if (same != null)
            {
                foreach (var it in round.Items) { same.Items.RemoveAll(x => x.ProjectId == it.ProjectId); same.Items.Add(it); }
                same.Items.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
            }
            else list.Insert(0, round);
            if (list.Count > MaxRounds) list.RemoveRange(MaxRounds, list.Count - MaxRounds);
        }
        SavePipes(ws.Id);
        SendPipes(ws.Id);
        StartPipeLoop();
        WakePipes(); // vòng theo dõi đang ngủ (không có pipeline nào chạy): gọi dậy ngay, không đợi tới 5 phút
    }

    /// <summary>
    /// 1 pipeline (cùng repo + cùng pipeline id = cùng #IID) chỉ nằm ở 1 lượt: lượt mới nhất giữ, lượt cũ bỏ dòng trùng,
    /// lượt cũ hết dòng thì xoá (bấm Old pipeline nhiều lần / merge rồi nạp lại không đẻ thêm lượt giống hệt).
    /// Giữ lại trạng thái đã báo (version, PipeNotify) của dòng cũ để không báo lại. Gọi trong lock (_rounds) hoặc tự khoá.
    /// </summary>
    private bool DedupeRounds(string wsId)
    {
        lock (_rounds)
        {
            var list = RoundsOf(wsId);
            var changed = false;
            // Lượt mới mà mọi pipeline đã nằm trong 1 lượt cũ (vd nạp lại 2/3 repo): bỏ lượt mới, giữ nguyên lượt cũ, không tách đôi
            for (var i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r.Items.Count == 0 || r.Items.Any(x => x.Pid == null)) continue;   // còn dòng đang tìm: chưa biết
                var keys = r.Items.Select(x => (x.ProjectId, x.Pid!.Value)).ToHashSet();
                var older = list.Skip(i + 1).FirstOrDefault(o => keys.All(k => o.Items.Any(x => x.ProjectId == k.Item1 && x.Pid == k.Item2)));
                if (older == null) continue;
                foreach (var it in r.Items)
                {
                    var keep = older.Items.First(x => x.ProjectId == it.ProjectId && x.Pid == it.Pid);
                    // dòng mới vừa đọc từ GitLab: lấy trạng thái mới nhất cho dòng cũ
                    keep.Status = it.Status; keep.Url = it.Url; keep.Jobs = it.Jobs ?? keep.Jobs; if (keep.Kind == "run") keep.Text = it.Text;
                    keep.Started = it.Started; keep.Duration = it.Duration; keep.Done = it.Done; keep.Final = it.Final; keep.Num ??= it.Num;
                }
                // lượt cũ lên chỗ lượt vừa bấm (đầu danh sách), không chìm xuống dưới
                list.RemoveAt(i);
                list.Remove(older);
                list.Insert(i, older);
                older.At = DateTime.Now;
                i--;
                changed = true;
            }
            var seen = new Dictionary<(long, long), PipeItem>();
            foreach (var r in list)                       // mới nhất trước
                foreach (var it in r.Items.ToList())
                {
                    if (it.Pid is not { } pid) continue;
                    if (!seen.TryGetValue((it.ProjectId, pid), out var keep)) { seen[(it.ProjectId, pid)] = it; continue; }
                    keep.VerState ??= it.VerState; keep.VerNow ??= it.VerNow; keep.VerSince ??= it.VerSince;
                    keep.Notified |= it.Notified;
                    keep.MrUrl ??= it.MrUrl; keep.Outcome ??= it.Outcome;
                    r.Items.Remove(it);
                    changed = true;
                }
            if (list.RemoveAll(r => r.Items.Count == 0) > 0) changed = true;
            return changed;
        }
    }

    private void WakePipes()
    {
        try { if (_pipeWake.CurrentCount == 0) _pipeWake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Client GitLab riêng cho panel (không dùng chung client của form, form đổi tab / kết nối lại không ảnh hưởng).</summary>
    private GitLabClient? PipeGl(Workspace ws)
    {
        var token = AppConfig.GetToken(ws);
        if (token == null || !ProjectRef.TryParse(ws.Sources.FirstOrDefault(), out var r, out _)) return null;
        var key = $"{r!.BaseUrl}|{token}|{ws.IgnoreSsl}";
        lock (_pipeGl)
        {
            if (_pipeGl.TryGetValue(ws.Id, out var c) && c.Key == key) return c.Gl;
            if (_pipeGl.TryGetValue(ws.Id, out var old)) old.Gl.Dispose();
            var gl = new GitLabClient(r.BaseUrl, token, ws.IgnoreSsl);
            _pipeGl[ws.Id] = (key, gl);
            return gl;
        }
    }

    // ---------------------------------------------------------------- nguồn lượt
    /// <summary>Sau Tạo MR / Tạo &amp; merge: thêm lượt theo dõi pipeline của các MR (không dừng lượt trước).</summary>
    private void WatchUiPipelines(GitLabClient gl, List<(GlProject P, MrResult R)> items, string title, Workspace? ws = null)
    {
        var watch = items.Where(x => x.R.Url != null && x.R.Outcome is MrOutcome.Merged or MrOutcome.AutoMerge or MrOutcome.Created or MrOutcome.AlreadyOpen).ToList();
        if (watch.Count == 0) return;
        AddRound(ws ?? _ws, new PipeRound
        {
            Title = title,
            Items = watch.Select(x => new PipeItem
            {
                ProjectId = x.P.Id, Path = x.P.PathWithNamespace, Kind = "mr", MrUrl = x.R.Url, Outcome = x.R.Outcome.ToString(),
                Status = "wait", Text = "Finding…",
            }).ToList(),
        });
    }

    /// <summary>Nút "Chạy pipeline mới" trong panel: tạo lượt ngay, gọi GitLab ở nền (không khoá app).</summary>
    private void PipeRun(JsonNode m)
    {
        var ws = _ws;
        if (ws.Kind != "gitlab") throw new GitLabException("Chạy pipeline chỉ dùng cho tab GitLab.");
        var st = St;
        if (!st.IsConnected) throw new GitLabException("Kết nối trước đã.");
        var refName = Str(m, "ref");
        if (refName.Length == 0) throw new GitLabException("Nhập branch cần chạy pipeline.");
        var targets = Ids(m).Where(st.Projects.ContainsKey).Select(id => st.Projects[id]).ToList();
        if (targets.Count == 0) throw new GitLabException("Chưa chọn project nào.");
        _cfg.RememberBranch(refName);
        TrySave();
        Send(new { type = "branches", branches = _cfg.BranchHistory });
        var round = new PipeRound
        {
            Title = $"New pipeline · {refName}",
            Items = targets.Select(p => new PipeItem { ProjectId = p.Id, Path = p.PathWithNamespace, Kind = "run", Ref = refName, Status = "creating", Text = "Creating…" }).ToList(),
        };
        AddRound(ws, round);
        Log($"── [{ws.Name}] Chạy pipeline trên {refName} · {targets.Count} project", LogKind.Info);
        _ = Task.Run(() => CreatePipelinesAsync(ws, round.Items));
    }

    private async Task CreatePipelinesAsync(Workspace ws, List<PipeItem> items)
    {
        var gl = PipeGl(ws);
        using var gate = new SemaphoreSlim(MaxParallel);
        await Task.WhenAll(items.Select(async it =>
        {
            await gate.WaitAsync(_life.Token);
            try
            {
                if (gl == null) throw new GitLabException("Workspace chưa có token.");
                if (!await gl.BranchExistsAsync(it.ProjectId, it.Ref!, _life.Token))
                    lock (_rounds) { it.Status = "error"; it.Text = $"No branch {it.Ref}"; it.Final = true; }
                else
                {
                    var pl = await gl.CreatePipelineAsync(it.ProjectId, it.Ref!, _life.Token);
                    lock (_rounds) { it.Pid = pl.Id; it.Num = pl.Num; it.Status = pl.Status; it.Url = pl.WebUrl; it.Text = $"#{pl.Num} · {pl.Ref}"; it.Since = DateTime.Now; it.Jobs = null; }
                    Log($"[{it.Path}] Pipeline #{pl.Num} trên {it.Ref} {pl.WebUrl}", LogKind.Success);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                lock (_rounds) { it.Status = "error"; it.Text = Describe(ex); it.Final = true; }
                Log($"[{it.Path}] Không chạy được pipeline: {Describe(ex)}", LogKind.Error);
            }
            finally { gate.Release(); }
            SavePipes(ws.Id);
            SendPipes(ws.Id);
        }));
        WakePipes();
    }

    private (PipeItem It, Workspace Ws)? FindItem(JsonNode m)
    {
        var rid = Str(m, "round");
        var pid = (long?)m["id"] ?? 0;
        lock (_rounds)
            foreach (var ws in _cfg.Workspaces.Where(w => w.Kind == "gitlab"))
                if (RoundsOf(ws.Id).FirstOrDefault(r => r.Id == rid)?.Items.FirstOrDefault(i => i.ProjectId == pid) is { } it) return (it, ws);
        return null;
    }

    /// <summary>Dòng đã retry: quay lại theo dõi để trạng thái tự cập nhật.</summary>
    private void ResumeItem(PipeItem it, string text)
    {
        lock (_rounds) { it.Final = false; it.Done = false; it.Since = DateTime.Now; it.Checked = null; it.FailSince = null; it.Text = text; }
    }

    /// <summary>Retry 1 job (nút ⟳ cạnh job trong popup, giống GitLab). Job manual thì Play.</summary>
    private async Task PipeJobRetryAsync(JsonNode m)
    {
        if (FindItem(m) is not var (it, ws)) throw new GitLabException("Không còn dòng này – mở lại panel.");
        var jobId = (long?)m["job"] ?? 0;
        JsonObject? j;
        lock (_rounds) j = it.Jobs?.FirstOrDefault(x => (long?)x["id"] == jobId);
        if (j == null) throw new GitLabException("Không thấy job – bấm Refresh rồi thử lại.");
        var name = (string?)j["n"] ?? "job"; var st = (string?)j["st"] ?? "";
        if ((bool?)j["br"] == true) throw new GitLabException("Đây là job trigger pipeline con – retry trên GitLab.");
        if (st is "running" or "pending" or "created" or "preparing" or "waiting_for_resource" or "scheduled") throw new GitLabException($"{name} đang chạy / chờ.");
        var gl = PipeGl(ws) ?? throw new GitLabException("Workspace chưa có token.");
        if (st == "manual") await gl.PlayJobAsync(it.ProjectId, jobId, _life.Token); else await gl.RetryJobAsync(it.ProjectId, jobId, _life.Token);
        Log($"[{it.Path}] Retry job {name}", LogKind.Success);
        ResumeItem(it, $"Retry {name}");
        SavePipes(ws.Id); SendPipes(ws.Id); WakePipes();
    }

    private static bool HasFailed(PipeItem it) =>
        it.Pid != null && (it.Status == "failed" || (it.Jobs?.Any(j => (string?)j["st"] == "failed" && (bool?)j["af"] != true) ?? false));

    /// <summary>Retry mọi job fail của pipeline: 1 repo (có id) hoặc mọi repo đang fail của lượt.</summary>
    private async Task PipeRetryFailedAsync(JsonNode m)
    {
        var rid = Str(m, "round");
        var single = m["id"] != null;
        Workspace? ws = null; PipeRound? round = null;
        lock (_rounds)
            foreach (var w in _cfg.Workspaces.Where(w => w.Kind == "gitlab"))
                if (RoundsOf(w.Id).FirstOrDefault(r => r.Id == rid) is { } r) { ws = w; round = r; break; }
        if (ws == null || round == null) throw new GitLabException("Không còn lượt này – mở lại panel.");
        var pid = (long?)m["id"] ?? 0;
        List<PipeItem> items;
        lock (_rounds) items = round.Items.Where(i => (!single || i.ProjectId == pid) && HasFailed(i)).ToList();
        if (items.Count == 0) throw new GitLabException("Không có pipeline nào fail để retry.");
        var gl = PipeGl(ws) ?? throw new GitLabException("Workspace chưa có token.");
        var wsx = ws;
        Log($"── [{ws.Name}] Retry failed · {items.Count} repo", LogKind.Info);
        using var gate = new SemaphoreSlim(5);
        await Task.WhenAll(items.Select(async it =>
        {
            await gate.WaitAsync(_life.Token);
            try
            {
                await gl.RetryPipelineAsync(it.ProjectId, it.Pid!.Value, _life.Token);
                Log($"[{it.Path}] Retry failed pipeline #{it.Pid}", LogKind.Success);
                ResumeItem(it, $"#{it.Pid} · retrying failed jobs");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                lock (_rounds) it.Text = "Retry failed: " + Describe(ex);
                Log($"[{it.Path}] Retry failed lỗi: {Describe(ex)}", LogKind.Error);
            }
            finally { gate.Release(); }
        }));
        SavePipes(wsx.Id); SendPipes(wsx.Id); WakePipes();
    }

    /// <summary>Chạy lại: pipeline mới trên cùng branch.</summary>
    private void PipeRetry(JsonNode m)
    {
        if (FindItem(m) is not var (it, ws)) throw new GitLabException("Không còn dòng này – mở lại panel.");
        if (string.IsNullOrEmpty(it.Ref)) throw new GitLabException("Chưa biết branch của pipeline này – đợi tìm xong pipeline rồi chạy lại.");
        lock (_rounds) { it.Kind = "run"; it.Pid = null; it.Status = "creating"; it.Text = "Creating…"; it.Final = false; it.Done = false; it.Url = null; it.Jobs = null; it.Started = null; it.Duration = null; }
        SendPipes(ws.Id);
        _ = Task.Run(() => CreatePipelinesAsync(ws, new() { it }));
    }

    private async Task PipeCancelAsync(JsonNode m)
    {
        if (FindItem(m) is not var (it, ws)) throw new GitLabException("Không còn dòng này – mở lại panel.");
        if (it.Pid is not { } plId) throw new GitLabException("Chưa có pipeline để huỷ.");
        var gl = PipeGl(ws) ?? throw new GitLabException("Workspace chưa có token.");
        var pl = await gl.CancelPipelineAsync(it.ProjectId, plId, _life.Token);
        lock (_rounds) { it.Status = pl.Status; }
        SendPipes(ws.Id);
        WakePipes();
    }

    /// <summary>
    /// Chạy lại 1 step (stage) trên pipeline cũ của nhiều repo trong 1 lượt: mọi job thuộc stage đó được retry (manual thì Play).
    /// Không tạo pipeline mới. only: chỉ repo có job fail / huỷ trong stage; ids: chỉ các project này (nút ⟳ từng dòng).
    /// </summary>
    private void PipeRerun(JsonNode m)
    {
        var rid = Str(m, "round");
        var stage = Str(m, "stage");
        var only = Bool(m, "only");
        var ids = m["ids"]?.AsArray().Select(x => (long)x!).ToHashSet();
        if (stage.Length == 0) throw new GitLabException("Chọn step cần chạy lại.");
        Workspace? ws = null; PipeRound? round = null;
        lock (_rounds)
            foreach (var w in _cfg.Workspaces.Where(w => w.Kind == "gitlab"))
                if (RoundsOf(w.Id).FirstOrDefault(r => r.Id == rid) is { } r) { ws = w; round = r; break; }
        if (ws == null || round == null) throw new GitLabException("Không còn lượt này – mở lại panel.");
        List<PipeItem> items;
        lock (_rounds)
            items = round.Items.Where(i => i.Jobs != null && i.Jobs.Any(j => (string?)j["s"] == stage)
                                           && (ids == null || ids.Contains(i.ProjectId))
                                           && (!only || i.Jobs.Any(j => (string?)j["s"] == stage && (string?)j["st"] is "failed" or "canceled"))).ToList();
        if (items.Count == 0) throw new GitLabException("Không có repo nào có step này" + (only ? " ở trạng thái fail / huỷ." : "."));
        Log($"── [{ws.Name}] Chạy lại step \"{stage}\" · {items.Count} repo", LogKind.Info);
        var wsx = ws;
        _ = Task.Run(() => RerunStageAsync(wsx, stage, items));
    }

    private async Task RerunStageAsync(Workspace ws, string stage, List<PipeItem> items)
    {
        var gl = PipeGl(ws);
        using var gate = new SemaphoreSlim(5);
        await Task.WhenAll(items.Select(async it =>
        {
            await gate.WaitAsync(_life.Token);
            try
            {
                if (gl == null) throw new GitLabException("Workspace chưa có token.");
                List<JsonObject> jobs;
                lock (_rounds) jobs = it.Jobs!.Where(j => (string?)j["s"] == stage).ToList();
                var done = 0; var skipped = new List<string>();
                foreach (var j in jobs)
                {
                    var id = (long?)j["id"] ?? 0; var st = (string?)j["st"] ?? ""; var name = (string?)j["n"] ?? "";
                    if (id == 0 || (bool?)j["br"] == true) { skipped.Add($"{name} (trigger job – retry on GitLab)"); continue; }
                    if (st is "running" or "pending" or "created" or "preparing" or "waiting_for_resource" or "scheduled") { skipped.Add($"{name} (running)"); continue; }
                    if (st == "manual") await gl.PlayJobAsync(it.ProjectId, id, _life.Token); else await gl.RetryJobAsync(it.ProjectId, id, _life.Token);
                    done++;
                }
                lock (_rounds)
                {
                    it.Final = false; it.Done = false; it.Since = DateTime.Now; // quay lại theo dõi
                    it.Text = done > 0 ? $"Re-ran {stage} ({done} jobs)" + (skipped.Count > 0 ? $", skipped: {string.Join("; ", skipped)}" : "")
                                       : $"{stage}: nothing re-ran – {string.Join("; ", skipped)}";
                }
                Log($"[{it.Path}] Chạy lại step {stage}: {done} job" + (skipped.Count > 0 ? $", bỏ qua {skipped.Count}" : ""), done > 0 ? LogKind.Success : LogKind.Warn);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                lock (_rounds) it.Text = $"Re-run {stage} failed: {Describe(ex)}";
                Log($"[{it.Path}] Chạy lại step {stage} lỗi: {Describe(ex)}", LogKind.Error);
            }
            finally { gate.Release(); }
        }));
        SavePipes(ws.Id);
        SendPipes(ws.Id);
        WakePipes();
    }

    /// <summary>
    /// Đầu lượt chạy gần nhất của pipeline (GitLab giữ giờ bắt đầu cũ và cộng dồn duration qua các lần retry):
    /// - Có job đã retry: lượt hiện tại bắt đầu ở lần chạy mới sớm nhất (của job đã retry) sau khi các lần chạy cũ xong.
    /// - Không: job bắt đầu sau khi mọi job trước đó đã xong hơn 10 phút = chạy lại / play job của pipeline cũ.
    /// Không thấy lượt chạy lại thì null (dùng giờ bắt đầu của pipeline).
    /// </summary>
    private static DateTime? RunStart(List<GlJob> jobs, List<GlJob>? retried = null)
    {
        DateTime? start = null;
        if (retried is { Count: > 0 })
        {
            var names = retried.Select(j => (j.Stage, j.Name)).ToHashSet();
            var oldFin = retried.Max(j => j.FinishedAt ?? j.StartedAt ?? DateTime.MinValue);
            start = jobs.Where(j => names.Contains((j.Stage, j.Name)) && j.StartedAt is { } s && s >= oldFin.AddSeconds(-5))
                .Min(j => j.StartedAt);
            // lần chạy mới chưa bắt đầu (pending): tính từ lúc bấm retry ≈ lúc lần cũ xong
            start ??= jobs.Any(j => names.Contains((j.Stage, j.Name)) && j.StartedAt == null) && oldFin > DateTime.MinValue ? oldFin : null;
        }
        DateTime? lastFin = null;
        foreach (var j in jobs.Where(j => j.StartedAt != null).OrderBy(j => j.StartedAt))
        {
            if (lastFin is { } lf && j.StartedAt!.Value - lf > TimeSpan.FromMinutes(10) && (start == null || j.StartedAt > start)) start = j.StartedAt;
            var fin = j.FinishedAt ?? DateTime.MaxValue;
            if (lastFin == null || fin > lastFin) lastFin = fin;
        }
        return start;
    }

    private static List<JsonObject> JobsJson(List<GlJob> list) =>
        list.OrderBy(j => j.Id).Select(j => new JsonObject
        {
            ["id"] = j.Id, ["br"] = j.Bridge, ["s"] = j.Stage, ["n"] = j.Name, ["st"] = j.Status, ["d"] = j.Duration, ["af"] = j.AllowFailure, ["u"] = j.WebUrl,
        }).ToList();

    /// <summary>
    /// "Thêm pipeline có sẵn": lấy pipeline mới nhất của 1 branch (trong N ngày gần đây) cho các project đã tick, kể cả pipeline
    /// do người khác / lúc khác tạo, đưa vào panel thành 1 lượt để xem step và chạy lại step. Chỉ đọc từ GitLab.
    /// </summary>
    private void PipeImport(JsonNode m)
    {
        var ws = _ws;
        if (ws.Kind != "gitlab") throw new GitLabException("Thêm pipeline có sẵn chỉ dùng ở tab GitLab.");
        var st = St;
        if (!st.IsConnected) throw new GitLabException("Kết nối trước đã.");
        var refName = Str(m, "ref");
        if (refName.Length == 0) throw new GitLabException("Nhập branch của pipeline cần tìm.");
        var days = Math.Clamp((int?)m["days"] ?? 3, 1, 365);
        var targets = Ids(m).Where(st.Projects.ContainsKey).Select(id => st.Projects[id]).ToList();
        if (targets.Count == 0) throw new GitLabException("Chưa chọn project nào.");
        _cfg.RememberBranch(refName);
        TrySave();
        var round = new PipeRound
        {
            Title = $"Old pipeline · {refName} ({days}d)",
            Items = targets.Select(p => new PipeItem { ProjectId = p.Id, Path = p.PathWithNamespace, Kind = "run", Ref = refName, Status = "finding", Text = "Finding…" }).ToList(),
        };
        AddRound(ws, round);
        Log($"── [{ws.Name}] Tìm pipeline của {refName} trong {days} ngày · {targets.Count} project", LogKind.Info);
        _ = Task.Run(() => ImportPipelinesAsync(ws, round.Items, refName, days));
    }

    private async Task ImportPipelinesAsync(Workspace ws, List<PipeItem> items, string refName, int days)
    {
        var gl = PipeGl(ws);
        var since = DateTime.UtcNow.AddDays(-days);
        using var gate = new SemaphoreSlim(5);
        await Task.WhenAll(items.Select(async it =>
        {
            await gate.WaitAsync(_life.Token);
            try
            {
                if (gl == null) throw new GitLabException("Workspace chưa có token.");
                var pl = (await gl.GetPipelinesByRefAsync(it.ProjectId, refName, _life.Token))
                    .Where(x => (x.CreatedAt?.ToUniversalTime() ?? DateTime.MinValue) >= since).OrderByDescending(x => x.Id).FirstOrDefault();
                if (pl == null)
                {
                    lock (_rounds) { it.Status = "none"; it.Text = $"No pipeline ({days}d)"; it.Final = true; }
                    return;
                }
                pl = await gl.GetPipelineAsync(it.ProjectId, pl.Id, _life.Token); // đủ giờ chạy
                List<JsonObject>? jobs = null;
                DateTime? runStart = null;
                try { var rt = new List<GlJob>(); var jl = await gl.GetPipelineJobsAsync(it.ProjectId, pl.Id, _life.Token, rt); jobs = JobsJson(jl); runStart = RunStart(jl, rt); }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
                lock (_rounds)
                {
                    var eff = EffectiveStatus(pl.Status, jobs);
                    it.Pid = pl.Id; it.Num = pl.Num; it.Status = eff; it.Url = pl.WebUrl; it.Jobs = jobs;
                    it.Text = $"#{pl.Num} · {pl.Ref}" + (pl.CreatedAt is { } c ? $" · {c.ToLocalTime():dd/MM HH:mm}" : "");
                    it.Started = pl.StartedAt ?? pl.CreatedAt;
                    it.Duration = pl.Duration ?? (pl.FinishedAt is { } fin && it.Started is { } s0 ? (fin - s0).TotalSeconds : null);
                    if (runStart is { } rs && it.Started is { } ps && rs > ps)
                    {
                        it.Started = rs;
                        if (pl.FinishedAt is { } fin2 && fin2 > rs) it.Duration = (fin2 - rs).TotalSeconds;
                    }
                    it.Done = UiPipeDone.Contains(eff);
                    it.Final = it.Done;          // đã xong thì không cần theo dõi; đang chạy thì vòng theo dõi lo tiếp
                    if (pl.Status == "failed") it.FailSince = DateTime.Now;
                    it.Since = DateTime.Now;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                lock (_rounds) { it.Status = "error"; it.Text = Describe(ex); it.Final = true; }
                Log($"[{it.Path}] Không lấy được pipeline của {refName}: {Describe(ex)}", LogKind.Warn);
            }
            finally { gate.Release(); }
        }));
        DedupeRounds(ws.Id);
        SavePipes(ws.Id);
        SendPipes(ws.Id);
        WakePipes();
    }

    /// <summary>
    /// Làm mới: đọc lại trạng thái từ GitLab (chỉ đọc, không chạy gì), kể cả dòng đã xong – dùng khi retry job trên web GitLab.
    /// scope: all (mọi lượt của tab GitLab đang xem) / round (1 lượt) / item (1 repo).
    /// </summary>
    private void PipeRefresh(JsonNode m)
    {
        var scope = Str(m, "scope");
        var rid = Str(m, "round");
        var pid = (long?)m["id"] ?? 0;
        List<PipeItem> items = new();
        lock (_rounds)
        {
            if (scope == "all")
            {
                var wsId = PipeWsOf(_ws) ?? throw new GitLabException("Tab này chưa có pipeline nào.");
                items = RoundsOf(wsId).SelectMany(r => r.Items).ToList();
            }
            else
            {
                PipeRound? round = null;
                foreach (var w in _cfg.Workspaces.Where(w => w.Kind == "gitlab"))
                    if (RoundsOf(w.Id).FirstOrDefault(r => r.Id == rid) is { } r) { round = r; break; }
                if (round == null) throw new GitLabException("Không còn lượt này – mở lại panel.");
                items = scope == "round" ? round.Items.ToList() : round.Items.Where(i => i.ProjectId == pid).ToList();
            }
            items = items.Where(i => i.Status is not ("creating" or "finding") && !(i.Kind == "run" && i.Pid == null)).ToList();
            foreach (var it in items) { it.Final = false; it.Since = DateTime.Now; it.Checked = null; } // quay lại theo dõi
        }
        if (items.Count == 0) { Send(new { type = "toast", text = "Nothing to refresh" }); return; }
        WakePipes();
        Send(new { type = "toast", text = $"Refreshing {items.Count}…" });
    }

    private void PipeClear()
    {
        if (PipeWsOf(_ws) is not { } id) return;
        lock (_rounds) RoundsOf(id).RemoveAll(r => r.Items.All(i => i.Final));
        SavePipes(id);
        SendPipes(id);
    }

    // ---------------------------------------------------------------- vòng lặp nền
    private void StartPipeLoop()
    {
        if (_pipeLoop) return;
        _pipeLoop = true;
        _ = Task.Run(async () =>
        {
            while (!_life.IsCancellationRequested)
            {
                var busy = false; var watching = false;
                foreach (var ws in _cfg.Workspaces.Where(w => w.Kind == "gitlab").ToList())
                {
                    List<PipeItem> live; int pendingFail;
                    lock (_rounds)
                    {
                        var all = RoundsOf(ws.Id).SelectMany(r => r.Items).ToList();
                        var now = DateTime.Now;
                        bool Failing(PipeItem i) => i.Final && i.Status == "failed" && i.Pid != null && i.FailSince is { } f && now - f < FailWatch;
                        live = all.Where(i => (!i.Final && i.Status != "creating" && i.Status != "finding")
                                              || (Failing(i) && now - (i.Checked ?? DateTime.MinValue) >= FailEvery)).ToList();
                        pendingFail = all.Count(Failing);
                    }
                    if (pendingFail > 0) watching = true;
                    if (live.Count == 0) continue;
                    if (live.Any(i => !i.Final)) busy = true;
                    HashSet<PipeItem> before;
                    lock (_rounds) before = live.Where(i => !i.Final).ToHashSet();
                    var gl = PipeGl(ws);
                    if (gl == null) continue;
                    // Hỏi GitLab song song (mỗi repo ~4–5 request): lần lượt thì nhiều repo mất cả chục giây mỗi vòng
                    using var gate = new SemaphoreSlim(5);
                    try
                    {
                        await Task.WhenAll(live.Select(async it =>
                        {
                            await gate.WaitAsync(_life.Token);
                            try { await UpdateItemAsync(gl, it, _life.Token); }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                lock (_rounds)
                                {
                                    it.Text = "Read error: " + Describe(ex);
                                    // MR / pipeline không còn (404): dừng theo dõi dòng này
                                    if (ex is GitLabException { Status: System.Net.HttpStatusCode.NotFound }) { it.Status = "error"; it.Final = true; }
                                }
                            }
                            finally { gate.Release(); }
                            if (DateTime.Now - it.Since > UiPipeMax) lock (_rounds) it.Final = true;
                        }));
                    }
                    catch (OperationCanceledException) { return; }
                    DedupeRounds(ws.Id);   // dòng MR vừa tìm ra pipeline có thể trùng pipeline đã có ở lượt khác
                    SavePipes(ws.Id);
                    SendPipes(ws.Id);
                    try { await NotifyPipeDoneAsync(ws, before); } catch (Exception ex) { Log($"[Pipeline] Không báo được: {Describe(ex)}", LogKind.Warn); }
                }
                try { await _pipeWake.WaitAsync(busy ? UiPipeEvery : watching ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5), _life.Token); }
                catch (OperationCanceledException) { return; }
            }
        });
    }

    /// <summary>
    /// Pipeline xong ở branch cần theo dõi (cấu hình chung PipeNotify, mặc định prod): mỗi lượt báo 1 tin khi mọi repo của branch đó đã xong.
    /// Báo toast + Zalo chung của Auto. Chỉ cửa sổ giữ khoá Auto báo Zalo (tránh 2 cửa sổ báo đôi).
    /// </summary>
    private async Task NotifyPipeDoneAsync(Workspace ws, HashSet<PipeItem> before)
    {
        var branches = _cfg.PipeNotify.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (branches.Count == 0 || before.Count == 0) return;
        var msgs = new List<(string Title, string Text, string? Url, bool Bad)>();
        lock (_rounds)
        {
            foreach (var r in RoundsOf(ws.Id))
            {
                var mine = r.Items.Where(i => i.Pid != null && !i.Notified && i.Ref != null && branches.Contains(i.Ref)).ToList();
                if (mine.Count == 0 || !mine.All(i => i.Final)) continue;
                // Lượt tự theo dõi (người khác build): đợi thêm chút phòng repo khác của cùng đợt build chưa kịp hiện
                if (r.Group?.StartsWith("watch|") == true && DateTime.Now - mine.Max(i => i.Since) < TimeSpan.FromSeconds(90)) continue;
                if (!mine.Any(before.Contains)) continue;      // không có dòng nào vừa xong ở vòng này (vd lượt cũ nạp lại từ file)
                foreach (var i in mine) i.Notified = true;
                var bad = mine.Count(i => i.Status is "failed" or "error");
                var lines = mine.OrderByDescending(i => i.Status is "failed" or "error").Select(i =>
                {
                    var icon = i.Status == "success" ? "✓" : i.Status is "failed" or "error" ? "✗" : "⊘";
                    var shortName = i.Path.Contains('/') ? i.Path[(i.Path.LastIndexOf('/') + 1)..] : i.Path;
                    var failedJobs = i.Status == "failed" && i.Jobs != null
                        ? " – " + string.Join(", ", i.Jobs.Where(j => (string?)j["st"] == "failed" && j["af"]?.GetValue<bool>() != true).Select(j => (string?)j["n"]).Take(3))
                        : "";
                    var dur = i.Duration is { } d ? $" ({(d < 60 ? $"{d:0}s" : $"{(int)(d / 60)}m{(int)(d % 60):00}s")})" : "";
                    return $"{icon} {shortName} {i.Text.Split(' ')[0]} {i.Status}{dur}{failedJobs}";
                });
                var branch = mine[0].Ref!;
                var title = bad > 0 ? $"Pipeline {branch}: {bad}/{mine.Count} fail" : $"Pipeline {branch} xong ({mine.Count} repo)";
                msgs.Add((title, r.Title + "\n" + string.Join("\n", lines), mine.FirstOrDefault(i => i.Status is "failed" or "error")?.Url ?? mine[0].Url, bad > 0));
            }
        }
        foreach (var m in msgs)
        {
            Send(new { type = "toast", text = m.Title, err = m.Bad });
            if (!AutoOwner()) continue;
            var gw = ZaloWsFor(ws);
            if (gw != null) await ChannelsAsync(gw, m.Title, m.Text, m.Url, m.Bad, m.Bad ? "❌" : "✅", m.Bad);
        }
        if (msgs.Count > 0) SavePipes(ws.Id);
    }

    // ---------------------------------------------------------------- tự theo dõi branch (vd prod do đội khác build)
    private bool _bwLoop;
    private readonly Dictionary<string, long> _bwSeen = new();

    /// <summary>
    /// Branch trong PipeNotify (vd prod): mỗi phút hỏi pipeline mới nhất của các repo ★ (favorite) trong từng workspace GitLab.
    /// Thấy pipeline mới (kể cả do người khác chạy, token chỉ đọc cũng được) thì thêm vào panel Pipeline,
    /// vòng theo dõi lo phần còn lại và báo toast + Zalo khi cả đợt xong. Chỉ cửa sổ giữ khoá Auto chạy.
    /// </summary>
    private void StartBranchWatch()
    {
        if (_bwLoop) return;
        _bwLoop = true;
        _ = Task.Run(async () =>
        {
            while (!_life.IsCancellationRequested)
            {
                try { await BranchWatchTickAsync(); } catch (OperationCanceledException) { return; } catch (Exception ex) { Log($"[Pipeline] Theo dõi branch lỗi: {Describe(ex)}", LogKind.Warn); }
                try { await Task.Delay(TimeSpan.FromSeconds(60), _life.Token); } catch { return; }
            }
        });
    }

    // repo|branch đã thấy pipeline trong khung giờ hôm nay → thôi quét tới ngày mai (chỉ dùng khi có khung giờ)
    private readonly HashSet<string> _bwDone = new();

    /// <summary>Khung "HH:mm-HH:mm" (qua nửa đêm được). Trống / sai định dạng = cả ngày. Trả về giờ bắt đầu của lần khung gần nhất đã mở.</summary>
    private static bool InWatchWindow(string win, out DateTime windowStart)
    {
        windowStart = DateTime.Today;
        var p = win.Split('-', StringSplitOptions.TrimEntries);
        if (p.Length != 2 || !TimeSpan.TryParse(p[0], out var a) || !TimeSpan.TryParse(p[1], out var b)) return true;
        var now = DateTime.Now.TimeOfDay;
        bool inside = a <= b ? now >= a && now < b : now >= a || now < b;
        windowStart = DateTime.Today + a;
        if (a > b && now < b) windowStart -= TimeSpan.FromDays(1);
        return inside;
    }

    private async Task BranchWatchTickAsync()
    {
        var branches = _cfg.PipeNotify.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (branches.Count == 0 || !AutoOwner()) return;
        var win = _cfg.PipeNotifyWindow;
        var hasWin = !string.IsNullOrWhiteSpace(win);
        var inWin = InWatchWindow(win, out var winStart);
        if (hasWin && !inWin) { lock (_bwSeen) _bwDone.Clear(); return; }
        foreach (var ws in _cfg.Workspaces.Where(w => w.Kind == "gitlab" && w.Favorites.Count > 0).ToList())
        {
            var gl = PipeGl(ws);
            var cache = WsCache.Load(ws.Id);
            if (gl == null || cache == null) continue;
            var favs = ws.Favorites.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var repos = cache.Projects.Where(p => favs.Contains(p.Path)).ToList();
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(repos.SelectMany(p => branches.Select(b => (p, b))).Select(async x =>
            {
                await gate.WaitAsync(_life.Token);
                try
                {
                    var key = $"{ws.Id}|{x.p.Id}|{x.b}";
                    if (hasWin) lock (_bwSeen) if (_bwDone.Contains(key)) return;
                    var list = await gl.GetPipelinesByRefAsync(x.p.Id, x.b, _life.Token);
                    var pl = list.FirstOrDefault();
                    if (pl == null) return;
                    bool first; long seen;
                    lock (_bwSeen)
                    {
                        first = !_bwSeen.TryGetValue(key, out seen);
                        if (!first && pl.Id <= seen) return;
                        _bwSeen[key] = pl.Id;
                    }
                    // Có khung giờ: pipeline tạo trong khung hôm nay là "thoả" → theo dõi tới khi xong rồi thôi quét repo này
                    var inThisWindow = hasWin && (pl.CreatedAt?.ToLocalTime() ?? DateTime.MinValue) >= winStart;
                    // lần đầu thấy repo này: pipeline đã xong từ trước thì chỉ ghi nhớ, không báo
                    if (first && UiPipeDone.Contains(pl.Status) && !inThisWindow) return;
                    if (inThisWindow) lock (_bwSeen) _bwDone.Add(key);
                    lock (_rounds)
                        if (RoundsOf(ws.Id).Any(r => r.Items.Any(i => i.ProjectId == x.p.Id && i.Pid == pl.Id))) return;
                    AddRound(ws, new PipeRound
                    {
                        Title = $"Watch · {x.b}",
                        Group = $"watch|{x.b}",
                        Items = new() { new PipeItem { ProjectId = x.p.Id, Path = x.p.Path, Kind = "run", Pid = pl.Id, Num = pl.Num, Ref = x.b, Status = pl.Status, Url = pl.WebUrl, Text = $"#{pl.Num} · {x.b}", Started = pl.StartedAt ?? pl.CreatedAt } },
                    });
                    Log($"[Pipeline] {x.p.Path}: pipeline #{pl.Num} mới trên {x.b} ({pl.Status}) – đã thêm vào panel.", LogKind.Info);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log($"[Pipeline] {x.p.Path}/{x.b}: {Describe(ex)}", LogKind.Warn); }
                finally { gate.Release(); }
            }));
        }
    }

    private static async Task UpdateItemAsync(GitLabClient gl, PipeItem it, CancellationToken ct)
    {
        GlPipeline? pl = null;
        string text;
        bool final;
        if (it.Kind == "run" && it.Pid is { } runId)
        {
            pl = await gl.GetPipelineAsync(it.ProjectId, runId, ct);
            text = $"#{pl.Num} · {pl.Ref}";
            final = UiPipeDone.Contains(pl.Status);
        }
        else
        {
            var iid = MrIid(it.MrUrl);
            if (iid == null) { it.Status = "none"; it.Text = "Unknown MR"; it.Final = true; return; }
            var mr = await gl.GetMrAsync(it.ProjectId, iid.Value, ct);
            if (mr.State == "merged")
            {
                it.Ref = mr.TargetBranch;
                var sha = mr.MergeCommitSha ?? mr.SquashCommitSha ?? mr.Sha;
                pl = await gl.FindMergePipelineAsync(it.ProjectId, sha, mr.TargetBranch, mr.MergedAt, ct);
                if (pl == null)
                {
                    it.Url = it.MrUrl; it.Jobs = null; it.Started = null; it.Duration = null;
                    if (DateTime.Now - (mr.MergedAt?.ToLocalTime() ?? it.Since) > NoPipeAfterMerge)
                    { it.Status = "none"; it.Text = $"Merged into {mr.TargetBranch}, no pipeline after merge"; it.Final = true; }
                    else { it.Status = "pending"; it.Text = $"Merged into {mr.TargetBranch}, waiting for pipeline…"; }
                    return;
                }
                pl = await gl.GetPipelineAsync(it.ProjectId, pl.Id, ct); // lấy đủ giờ chạy
                text = $"#{pl.Num} · {pl.Ref} (merged)";
                final = UiPipeDone.Contains(pl.Status);
            }
            else if (mr.State is "closed" or "locked") { it.Status = "none"; it.Text = $"MR {mr.State}"; it.Url = it.MrUrl; it.Final = true; return; }
            else
            {
                it.Ref ??= mr.SourceBranch;
                var hp = mr.HeadPipeline;
                if (hp == null)
                {
                    it.Status = "none"; it.Text = "MR has no pipeline"; it.Url = it.MrUrl;
                    it.Final = it.Outcome != nameof(MrOutcome.AutoMerge);
                    return;
                }
                pl = await gl.GetPipelineAsync(it.ProjectId, hp.Id, ct);
                // Chờ auto-merge: pipeline MR pass rồi còn pipeline trên branch đích sau khi merge
                final = UiPipeDone.Contains(pl.Status) && (it.Outcome != nameof(MrOutcome.AutoMerge) || pl.Status != "success");
                text = !final && pl.Status == "success" ? $"#{pl.Num} · MR passed, waiting auto-merge" : $"#{pl.Num} · MR";
            }
        }

        List<JsonObject>? jobs = null;
        DateTime? runStart = null;
        try
        {
            var rt = new List<GlJob>();
            var list = await gl.GetPipelineJobsAsync(it.ProjectId, pl.Id, ct, rt);
            jobs = JobsJson(list);
            runStart = RunStart(list, rt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* không đọc được job: vẫn hiện trạng thái pipeline */ }

        var effSt = EffectiveStatus(pl.Status, jobs);
        if (effSt == "canceled" && pl.Status != "canceled") final = true;   // kẹt canceling: coi như xong; "chờ runner" thì vẫn theo dõi
        if (it.Pid != pl.Id) { it.VerState = null; it.VerNow = null; it.VerSince = null; }   // pipeline khác (chạy lại): kiểm tra version lại từ đầu
        it.Num = pl.Num;
        it.Pid = pl.Id; it.Status = effSt; it.Url = pl.WebUrl; it.Text = text; it.Final = final;
        it.Checked = DateTime.Now;
        if (final && pl.Status == "failed") it.FailSince ??= DateTime.Now; else it.FailSince = null;
        it.Started = pl.StartedAt ?? pl.CreatedAt;
        it.Duration = pl.Duration ?? (pl.FinishedAt is { } fin && it.Started is { } st0 ? (fin - st0).TotalSeconds : null);
        // Pipeline cũ chạy lại job (vd retry update_chart sau 3 ngày): GitLab giữ giờ bắt đầu cũ → đếm từ lượt chạy lại
        if (runStart is { } rs && it.Started is { } ps && rs > ps)
        {
            it.Started = rs;
            if (pl.FinishedAt is { } fin2 && fin2 > rs) it.Duration = (fin2 - rs).TotalSeconds;
        }
        it.Done = UiPipeDone.Contains(effSt);
        it.Ref ??= pl.Ref;
        if (jobs != null) it.Jobs = jobs;
    }
}
