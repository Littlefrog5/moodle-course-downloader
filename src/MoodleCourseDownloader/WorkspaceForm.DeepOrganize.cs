using System.Runtime.InteropServices;
using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private readonly DeepOrganizeRegistry _deepRegistry;
    private readonly TimeProvider _deepClock;
    private readonly Func<string?> _deepResultPicker;
    private readonly Action<string> _deepClipboard;
    private readonly Func<int, int, bool> _confirmDeepRead;
    private readonly Action? _deepBeforeReceipt;
    private readonly System.Windows.Forms.Timer _deepTimer;
    private Dictionary<string, DeepOrganizeMark> _deepManualNotes = new(StringComparer.Ordinal);
    private DeepOrganizeScope? _deepMarksScope;
    private readonly Dictionary<Guid, HashSet<string>> _deepConflicts = [];
    private DeepOrganizeScope _deepTemporaryScope = NewTemporaryDeepScope();
    private DeepOrganizeScope? _deepReadScope;
    private DeepIndex _deepIndex = new(true, [], []);
    private Guid _deepTask;
    private long _deepGeneration;
    private long _deepMutation;
    private bool _deepVisible;
    private bool _deepPolling;
    private bool _deepBusy;

    private sealed record DeepIndex(bool Available, IReadOnlyList<DeepOrganizeJob> Jobs, Dictionary<Guid, string> Issues);
    private sealed record DeepCandidate(string Key, string FileName, string Section, string CategoryId, string ReasonCode,
        string? Note, bool CanRequestAttachment);

    private DeepOrganizeScope? DeepScope => !_accountsRead ? null : CatalogAccount is { } account
        ? new(account.Id, account.Revision, true) : _sessionReady || _courseReviewCache is not null ? _deepTemporaryScope : null;

    private static DeepOrganizeScope NewTemporaryDeepScope() => new(Guid.NewGuid(), Guid.NewGuid(), false);

    private void ResetDeepIdentity()
    {
        _deepRegistry.ForgetTemporary(_deepTemporaryScope);
        _deepTemporaryScope = NewTemporaryDeepScope();
        _deepReadScope = null;
        _deepIndex = new(true, [], []);
        _deepTask = default;
        _deepPromptCache = null;
        _deepManualNotes.Clear();
        _deepMarksScope = null;
        _deepConflicts.Clear();
        _deepVisible = false;
        _deepBusy = false;
        ++_deepGeneration;
        ++_deepMutation;
    }

    private bool CurrentDeep(DeepOrganizeScope scope, CancellationToken token) => Current(token) && DeepScope == scope;

    private async Task RefreshDeepIndexAsync(bool force = false)
    {
        if (_closing || !_pageReady || _deepPolling || _deepBusy || DeepScope is not { } scope ||
            (!force && !_deepVisible && _deepReadScope == scope && _deepIndex.Available && !_deepIndex.Jobs.Any(job => job.WaitsForAgent))) return;
        var token = _identity.Token;
        long mutation = _deepMutation;
        _deepPolling = true;
        try
        {
            var snapshot = await Task.Run(() => ReadDeepIndex(scope, token), token);
            if (!CurrentDeep(scope, token) || mutation != _deepMutation) return;
            _deepIndex = snapshot.Available || _deepReadScope != scope ? snapshot : _deepIndex with { Available = false };
            _deepReadScope = scope;
            PublishDeepState();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { _deepPolling = false; }
    }

    private DeepIndex ReadDeepIndex(DeepOrganizeScope scope, CancellationToken token)
    {
        if (!_deepRegistry.TryReadJobs(scope, out var jobs)) return new(false, [], []);
        var issues = new Dictionary<Guid, string>();
        var published = new List<DeepOrganizeJob>(jobs.Count);
        DateTimeOffset now = _deepClock.GetUtcNow();
        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            var poll = DeepOrganizeProgress.Poll(job, _deepRegistry.JobDirectory(job.Manifest.TaskId), now);
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(job, poll.Job))
            {
                if (poll.Issue is not null) issues[job.Manifest.TaskId] = poll.Issue;
                published.Add(job);
            }
            else if (_deepRegistry.TryUpdate(job, poll.Job)) published.Add(poll.Job);
            else
            {
                issues[job.Manifest.TaskId] = "deep.notice.registry";
                published.Add(job);
            }
        }
        return new(true, published.OrderByDescending(job => job.IsOpen).ThenByDescending(job => job.CreatedAt).ToArray(), issues);
    }

    private void PublishDeepState()
    {
        var scope = DeepScope;
        var jobs = scope == _deepReadScope ? _deepIndex.Jobs : [];
        Send("deepActivity", new { identityGeneration = _deepGeneration, active = jobs.Any(job => job.IsOpen) });
        if (!_deepVisible) return;

        LoadDeepMarks();
        var review = _review;
        var library = _library.Capture();
        var files = (review?.Preview?.Files ?? []).ToLookup(file => file.CourseId);
        var provisional = (review?.Preview?.ProvisionalFiles ?? []).ToLookup(file => file.CourseId);
        var courses = (review?.Courses ?? []).Select(course => new
        {
            course.Id, course.Name,
            available = review?.Preview is not null && (_courseReviewCache?.FindDirectory(course.Id) is not null ||
                files.Contains(course.Id) || provisional.Contains(course.Id)),
            needsLoad = review?.NeedsRefresh == true || _catalogReviewChanges.Contains(course.Id) || provisional.Contains(course.Id) ||
                review is { Semester: null } && (review.Error is not null || review.Preview?.Failures.Count > 0),
            missing = provisional[course.Id].Count(),
            openTask = jobs.Any(job => job.CourseId == course.Id && job.IsOpen),
            candidates = files[course.Id].Select(file => DeepCandidateFor(file, library)).OfType<DeepCandidate>().ToArray()
        }).ToArray();
        var selected = jobs.FirstOrDefault(job => job.Manifest.TaskId == _deepTask) ?? jobs.FirstOrDefault();
        _deepTask = selected?.Manifest.TaskId ?? Guid.Empty;
        Send("deepList", new
        {
            identityGeneration = _deepGeneration, reviewId = review?.Id ?? 0, revision = review?.Revision ?? 0,
            courses, hasIdentity = scope is not null, persistent = scope?.Persistent == true,
            scanning = review?.ScanCancellation is not null, preparing = _deepBusy,
            canCreate = scope is not null && scope == _deepReadScope && _deepIndex.Available && review is not null && DeepReviewReady(review),
            registryUnavailable = scope == _deepReadScope && !_deepIndex.Available,
            maxItems = DeepOrganizeProtocol.MaxItems, taskId = selected?.Manifest.TaskId,
            jobs = jobs.Select(job => new
            {
                taskId = job.Manifest.TaskId, course = job.Manifest.CourseName,
                phase = DeepDisplayPhase(job), count = job.Manifest.Items.Length
            }).ToArray()
        });
        PublishDeepDetail(selected);
    }

    private static string DeepDisplayPhase(DeepOrganizeJob job) => job.ApplyIntent is null ? job.Phase.ToString()
        : job.Phase == DeepOrganizeTaskPhase.Closed ? "UncertainClosed" : "Uncertain";

    private DeepCandidate? DeepCandidateFor(BatchDownloadPreviewItem file, CourseLibrarySnapshot library)
    {
        if (!DeepOrganizeSources.IsEligible(file)) return null;
        string? note = DeepMarkNote(file);
        bool manual = note is not null;
        if (!manual && !DeepOrganizeSources.IsAutomatic(file, library)) return null;
        return new(file.SelectionKey, file.FileName, file.Section,
            library.CategoryId(file.SelectionKey, file.CourseId, file.Assessment.Classification.Category),
            manual ? "manual" : DeepOrganizeSources.AutomaticReason(file)!, note,
            CoursePreviewApplication.ExtensionFor(file.FileName) is not null);
    }

    private void PublishDeepDetail(DeepOrganizeJob? job)
    {
        if (job is null || !_deepVisible) return;
        var manifest = job.Manifest;
        var decisions = (job.Result?.Items ?? []).ToLookup(item => item.ItemId, StringComparer.Ordinal);
        var conflictIds = _deepConflicts.GetValueOrDefault(manifest.TaskId);
        var applied = job.AppliedItemIds.ToHashSet(StringComparer.Ordinal);
        var uncertain = job.ApplyIntent?.ItemIds.ToHashSet(StringComparer.Ordinal);
        var library = _library.Capture();
        var files = (_review?.Preview?.Files ?? []).Where(file => file.CourseId == job.CourseId)
            .ToLookup(file => file.SelectionKey, StringComparer.Ordinal);
        var rows = manifest.Items.Select(item =>
        {
            var decision = decisions[item.ItemId].FirstOrDefault();
            var source = job.Sources[item.ItemId];
            string current = files[source.Key].Take(2).ToArray() is [var file]
                ? library.CategoryId(source.Key, job.CourseId, file.Assessment.Classification.Category)
                : library.Overrides.GetValueOrDefault(source.Key) ?? item.CurrentCategoryId;
            return new
            {
                item.ItemId, item.FileName, item.SectionName, item.ReasonCode, item.Attachment,
                retryKey = job.Phase == DeepOrganizeTaskPhase.Failed ? source.Key : null,
                attachmentIssue = job.AttachmentIssues.GetValueOrDefault(item.ItemId),
                currentCategoryId = current, decision = decision?.Decision, categoryId = decision?.CategoryId,
                reason = decision?.Reason, evidence = decision?.Evidence,
                evidenceCheck = job.EvidenceChecks?.GetValueOrDefault(item.ItemId),
                applied = applied.Contains(item.ItemId), conflict = conflictIds?.Contains(item.ItemId) == true,
                uncertain = uncertain?.Contains(item.ItemId) == true
            };
        }).ToArray();
        string directory = _deepRegistry.JobDirectory(manifest.TaskId);
        // Reuse an immutable prompt pair; language changes in place, never regenerating a task.
        if (_deepPromptCache is not { } cache || cache.TaskId != manifest.TaskId)
            _deepPromptCache = cache = (manifest.TaskId, DeepOrganizePrompt.Render(manifest, directory, UiStrings.Chinese),
                DeepOrganizePrompt.Render(manifest, directory, UiStrings.English));
        Send("deepDetail", new
        {
            identityGeneration = _deepGeneration, taskId = manifest.TaskId, course = manifest.CourseName,
            journalVersion = job.JournalVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            courseId = job.CourseId, phase = DeepDisplayPhase(job), categories = manifest.Categories, manifest.ReviewMode,
            job.ProcessedCount, total = manifest.Items.Length, progressStale = DeepOrganizeProgress.IsStale(job, _deepClock.GetUtcNow()),
            job.StatusMessage, notice = _deepIndex.Issues.GetValueOrDefault(manifest.TaskId), rows,
            reviewCounts = new { applied = applied.Count, unresolved = rows.Count(row => row.decision == "unresolved"),
                conflicts = rows.Count(row => row.conflict && !row.applied),
                notAdopted = rows.Count(row => row.decision == "recommend" && !row.applied && !row.conflict) },
            prompt = new { zhHans = cache.Chinese, en = cache.English }
        });
    }

    private (Guid TaskId, string Chinese, string English)? _deepPromptCache;

    private bool DeepReviewReady(ReviewSession review) => review.Preview is not null && !review.NeedsRefresh &&
        review.ScanCancellation is null && review.ZipCancellation is null && !_catalogDrag && !_catalogPicker && !_catalogMerging &&
        _catalogReviewChanges.Count == 0 && !_refreshing && !_nativeDialogOpen && _downloadCancellation is null && _libraryWrite.IsCompleted;

    private static MoodleFileVersion? DeepVersion(ReviewSession review, BatchDownloadPreviewItem file) =>
        CourseLibraryInspector.WithActivity(file.ZipMember?.Version ??
            review.LibraryVersions.GetValueOrDefault((file.SelectionKey, file.FileName, file.ActivityRevision)), file.ActivityRevision);

    private static bool DeepIds(JsonElement data, string key, int maxLength, out string[] ids)
    {
        ids = [];
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var values) ||
            values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > DeepOrganizeProtocol.MaxItems) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in values.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } id || id.Length > maxLength || !seen.Add(id))
                return false;
        ids = seen.ToArray();
        return true;
    }

    private static bool DeepTaskId(JsonElement data, out Guid id) => Guid.TryParseExact(TextValue(data, "taskId"), "D", out id) && id != Guid.Empty;

    private void DeepNotice(string key, params object?[] args) => Send("deepNotice", new { identityGeneration = _deepGeneration, message = L(key, args) });

    private Task OpenDeepCourseAsync(JsonElement data)
    {
        if (!_deepVisible || DeepScope is null || Number(data, "identityGeneration") != _deepGeneration || ReadAccounts())
        {
            RejectReviewRequest(Number(data, "organizerRequestId"));
            return Task.CompletedTask;
        }
        return OpenReviewAsync("course", Number(data, "course"), data, cachedOnly: Boolean(data, "cachedOnly"));
    }

    private Task HandleDeepAsync(string action, JsonElement data)
    {
        if (action == "deepList") return _deepVisible ? RefreshDeepIndexAsync(force: true) : Task.CompletedTask;
        if (action == "deepMark")
        {
            MarkDeepCandidate(data);
            return Task.CompletedTask;
        }
        if (!_deepVisible || !_pageReady || Number(data, "identityGeneration") != _deepGeneration || DeepScope is not { } scope)
            return Task.CompletedTask;
        if (action == "deepCreate") return RunDeepMutationAsync(scope, token => CreateDeepAsync(data, scope, token));
        if (action == "deepHistory") return ReadDeepHistoryAsync(scope, data);
        if (!DeepTaskId(data, out var id)) return Task.CompletedTask;
        if (action is "deepArchive" or "deepRestore")
            return MoveDeepHistoryAsync(scope, id, data, restore: action == "deepRestore");
        if (action == "deepDetail")
        {
            if (_deepReadScope == scope && _deepIndex.Jobs.Any(job => job.Manifest.TaskId == id)) _deepTask = id;
            PublishDeepState();
            return Task.CompletedTask;
        }
        return RunDeepMutationAsync(scope, async token =>
        {
            var jobs = await Task.Run(() => _deepRegistry.TryReadJobs(scope, out var entries) ? entries : null, token);
            if (!CurrentDeep(scope, token) || !_deepVisible) return;
            if (jobs is null) { DeepNotice("deep.notice.registry"); return; }
            if (jobs.FirstOrDefault(job => job.Manifest.TaskId == id) is not { } job || _deepTask != id)
            { DeepNotice("deep.notice.task"); return; }
            switch (action)
            {
                case "deepCopy" when job.Phase != DeepOrganizeTaskPhase.Failed:
                    if (job.Manifest.ReviewMode == "content")
                    {
                        bool intact = await Task.Run(() => DeepOrganizeSources.CheckContent(job, _deepRegistry.JobDirectory(id)), token);
                        if (!CurrentDeep(scope, token) || !_deepVisible || _deepTask != id) return;
                        if (!intact) { DeepNotice("deep.notice.damaged"); break; }
                    }
                    CopyDeep(job); break;
                case "deepOpenDirectory":
                    if (_deepRegistry.ExistingJobDirectory(id) is not { } directory || !TryOpen(directory)) DeepNotice("deep.protocol.unsafe");
                    break;
                case "deepImport": await ImportDeepAsync(job, token); break;
                case "deepCancel" when job.WaitsForAgent:
                    await SaveDeepPhaseAsync(job, job with { JournalVersion = job.JournalVersion + 1, Phase = DeepOrganizeTaskPhase.Cancelled }, "deep.notice.cancelled", token);
                    break;
                case "deepApply" when job.Phase == DeepOrganizeTaskPhase.Review && job.ApplyIntent is null:
                    await ApplyDeepAsync(job, data, token); break;
                case "deepClose" when job.Phase == DeepOrganizeTaskPhase.Review && job.ApplyIntent is not null && Boolean(data, "verifiedUncertain"):
                    // Release the course for another task but retain the original intent for audit; never retry it.
                    await SaveDeepPhaseAsync(job, job with { JournalVersion = job.JournalVersion + 1, Phase = DeepOrganizeTaskPhase.Closed }, "deep.notice.uncertainClosed", token);
                    break;
                case "deepClose" when job.Phase == DeepOrganizeTaskPhase.Review && job.ApplyIntent is null && !Boolean(data, "verifiedUncertain"):
                    await SaveDeepPhaseAsync(job, job with { JournalVersion = job.JournalVersion + 1,
                        Phase = job.AppliedItemIds.Length == 0 ? DeepOrganizeTaskPhase.Closed : DeepOrganizeTaskPhase.Applied }, "deep.notice.closed", token);
                    break;
                default: DeepNotice("deep.notice.task"); break;
            }
        });
    }

    private async Task RunDeepMutationAsync(DeepOrganizeScope scope, Func<CancellationToken, Task> work)
    {
        if (_deepBusy || !_deepCommit.IsCompleted) { DeepNotice("deep.notice.busy"); return; }
        if (ReadAccounts() || DeepScope != scope) return;
        var token = _identity.Token;
        _deepBusy = true;
        ++_deepMutation; // An older poll must never paint over a user action.
        try { await work(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (CurrentDeep(scope, token)) _deepBusy = false; }
        if (CurrentDeep(scope, token)) await RefreshDeepIndexAsync(force: true);
    }

    private void LoadDeepMarks()
    {
        if (DeepScope is not { Persistent: true } scope || scope == _deepMarksScope || !_deepRegistry.TryReadMarks(scope, out var marks))
            return;
        _deepManualNotes = marks.ToDictionary(mark => mark.Key, StringComparer.Ordinal);
        _deepMarksScope = scope;
    }

    private string? DeepMarkNote(BatchDownloadPreviewItem file) =>
        _deepManualNotes.TryGetValue(file.SelectionKey, out var mark) && DeepOrganizeSources.IsEligible(file) &&
        mark.SourceSignature == DeepOrganizeSources.MarkSignature(file) ? mark.Note : null;

    private void MarkDeepCandidate(JsonElement data)
    {
        long course = Number(data, "course");
        if (Number(data, "identityGeneration") != _deepGeneration || DeepScope is not { } scope || ReadAccounts() ||
            _review is not { Preview: { } preview } review || review.Id != Number(data, "reviewId") ||
            review.Revision != Number(data, "revision") || review.NeedsRefresh || _catalogReviewChanges.Contains(course) ||
            TextValue(data, "key") is not { Length: > 0 and <= 2048 } key ||
            preview.Files.Where(file => file.CourseId == course && file.SelectionKey == key && DeepOrganizeSources.IsEligible(file))
                .Take(2).ToArray() is not [var source])
            return;
        LoadDeepMarks();
        bool remove = Boolean(data, "remove");
        var mark = remove ? null : new DeepOrganizeMark(key, DeepOrganizeSources.MarkSignature(source),
            DeepOrganizeSources.DataText(TextValue(data, "note") ?? DeepMarkNote(source) ?? ""));
        void MarkFailure(string message)
        {
            if (_deepVisible) DeepNotice(message);
            else Send("toast", new { message = L(message) });
        }
        if (mark is not null && _deepManualNotes.Count >= DeepOrganizeRegistry.MaxManualMarks && !_deepManualNotes.ContainsKey(key))
        { MarkFailure("deep.notice.markLimit"); return; }
        if (scope.Persistent)
        {
            if (!_deepRegistry.TryWriteMark(scope, key, mark, out var marks))
            { MarkFailure("deep.notice.markSaveFailed"); return; }
            _deepManualNotes = marks.ToDictionary(entry => entry.Key, StringComparer.Ordinal);
            _deepMarksScope = scope;
        }
        else if (mark is null) _deepManualNotes.Remove(key);
        else _deepManualNotes[key] = mark;
        Send("deepMarked", new { identityGeneration = _deepGeneration, key, remove, note = mark?.Note,
            message = L(remove ? "deep.notice.unmarked" : "deep.notice.marked") });
        PublishDeepState();
    }

    // Mutations are single-flight. Once a journal transaction begins, let it finish
    // even if the window closes; only its presentation belongs to the current UI.
    private Task _deepCommit = Task.CompletedTask;
    private Task<T> CommitDeepAsync<T>(Func<T> commit, CancellationToken token)
    {
        var pending = Task.Run(commit, token);
        _deepCommit = pending;
        return pending;
    }

    private async Task SaveDeepPhaseAsync(DeepOrganizeJob job, DeepOrganizeJob next, string success, CancellationToken token)
    {
        bool saved = await CommitDeepAsync(() => _deepRegistry.TryUpdate(job, next), token);
        if (CurrentDeep(job.Scope, token) && _deepTask == job.Manifest.TaskId)
            DeepNotice(saved ? success : "deep.notice.registry");
    }

    private void CopyDeep(DeepOrganizeJob job)
    {
        if (_deepRegistry.ExistingJobDirectory(job.Manifest.TaskId) is not { } directory)
        { DeepNotice("deep.protocol.unsafe"); return; }
        try
        {
            _deepClipboard(DeepOrganizePrompt.Render(job.Manifest, directory, _preferences.Language));
            DeepNotice("deep.notice.copied");
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or ArgumentException)
        { DeepNotice("deep.notice.clipboard"); }
    }

    private string? PickDeepResult()
    {
        using var picker = new OpenFileDialog { Title = T("deep.import"), Filter = T("deep.fileFilter"),
            CheckFileExists = true, CheckPathExists = true, Multiselect = false, RestoreDirectory = true };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private async Task ImportDeepAsync(DeepOrganizeJob job, CancellationToken token)
    {
        if (!job.WaitsForAgent) { DeepNotice("deep.notice.task"); return; }
        string? path;
        _nativeDialogOpen = true;
        try { path = _deepResultPicker(); }
        finally { _nativeDialogOpen = false; }
        if (path is null || !CurrentDeep(job.Scope, token)) return;
        var read = await Task.Run(() => DeepOrganizeExchange.ImportResult(path, job.Manifest), token);
        if (!CurrentDeep(job.Scope, token) || !_deepVisible || _deepTask != job.Manifest.TaskId || ReadAccounts()) return;
        if (read.Value is not { } result) { DeepNotice(DeepOrganizeProgress.ReadIssue(read)); return; }
        var next = DeepOrganizeProgress.AcceptImportedResult(job, result, _deepClock.GetUtcNow());
        if (ReferenceEquals(job, next)) { DeepNotice("deep.protocol.sequence"); return; }
        string directory = _deepRegistry.JobDirectory(job.Manifest.TaskId);
        next = await Task.Run(() => DeepOrganizeReading.Audit(next, directory), token);
        if (!CurrentDeep(job.Scope, token) || !_deepVisible || _deepTask != job.Manifest.TaskId || ReadAccounts()) return;
        await SaveDeepPhaseAsync(job, next, "deep.notice.imported", token);
    }
}
