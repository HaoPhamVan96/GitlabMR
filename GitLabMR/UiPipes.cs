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
    }

    private const int MaxRounds = 12;
    private static readonly TimeSpan UiPipeEvery = TimeSpan.FromSeconds(5), UiPipeMax = TimeSpan.FromHours(3);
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
            foreach (var it in list.SelectMany(r => r.Items).Where(i => i.Status == "creating"))
            { it.Status = "error"; it.Text = "App đã tắt khi đang tạo pipeline – bấm Chạy lại"; it.Final = true; }
            return _rounds[wsId] = list;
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
            list.Insert(0, round);
            if (list.Count > MaxRounds) list.RemoveRange(MaxRounds, list.Count - MaxRounds);
        }
        SavePipes(ws.Id);
        SendPipes(ws.Id);
        StartPipeLoop();
        WakePipes(); // vòng theo dõi đang ngủ (không có pipeline nào chạy): gọi dậy ngay, không đợi tới 5 phút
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
    private void WatchUiPipelines(GitLabClient gl, List<(GlProject P, MrResult R)> items, string title)
    {
        var watch = items.Where(x => x.R.Url != null && x.R.Outcome is MrOutcome.Merged or MrOutcome.AutoMerge or MrOutcome.Created or MrOutcome.AlreadyOpen).ToList();
        if (watch.Count == 0) return;
        AddRound(_ws, new PipeRound
        {
            Title = title,
            Items = watch.Select(x => new PipeItem
            {
                ProjectId = x.P.Id, Path = x.P.PathWithNamespace, Kind = "mr", MrUrl = x.R.Url, Outcome = x.R.Outcome.ToString(),
                Status = "wait", Text = "Đang tìm pipeline…",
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
            Title = $"Chạy pipeline trên {refName}",
            Items = targets.Select(p => new PipeItem { ProjectId = p.Id, Path = p.PathWithNamespace, Kind = "run", Ref = refName, Status = "creating", Text = "Đang tạo pipeline…" }).ToList(),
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
                    lock (_rounds) { it.Status = "error"; it.Text = $"Không có branch {it.Ref}"; it.Final = true; }
                else
                {
                    var pl = await gl.CreatePipelineAsync(it.ProjectId, it.Ref!, _life.Token);
                    lock (_rounds) { it.Pid = pl.Id; it.Status = pl.Status; it.Url = pl.WebUrl; it.Text = $"Pipeline #{pl.Id} trên {pl.Ref}"; it.Since = DateTime.Now; it.Jobs = null; }
                    Log($"[{it.Path}] Pipeline #{pl.Id} trên {it.Ref} {pl.WebUrl}", LogKind.Success);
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

    /// <summary>Chạy lại: pipeline mới trên cùng branch.</summary>
    private void PipeRetry(JsonNode m)
    {
        if (FindItem(m) is not var (it, ws)) throw new GitLabException("Không còn dòng này – mở lại panel.");
        if (string.IsNullOrEmpty(it.Ref)) throw new GitLabException("Chưa biết branch của pipeline này – đợi tìm xong pipeline rồi chạy lại.");
        lock (_rounds) { it.Kind = "run"; it.Pid = null; it.Status = "creating"; it.Text = "Đang tạo pipeline…"; it.Final = false; it.Done = false; it.Url = null; it.Jobs = null; it.Started = null; it.Duration = null; }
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
                var busy = false;
                foreach (var ws in _cfg.Workspaces.Where(w => w.Kind == "gitlab").ToList())
                {
                    List<PipeItem> live;
                    lock (_rounds) live = RoundsOf(ws.Id).SelectMany(r => r.Items).Where(i => !i.Final && i.Status != "creating").ToList();
                    if (live.Count == 0) continue;
                    busy = true;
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
                                    it.Text = "Không đọc được pipeline: " + Describe(ex);
                                    // MR / pipeline không còn (404): dừng theo dõi dòng này
                                    if (ex is GitLabException { Status: System.Net.HttpStatusCode.NotFound }) { it.Status = "error"; it.Final = true; }
                                }
                            }
                            finally { gate.Release(); }
                            if (DateTime.Now - it.Since > UiPipeMax) lock (_rounds) it.Final = true;
                        }));
                    }
                    catch (OperationCanceledException) { return; }
                    SavePipes(ws.Id);
                    SendPipes(ws.Id);
                }
                try { await _pipeWake.WaitAsync(busy ? UiPipeEvery : TimeSpan.FromMinutes(5), _life.Token); }
                catch (OperationCanceledException) { return; }
            }
        });
    }

    private static async Task UpdateItemAsync(GitLabClient gl, PipeItem it, CancellationToken ct)
    {
        GlPipeline? pl = null;
        string text;
        bool final;
        if (it.Kind == "run" && it.Pid is { } runId)
        {
            pl = await gl.GetPipelineAsync(it.ProjectId, runId, ct);
            text = $"Pipeline #{pl.Id} trên {pl.Ref}";
            final = UiPipeDone.Contains(pl.Status);
        }
        else
        {
            var iid = MrIid(it.MrUrl);
            if (iid == null) { it.Status = "none"; it.Text = "Không rõ MR"; it.Final = true; return; }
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
                    { it.Status = "none"; it.Text = $"Đã merge vào {mr.TargetBranch}, không có pipeline nào chạy sau merge"; it.Final = true; }
                    else { it.Status = "pending"; it.Text = $"Đã merge vào {mr.TargetBranch}, chờ pipeline khởi chạy…"; }
                    return;
                }
                pl = await gl.GetPipelineAsync(it.ProjectId, pl.Id, ct); // lấy đủ giờ chạy
                text = $"Pipeline #{pl.Id} trên {pl.Ref} (sau merge)";
                final = UiPipeDone.Contains(pl.Status);
            }
            else if (mr.State is "closed" or "locked") { it.Status = "none"; it.Text = $"MR {mr.State}"; it.Url = it.MrUrl; it.Final = true; return; }
            else
            {
                it.Ref ??= mr.SourceBranch;
                var hp = mr.HeadPipeline;
                if (hp == null)
                {
                    it.Status = "none"; it.Text = "MR chưa có pipeline"; it.Url = it.MrUrl;
                    it.Final = it.Outcome != nameof(MrOutcome.AutoMerge);
                    return;
                }
                pl = await gl.GetPipelineAsync(it.ProjectId, hp.Id, ct);
                // Chờ auto-merge: pipeline MR pass rồi còn pipeline trên branch đích sau khi merge
                final = UiPipeDone.Contains(pl.Status) && (it.Outcome != nameof(MrOutcome.AutoMerge) || pl.Status != "success");
                text = !final && pl.Status == "success" ? $"Pipeline #{pl.Id} của MR pass, chờ auto-merge…" : $"Pipeline #{pl.Id} của MR";
            }
        }

        List<JsonObject>? jobs = null;
        try
        {
            var list = await gl.GetPipelineJobsAsync(it.ProjectId, pl.Id, ct);
            jobs = list.OrderBy(j => j.Id).Select(j => new JsonObject
            {
                ["s"] = j.Stage, ["n"] = j.Name, ["st"] = j.Status, ["d"] = j.Duration, ["af"] = j.AllowFailure, ["u"] = j.WebUrl,
            }).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* không đọc được job: vẫn hiện trạng thái pipeline */ }

        it.Pid = pl.Id; it.Status = pl.Status; it.Url = pl.WebUrl; it.Text = text; it.Final = final;
        it.Started = pl.StartedAt ?? pl.CreatedAt;
        it.Duration = pl.Duration ?? (pl.FinishedAt is { } fin && it.Started is { } st0 ? (fin - st0).TotalSeconds : null);
        it.Done = UiPipeDone.Contains(pl.Status);
        it.Ref ??= pl.Ref;
        if (jobs != null) it.Jobs = jobs;
    }
}
