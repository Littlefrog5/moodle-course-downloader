using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.Agent;

internal sealed partial class AgentService
{
    // Jobs belong to this stdio connection only. No daemon or persisted background tasks.
    private const int MaxActiveJobs = 2, MaxRememberedJobs = 48;
    private readonly object _jobsGate = new();
    private readonly Dictionary<Guid, DownloadJob> _jobs = new();
    private bool _stopping;

    internal object StartDownload(long courseId, string[] materialIds, string mode)
    {
        VerifySelection(courseId, materialIds);
        if (mode is not ("missing" or "new_copy"))
            throw Problem("invalid_arguments", "mode 只接受 missing 或 new_copy。");
        var account = RequireAccount();
        lock (_jobsGate)
        {
            PruneJobs();
            if (_stopping || _jobs.Values.Count(job => !job.Work.IsCompleted) >= MaxActiveJobs)
                throw Problem("job_queue_full", "已有下载正在处理；请等待已有任务完成后重试。");
            var job = new DownloadJob(account, courseId, materialIds.ToArray(), mode == "new_copy");
            _jobs.Add(job.Id, job);
            job.Work = Task.Run(() => RunJobAsync(job));
            return new { job_id = job.Id, status = "queued", mode };
        }
    }

    internal object ReadJob(string jobId, bool cancel)
    {
        if (!Guid.TryParseExact(jobId, "D", out var id))
            throw Problem("invalid_arguments", "请提供 download_materials 返回的 job_id。");
        lock (_jobsGate)
        {
            PruneJobs();
            if (!_jobs.TryGetValue(id, out var job))
                throw Problem("job_not_found", "本次连接没有该任务，或任务记录已过期；请先查询文件现状，不要盲目重试。");
            RequireCurrent(job.Account);
            if (cancel && !job.Terminal && !job.Cancellation.IsCancellationRequested)
                job.Cancellation.Cancel();
            return new { job_id = job.Id, course_id = job.CourseId, status = job.Status, error = job.Error,
                message = job.Message, cancel_requested = job.Cancellation.IsCancellationRequested, items = job.Items };
        }
    }

    internal async Task StopJobsAsync()
    {
        DownloadJob[] jobs;
        lock (_jobsGate)
        {
            _stopping = true;
            jobs = _jobs.Values.ToArray();
            foreach (var job in jobs.Where(job => !job.Work.IsCompleted)) job.Cancellation.Cancel();
        }
        await Task.WhenAll(jobs.Select(job => job.Work)).ConfigureAwait(false);
        lock (_jobsGate)
        {
            foreach (var job in jobs) job.Cancellation.Dispose();
            _jobs.Clear();
        }
    }

    private void PruneJobs()
    {
        foreach (var job in _jobs.Values.Where(job => job.Work.IsCompleted &&
                     job.FinishedAt < DateTimeOffset.UtcNow.AddHours(-1)).ToArray()) Remove(job);
        if (_jobs.Count < MaxRememberedJobs) return;
        foreach (var job in _jobs.Values.Where(job => job.Work.IsCompleted).OrderBy(job => job.FinishedAt)
                     .Take(_jobs.Count - MaxRememberedJobs + 1).ToArray()) Remove(job);

        void Remove(DownloadJob job)
        {
            _jobs.Remove(job.Id);
            job.Cancellation.Dispose();
        }
    }

    private async Task RunJobAsync(DownloadJob job)
    {
        var token = job.Cancellation.Token;
        var items = job.MaterialIds.ToDictionary(id => id, id => new JobItem(id, "queued"), StringComparer.Ordinal);
        try
        {
            lock (_jobsGate) job.Status = "running";
            token.ThrowIfCancellationRequested();
            var inspection = await InspectAsync(job.Account, job.CourseId, job.MaterialIds, token).ConfigureAwait(false);
            var selection = new List<BatchDownloadSelection>();
            var plans = new Dictionary<int, CourseLibraryTransferPlan>();
            foreach (string id in job.MaterialIds)
            {
                token.ThrowIfCancellationRequested();
                var file = inspection.Files[id];
                var state = inspection.States[id];
                var status = ItemStatus(state);
                var versionStatus = inspection.Versions[id].Status;
                var plan = versionStatus == ProbeStatus.PermissionDenied ? null : state.PlanAgentDownload(job.NewCopy);
                if (plan is null)
                {
                    if (versionStatus == ProbeStatus.PermissionDenied) status = "permission_denied";
                    items[id] = new(id, status, state.Status == CourseLibraryFileStatus.Missing ? null : state.Path);
                    continue;
                }
                var definition = inspection.Snapshot.FindCategory(job.CourseId, state.CategoryId)!;
                bool builtIn = Enum.TryParse(state.CategoryId, out CourseMaterialCategory category) && category.ToString() == state.CategoryId;
                selection.Add(new(file.Id, builtIn ? category : CourseMaterialCategory.Others, !builtIn)
                {
                    CustomCategoryName = builtIn ? null : definition.Name,
                    PrefixDownloadWeek = inspection.Snapshot.GetCourse(job.CourseId).PrefixDownloadWeek
                });
                plans.Add(file.Id, plan);
                items[id] = new(id, "pending");
            }
            lock (_jobsGate) job.Items = job.MaterialIds.Select(id => items[id]).ToArray();

            BatchDownloadSummary? summary = null;
            if (selection.Count > 0)
            {
                RequireCurrent(job.Account);
                inspection.Batch.ConfirmLibrary(selection, plans.Values.First().Directory, plans, inspection.Library, inspection.Snapshot);
                summary = await inspection.Batch.RunAsync(inspection.Cookies, cancellationToken: token).ConfigureAwait(false);
                foreach (var item in summary.Items)
                {
                    string status = item.Error is { } error ? JsonNamingPolicy.SnakeCaseLower.ConvertName(error.ToString()) :
                        item.Unchanged ? "current" : item.Path is not null ? "saved" :
                        summary.Cancelled ? "cancelled" : summary.NeedsLogin ? "login_required" : "read_failed";
                    items[item.Key] = new(item.Key, status, item.Path);
                }
            }
            var result = job.MaterialIds.Select(id => items[id]).ToArray();
            if (summary?.Cancelled == true || token.IsCancellationRequested)
            {
                Finish("cancelled", null, null, cancelPending: true);
                return;
            }
            int fulfilled = result.Count(item => item.status is "saved" or "current");
            var blocked = result.FirstOrDefault(item => IsBlocked(item.status));
            if (blocked is not null)
                Finish(fulfilled > 0 ? "partial" : "failed", blocked.status, JobMessage(blocked.status));
            else
                Finish(result.Any(item => item.status == "saved") && fulfilled < result.Length ? "partial" : "completed");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Finish("cancelled", null, null, cancelPending: true); }
        catch (AgentError error) { Finish("failed", error.Code, error.Message); }
        catch (Exception) { Finish("failed", "internal_error", "未能完成下载；请查明当前文件状态后重试。"); }

        void Finish(string status, string? error = null, string? message = null, bool cancelPending = false)
        {
            lock (_jobsGate)
            {
                job.Status = status;
                job.Error = error;
                job.Message = message;
                job.Items = job.MaterialIds.Select(id => items[id] is { status: "queued" or "pending" } item
                    ? item with { status = cancelPending ? "cancelled" : error ?? "read_failed" }
                    : items[id]).ToArray();
                job.FinishedAt = DateTimeOffset.UtcNow;
            }
        }
    }

    private static bool IsBlocked(string status) => status is "no_destination" or "local_conflict" or "conflict" or "ambiguous" or
        "unavailable" or "login_required" or "remote_changed" or "permission_denied" or "read_failed" or
        "unexpected_response" or "save_failed" or "library_record_failed";

    private static string JobMessage(string status) => status switch
    {
        "no_destination" => "请先在桌面端为该课程或分类设置下载位置。",
        "login_required" => LoginRequired().Message,
        "local_conflict" or "conflict" or "ambiguous" => "课件库、目标或原件发生冲突；没有覆盖文件，请重新核对。",
        "remote_changed" => "下载期间 Moodle 元数据已变化或无法再核验，本次没有提交该文件。",
        "library_record_failed" => "文件已写入显示的路径，但未能登记到课件库；请在桌面端检查后重试。",
        _ => "至少一个文件不能完成；请查看逐项结果。"
    };

    private sealed record JobItem(string material_id, string status, string? path = null);

    private sealed class DownloadJob(SavedMoodleAccount account, long courseId, string[] materialIds, bool newCopy)
    {
        internal SavedMoodleAccount Account { get; } = account;
        internal Guid Id { get; } = Guid.NewGuid();
        internal long CourseId { get; } = courseId;
        internal string[] MaterialIds { get; } = materialIds;
        internal bool NewCopy { get; } = newCopy;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Work { get; set; } = Task.CompletedTask;
        internal string Status { get; set; } = "queued";
        internal string? Error { get; set; }
        internal string? Message { get; set; }
        internal bool Terminal => FinishedAt is not null;
        internal DateTimeOffset? FinishedAt { get; set; }
        internal JobItem[] Items { get; set; } = materialIds.Select(id => new JobItem(id, "queued")).ToArray();
    }
}
