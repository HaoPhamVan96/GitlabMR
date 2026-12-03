using System.Text.Json;
using System.Text.Json.Nodes;

namespace GitLabMR;

/// <summary>
/// Hẹn giờ merge: chụp lại lựa chọn trên form (repo, nguồn → đích, tuỳ chọn) rồi tự chạy đúng giờ.
/// Lưu %APPDATA%\GitLabMR\scheduled.json (restart / cập nhật app vẫn giữ). Chỉ cửa sổ giữ khoá Auto mới chạy lịch.
/// Trước khi merge kiểm tra lại từng repo: source có commit mới sau lúc hẹn thì bỏ qua repo đó.
/// </summary>
public sealed partial class AppHost
{
    public sealed class SchedProject
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string WebUrl { get; set; } = "";
        public string DefaultBranch { get; set; } = "";
        public string Head { get; set; } = "";   // commit của source lúc hẹn ("" = không đọc được, không kiểm tra)
    }

    public sealed class MergeSchedule
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string WsId { get; set; } = "";
        public DateTime At { get; set; }
        public string Source { get; set; } = "";
        public string Target { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public bool Merge { get; set; } = true;
        public bool AutoMerge { get; set; }
        public bool RemoveSource { get; set; }
        public bool Squash { get; set; }
        public bool Remind { get; set; } = true;
        public bool Reminded { get; set; }
        public List<SchedProject> Projects { get; set; } = new();
        /// <summary>wait | late (quá giờ lúc app tắt, chờ người dùng quyết) | running | done | cancelled</summary>
        public string Status { get; set; } = "wait";
        public string Text { get; set; } = "";
    }

    private const int SchedLateAutoMin = 10;   // trễ ≤ 10 phút (máy ngủ, app tắt ngắn) thì tự chạy
    private const int SchedRemindMin = 5;
    private readonly object _schedLock = new();
    private bool _schedLoop;
    private string _schedSent = "";

    private static string SchedFile => System.IO.Path.Combine(Platform.AppData, "GitLabMR", "scheduled.json");

    private static List<MergeSchedule> SchedLoad()
    {
        try { return File.Exists(SchedFile) ? JsonSerializer.Deserialize<List<MergeSchedule>>(File.ReadAllText(SchedFile)) ?? new() : new(); }
        catch { return new(); }
    }

    /// <summary>Đọc file → sửa → ghi lại, trong 1 khoá (cửa sổ khác thêm lịch cũng không mất).</summary>
    private void SchedMutate(Action<List<MergeSchedule>> edit)
    {
        lock (_schedLock)
        {
            var l = SchedLoad();
            edit(l);
            // lịch xong / huỷ giữ lại 1 ngày cho UI hiện kết quả
            l.RemoveAll(x => x.Status is "done" or "cancelled" && (DateTime.Now - x.At).TotalHours > 24);
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SchedFile)!);
                File.WriteAllText(SchedFile + ".tmp", JsonSerializer.Serialize(l));
                File.Move(SchedFile + ".tmp", SchedFile, true);
            }
            catch { /* không ghi được thì vẫn chạy bản trong bộ nhớ của lần gọi này */ }
        }
    }

    private void SendSched(bool force = false)
    {
        var items = SchedLoad().Where(x => x.Status != "cancelled").OrderBy(x => x.At).Select(x => new
        {
            id = x.Id, wsId = x.WsId, at = new DateTimeOffset(x.At).ToUnixTimeMilliseconds(), source = x.Source, target = x.Target,
            n = x.Projects.Count, status = x.Status, text = x.Text, paths = x.Projects.Select(p => p.Path),
        }).ToList();
        var json = JsonSerializer.Serialize(items);
        if (!force && json == _schedSent) return;
        _schedSent = json;
        Send(new { type = "sched", items });
    }

    // ---------------------------------------------------------------- từ UI
    private async Task SchedAddAsync(JsonNode m)
    {
        var ws = _ws;
        if (ws.Kind != "gitlab") throw new GitLabException("Hẹn giờ merge chỉ dùng cho tab GitLab.");
        var st = St;
        if (!st.IsConnected) throw new GitLabException("Kết nối trước đã.");
        var gl = Api(ws, st) as GitLabClient ?? throw new GitLabException("Hẹn giờ merge chỉ dùng cho tab GitLab.");
        var source = Str(m, "source"); var target = Str(m, "target");
        if (source.Length == 0 || target.Length == 0) throw new GitLabException("Nhập branch nguồn và branch đích.");
        if (source == target) throw new GitLabException("Branch nguồn và đích phải khác nhau.");
        var at = DateTimeOffset.FromUnixTimeMilliseconds((long?)m["at"] ?? 0).LocalDateTime;
        if (at <= DateTime.Now.AddSeconds(30)) throw new GitLabException("Giờ hẹn đã qua, chọn lại.");
        var targets = Ids(m).Where(st.Projects.ContainsKey).Select(id => st.Projects[id]).ToList();
        if (targets.Count == 0) throw new GitLabException("Chưa chọn project nào.");

        // chụp commit đầu của source để lúc merge biết có ai đẩy thêm không
        using var gate = new SemaphoreSlim(5);
        var projects = await Task.WhenAll(targets.Select(async p =>
        {
            await gate.WaitAsync(_life.Token);
            try
            {
                string head = "";
                try { head = (await gl.GetCommitAsync(p.Id, source, _life.Token)).Id; } catch { /* branch chưa có / lỗi mạng: bỏ qua kiểm tra */ }
                return new SchedProject { Id = p.Id, Name = p.Name, Path = p.PathWithNamespace, WebUrl = p.WebUrl, DefaultBranch = p.DefaultBranch, Head = head };
            }
            finally { gate.Release(); }
        }));

        _cfg.RememberBranch(target); _cfg.RememberBranch(source); TrySave();
        var job = new MergeSchedule
        {
            WsId = ws.Id, At = at, Source = source, Target = target,
            Title = Str(m, "title").Length > 0 ? Str(m, "title") : "Merge branch '{source}' into '{target}'",
            Description = (string?)m["description"] ?? "",
            Merge = true, AutoMerge = Bool(m, "autoMerge"), RemoveSource = Bool(m, "removeSource"), Squash = Bool(m, "squash"),
            Remind = m["remind"] == null || Bool(m, "remind"), Projects = projects.ToList(),
        };
        SchedMutate(l => l.Add(job));
        Log($"── [{ws.Name}] Hẹn merge {at:dd/MM HH:mm}: {source} → {target} · {projects.Length} project", LogKind.Info);
        Send(new { type = "toast", text = $"Đã hẹn merge lúc {at:HH:mm}" });
        SendSched(true);
        StartSchedLoop();
    }

    private void SchedCancel(JsonNode m)
    {
        var id = Str(m, "id");
        SchedMutate(l => { if (l.FirstOrDefault(x => x.Id == id && x.Status is "wait" or "late") is { } j) { j.Status = "cancelled"; } });
        Log("Đã huỷ lịch merge", LogKind.Info);
        SendSched(true);
    }

    // ---------------------------------------------------------------- vòng chạy lịch
    private void StartSchedLoop()
    {
        if (_schedLoop) return;
        _schedLoop = true;
        _ = Task.Run(async () =>
        {
            while (!_life.IsCancellationRequested)
            {
                try { await SchedTickAsync(); } catch (Exception ex) { Log($"[Hẹn giờ] {Describe(ex)}", LogKind.Warn); }
                try { await Task.Delay(TimeSpan.FromSeconds(10), _life.Token); } catch { break; }
            }
            _schedLoop = false;
        });
    }

    private async Task SchedTickAsync()
    {
        var list = SchedLoad();
        if (list.Any(x => x.Status is "wait" or "late") && AutoOwner())
        {
            var now = DateTime.Now;
            foreach (var j in list.Where(x => x.Status == "wait").ToList())
            {
                if (j.At <= now)
                {
                    if ((now - j.At).TotalMinutes <= SchedLateAutoMin) { _ = Task.Run(() => RunScheduleAsync(j.Id)); continue; }
                    SchedMutate(l => { if (l.FirstOrDefault(x => x.Id == j.Id) is { Status: "wait" } x) { x.Status = "late"; x.Text = "Đã quá giờ hẹn lúc app tắt"; } });
                    Send(new { type = "toast", text = $"Lịch merge {j.At:HH:mm} đã quá giờ – mở danh sách Đã hẹn để chọn", err = true });
                    var lws = _cfg.Workspaces.FirstOrDefault(w => w.Id == j.WsId);
                    var lgw = lws == null ? null : ZaloWsFor(lws);
                    if (lgw != null)
                        await ChannelsAsync(lgw, $"Lịch merge {j.At:HH:mm} bị lỡ", $"{j.Source} → {j.Target} · {j.Projects.Count} repo\nApp tắt lúc đến giờ. Mở app: Merge luôn hoặc Huỷ.", null, true, "⚠️");
                }
                else if (j.Remind && !j.Reminded && (j.At - now).TotalMinutes <= SchedRemindMin)
                {
                    SchedMutate(l => { if (l.FirstOrDefault(x => x.Id == j.Id) is { } x) x.Reminded = true; });
                    var ws = _cfg.Workspaces.FirstOrDefault(w => w.Id == j.WsId);
                    var gw = ws == null ? null : ZaloWsFor(ws);
                    if (gw != null)
                        await ChannelsAsync(gw, $"Sắp merge lúc {j.At:HH:mm}", $"{j.Source} → {j.Target} · {j.Projects.Count} repo\nHuỷ trong app nếu chưa muốn merge.", null, false, "⏳");
                }
            }
        }
        SendSched();
    }

    /// <summary>Workspace Gerrit có Auto + Zalo trỏ về workspace GitLab này (nơi lưu token / người nhận Zalo).</summary>
    private Workspace? ZaloWsFor(Workspace gitlab) =>
        _cfg.Workspaces.FirstOrDefault(w => w.Kind == "gerrit" && w.Auto?.GitLabWs == gitlab.Id && w.Auto.ZaloToken != null);

    /// <summary>Chạy lịch ngay (đến giờ, hoặc nút "Chạy ngay" / "Merge luôn").</summary>
    private async Task RunScheduleAsync(string id)
    {
        MergeSchedule? j = null;
        SchedMutate(l =>
        {
            j = l.FirstOrDefault(x => x.Id == id && x.Status is "wait" or "late");
            if (j != null) { j.Status = "running"; j.Text = "Đang merge…"; }
        });
        if (j == null) return;
        SendSched(true);
        var ws = _cfg.Workspaces.FirstOrDefault(w => w.Id == j.WsId && w.Kind == "gitlab");
        try
        {
            var gl = ws == null ? null : PipeGl(ws);
            if (ws == null || gl == null) throw new GitLabException("Workspace GitLab không còn hoặc chưa có token.");
            var opts = new MrOptions(j.Source, j.Target, j.Title, j.Description, j.Merge, j.AutoMerge, j.RemoveSource, j.Squash);
            Log($"── [{ws.Name}] Merge theo lịch {j.At:HH:mm}: {j.Source} → {j.Target} · {j.Projects.Count} project", LogKind.Info);
            using var gate = new SemaphoreSlim(MaxParallel);
            var results = await Task.WhenAll(j.Projects.Select(async sp =>
            {
                var p = new GlProject { Id = sp.Id, Name = sp.Name, PathWithNamespace = sp.Path, WebUrl = sp.WebUrl, DefaultBranch = sp.DefaultBranch };
                void PLog(string msg, LogKind k) => Log($"[{sp.Path}] {msg}", k);
                await gate.WaitAsync(_life.Token);
                try
                {
                    if (sp.Head.Length > 0)
                    {
                        string now = "";
                        try { now = (await gl.GetCommitAsync(sp.Id, j.Source, _life.Token)).Id; } catch { /* không đọc được: cứ merge */ }
                        if (now.Length > 0 && now != sp.Head)
                        {
                            PLog("Source có commit mới sau lúc hẹn – bỏ qua, merge tay sau khi kiểm tra.", LogKind.Warn);
                            return (P: p, R: new MrResult(MrOutcome.NotMerged, "Source có commit mới sau lúc hẹn – bỏ qua"), Skipped: true);
                        }
                    }
                    var r = await MrWorkflow.RunAsync(gl, p, opts, PLog, _life.Token);
                    return (P: p, R: r, Skipped: false);
                }
                catch (Exception ex)
                {
                    PLog(Describe(ex), LogKind.Error);
                    return (P: p, R: new MrResult(MrOutcome.Failed, Describe(ex)), Skipped: false);
                }
                finally { gate.Release(); }
            }));

            WatchUiPipelines(gl, results.Select(x => (x.P, x.R)).ToList(), $"Merge {j.Source} → {j.Target} (hẹn {j.At:HH:mm})", ws);
            var merged = results.Count(x => x.R.Outcome is MrOutcome.Merged or MrOutcome.AutoMerge or MrOutcome.Created);
            var skipped = results.Count(x => x.Skipped);
            var bad = results.Where(x => !x.Skipped && x.R.Outcome is MrOutcome.Failed or MrOutcome.NotMerged or MrOutcome.MissingBranch).ToList();
            var summary = $"Merge {merged}/{results.Length}" + (skipped > 0 ? $" · bỏ qua {skipped} (có commit mới)" : "") + (bad.Count > 0 ? $" · lỗi {bad.Count}" : "");
            var lines = string.Join("\n", results.Where(x => x.Skipped || bad.Contains(x)).Select(x => $"• {x.P.PathWithNamespace}: {x.R.Message}"));
            SchedMutate(l => { if (l.FirstOrDefault(x => x.Id == id) is { } x) { x.Status = "done"; x.Text = summary; } });
            Log($"── Xong lịch merge: {summary}", skipped + bad.Count > 0 ? LogKind.Warn : LogKind.Success);
            var gw = ZaloWsFor(ws);
            if (gw != null)
                await ChannelsAsync(gw, $"Merge theo lịch {j.At:HH:mm}", $"{j.Source} → {j.Target}: {summary}" + (lines.Length > 0 ? "\n" + lines : ""), null, skipped + bad.Count > 0);
            Send(new { type = "toast", text = $"Lịch merge {j.At:HH:mm}: {summary}", err = skipped + bad.Count > 0 });
        }
        catch (Exception ex)
        {
            var text = ex is OperationCanceledException ? "App đóng giữa chừng" : Describe(ex);
            SchedMutate(l => { if (l.FirstOrDefault(x => x.Id == id) is { } x) { x.Status = "done"; x.Text = "Lỗi: " + text; } });
            Log($"Lịch merge lỗi: {text}", LogKind.Error);
            if (ws != null && ZaloWsFor(ws) is { } gw2) await ChannelsAsync(gw2, "Merge theo lịch lỗi", text, null, true);
        }
        SendSched(true);
    }
}
