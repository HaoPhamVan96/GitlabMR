namespace GitLabMR;

/// <summary>
/// Sau khi Tạo MR / Tạo &amp; merge / Chạy pipeline trên form: theo dõi pipeline của từng repo và gửi trạng thái
/// lên UI (chip nhỏ cạnh kết quả mỗi dòng), cập nhật mỗi ~8 giây tới khi pipeline xong.
///  - Pipeline vừa chạy (nút Pipeline): đọc đúng pipeline đó.
///  - MR đã merge: pipeline trên branch đích theo commit merge.
///  - MR chưa merge (mới tạo / đang chờ auto-merge): pipeline của MR (head_pipeline).
/// Lượt chạy mới, đổi workspace hoặc đóng app thì dừng theo dõi lượt cũ.
/// </summary>
public sealed partial class AppHost
{
    private CancellationTokenSource? _uiPipes;
    private static readonly TimeSpan UiPipeEvery = TimeSpan.FromSeconds(8), UiPipeMax = TimeSpan.FromHours(3);
    private static readonly HashSet<string> UiPipeDone = new() { "success", "failed", "canceled", "skipped" };

    private void StopUiPipelines()
    {
        _uiPipes?.Cancel();
        _uiPipes = null;
    }

    private void WatchUiPipelines(GitLabClient gl, List<(GlProject P, MrResult R)> items)
    {
        StopUiPipelines();
        var watch = items.Where(x => x.R.Url != null && x.R.Outcome is MrOutcome.Merged or MrOutcome.AutoMerge or MrOutcome.Created
                                     or MrOutcome.AlreadyOpen or MrOutcome.PipelineCreated).ToList();
        if (watch.Count == 0) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _uiPipes = cts;
        var wsId = _ws.Id;
        var ct = cts.Token;
        foreach (var (p, _) in watch) Send(new { type = "pipe", wsId, id = p.Id, status = "wait", text = "Đang tìm pipeline…" });

        _ = Task.Run(async () =>
        {
            var started = DateTime.Now;
            var left = watch.ToList();
            while (left.Count > 0 && !ct.IsCancellationRequested)
            {
                foreach (var it in left.ToList())
                {
                    try
                    {
                        var (status, url, text, final, pid) = await UiPipeStateAsync(gl, it.P, it.R, ct);
                        object? jobs = null;
                        if (pid is { } plId)
                        {
                            // Job theo stage (stage xếp theo thứ tự job được tạo = thứ tự stage trong .gitlab-ci.yml)
                            try
                            {
                                var list = await gl.GetPipelineJobsAsync(it.P.Id, plId, ct);
                                jobs = list.OrderBy(j => j.Id).Select(j => new { s = j.Stage, n = j.Name, st = j.Status, d = j.Duration, af = j.AllowFailure, u = j.WebUrl }).ToList();
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException) { /* không đọc được job: vẫn hiện trạng thái pipeline */ }
                        }
                        Send(new { type = "pipe", wsId, id = it.P.Id, status, url, text, pid, jobs });
                        if (final) left.Remove(it);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) { Send(new { type = "pipe", wsId, id = it.P.Id, status = "error", text = "Không đọc được pipeline: " + Describe(ex) }); }
                }
                if (DateTime.Now - started > UiPipeMax) break;
                try { await Task.Delay(UiPipeEvery, ct); } catch (OperationCanceledException) { return; }
            }
        });
    }

    /// <summary>(trạng thái, link, mô tả, đã xong chưa, id pipeline nếu có).</summary>
    private static async Task<(string Status, string? Url, string Text, bool Final, long? Pid)> UiPipeStateAsync(
        GitLabClient gl, GlProject p, MrResult r, CancellationToken ct)
    {
        if (r.Outcome == MrOutcome.PipelineCreated)
        {
            var i = r.Url!.LastIndexOf("/pipelines/", StringComparison.Ordinal);
            if (i < 0 || !long.TryParse(r.Url[(i + 11)..].Split('/', '?', '#')[0], out var pid)) return ("none", null, "Không rõ pipeline", true, null);
            var pl = await gl.GetPipelineAsync(p.Id, pid, ct);
            return (pl.Status, pl.WebUrl, $"Pipeline #{pl.Id} trên {pl.Ref}: {pl.Status}", UiPipeDone.Contains(pl.Status), pl.Id);
        }

        var iid = MrIid(r.Url);
        if (iid == null) return ("none", null, "Không rõ MR", true, null);
        var mr = await gl.GetMrAsync(p.Id, iid.Value, ct);
        if (mr.State == "merged")
        {
            var sha = mr.MergeCommitSha ?? mr.SquashCommitSha ?? mr.Sha;
            var pl = sha == null ? null : (await gl.GetPipelinesAsync(p.Id, sha, ct)).FirstOrDefault();
            if (pl == null) return ("pending", r.Url, $"Đã merge vào {mr.TargetBranch}, chờ pipeline khởi chạy…", false, null);
            return (pl.Status, pl.WebUrl, $"Pipeline #{pl.Id} trên {pl.Ref} (sau merge): {pl.Status}", UiPipeDone.Contains(pl.Status), pl.Id);
        }
        if (mr.State is "closed" or "locked") return ("none", r.Url, $"MR {mr.State}", true, null);
        var hp = mr.HeadPipeline;
        if (hp == null) return ("none", r.Url, "MR chưa có pipeline", r.Outcome is MrOutcome.Created or MrOutcome.AlreadyOpen, null);
        // MR chưa merge: pipeline của MR xong là dừng, trừ khi đang chờ auto-merge (merge xong còn pipeline trên branch đích)
        var final = UiPipeDone.Contains(hp.Status) && (r.Outcome != MrOutcome.AutoMerge || hp.Status != "success");
        return (hp.Status, hp.WebUrl, $"Pipeline #{hp.Id} của MR: {hp.Status}", final, hp.Id);
    }
}
