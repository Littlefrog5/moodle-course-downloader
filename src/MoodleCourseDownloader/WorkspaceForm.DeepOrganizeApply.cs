using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private async Task CreateDeepAsync(JsonElement data, DeepOrganizeScope scope, CancellationToken token)
    {
        long courseId = Number(data, "course");
        string? mode = TextValue(data, "reviewMode");
        bool content = mode == "content";
        if (_review is not { Preview: { } preview } review || review.Id != Number(data, "reviewId") ||
            review.Revision != Number(data, "revision") || !DeepReviewReady(review) ||
            review.Courses.FirstOrDefault(course => course.Id == courseId) is not { } course ||
            !DeepIds(data, "selectedKeys", 2048, out var keys) || keys.Length == 0 ||
            !DeepIds(data, "attachmentKeys", 2048, out var attachments) || attachments.Except(keys, StringComparer.Ordinal).Any() ||
            mode is not ("content" or "metadata") || content && (!Boolean(data, "attachAll") || attachments.Length != keys.Length))
        { DeepNotice("deep.notice.selection"); return; }
        // Preflight verifies the same course-open constraint against the persisted ledger.

        var library = _library.Capture();
        var courseFiles = preview.Files.Where(file => file.CourseId == courseId).ToLookup(file => file.SelectionKey, StringComparer.Ordinal);
        var categories = library.GetCourse(courseId).Categories.Select(category => new DeepOrganizeCategory(category.Id, category.Name)).ToArray();
        var items = new List<DeepOrganizeItem>();
        var originals = new List<(string ItemId, BatchDownloadPreviewItem File)>();
        var sources = new Dictionary<string, DeepOrganizeSourceStamp>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            if (courseFiles[key].Take(2).ToArray() is not [var file] || DeepCandidateFor(file, library) is not { } candidate)
            { DeepNotice("deep.notice.selection"); return; }
            string id = $"item-{items.Count + 1:D2}";
            items.Add(new(id, DeepOrganizeSources.DataText(file.FileName), DeepOrganizeSources.DataText(file.Activity),
                DeepOrganizeSources.DataText(file.Section), candidate.CategoryId, candidate.ReasonCode,
                file.SourceFolder is { } folder ? DeepOrganizeSources.DataText(folder) : null,
                file.ZipMember is { } member ? DeepOrganizeSources.DataText(member.Path, 1024) : null,
                candidate.Note is { Length: > 0 } note ? note : null));
            sources.Add(id, DeepOrganizeSources.Capture(file, DeepVersion(review, file), library.Overrides.GetValueOrDefault(key),
                library.GetClassificationStamp(key)));
            if (attachments.Contains(key, StringComparer.Ordinal)) originals.Add((id, file));
        }
        var selected = keys.ToHashSet(StringComparer.Ordinal);
        var references = courseFiles.SelectMany(group => group).Where(file => DeepOrganizeSources.IsEligible(file) &&
            !selected.Contains(file.SelectionKey) && (library.Overrides.ContainsKey(file.SelectionKey) ||
                file.Assessment.Classification.ReviewReason is null && file.Assessment.Evidence != CourseMaterialEvidence.None))
            .OrderBy(file => file.SelectionKey, StringComparer.Ordinal).Take(DeepOrganizeProtocol.MaxReferences)
            .Select(file => new DeepOrganizeReference(DeepOrganizeSources.DataText(file.FileName),
                library.CategoryId(file.SelectionKey, courseId, file.Assessment.Classification.Category),
                library.Overrides.ContainsKey(file.SelectionKey) ? "manual" : "classified_reference")).ToArray();

        Guid taskId = Guid.NewGuid();
        var job = review.Job;
        var revision = review.Revision;
        var manifest = new DeepOrganizeManifest(1, taskId, DeepOrganizeSources.DataText(course.Name), categories, items.ToArray(), references, mode);
        var draft = new DeepOrganizeJob(scope, courseId, manifest, sources) { CreatedAt = _deepClock.GetUtcNow() };
        DeepOrganizeCreateStatus preflight = await Task.Run(() => _deepRegistry.PreflightCreate(draft), token);
        if (!CurrentDeep(scope, token) || !_deepVisible) return;
        if (preflight != DeepOrganizeCreateStatus.Ready) { DeepNotice(DeepCreateNotice(preflight)); return; }
        if (!ReferenceEquals(_review, review) || review.Revision != revision || !ReferenceEquals(review.Preview, preview) ||
            !ReferenceEquals(review.Job, job) || !DeepReviewReady(review) || !ReferenceEquals(_library.Capture(), library))
        { DeepNotice("deep.notice.sourcesChanged"); return; }

        string taskDirectory = _deepRegistry.JobDirectory(taskId);
        bool taskDirectoryExisted = Directory.Exists(taskDirectory);
        string attachmentDirectory = Path.Combine(taskDirectory, "attachments");
        bool attachmentDirectoryExisted = Directory.Exists(attachmentDirectory);
        var stagedAttachments = new List<(string RelativePath, string Sha256, long Length)>();
        var issues = new Dictionary<string, string>(StringComparer.Ordinal);
        long remaining = DeepOrganizeSources.MaxTaskAttachmentBytes;
        bool Fresh() => CurrentDeep(scope, token) && _deepVisible && ReferenceEquals(_review, review) &&
            review.Revision == revision && ReferenceEquals(review.Preview, preview) && ReferenceEquals(review.Job, job) &&
            DeepReviewReady(review) && ReferenceEquals(_library.Capture(), library) &&
            originals.All(pair => DeepVersion(review, pair.File) == sources[pair.ItemId].KnownVersion);
        void Record(string id, DeepOrganizeAttachmentResult copy)
        {
            if (copy is not { RelativePath: { } path, Stamp: { } stamp })
            { issues[id] = copy.Issue ?? "deep.attachment.unverified"; return; }
            stagedAttachments.Add((path, stamp.Sha256, stamp.Length));
            int index = items.FindIndex(item => item.ItemId == id);
            items[index] = items[index] with { Attachment = path };
            sources[id] = sources[id] with { Attachment = stamp };
            issues.Remove(id);
            remaining -= stamp.Length;
        }
        void ReportMissing(string notice) => Send("deepNotice", new
        {
            identityGeneration = _deepGeneration, course = courseId, message = L(notice, issues.Count, keys.Length),
            problems = originals.Where(pair => issues.ContainsKey(pair.ItemId)).Select(pair => new
            { key = pair.File.SelectionKey, issue = issues[pair.ItemId] }).ToArray()
        });
        bool registrationSucceeded = false;
        try
        {
            if (originals.Count > 0)
            {
                if (content) PublishDeepState();
                DeepNotice("deep.notice.preparing");
                await Task.Run(async () =>
                {
                    foreach (var (itemId, file) in originals)
                    {
                        token.ThrowIfCancellationRequested();
                        var copy = await DeepOrganizeSources.CopyVerifiedAsync(file, library, sources[itemId].KnownVersion,
                            job, taskDirectory, itemId, remaining, token).ConfigureAwait(false);
                        Record(itemId, copy);
                    }
                }, token);
            }

            if (content && issues.Count != 0)
            {
                if (!CurrentDeep(scope, token) || !_deepVisible || ReadAccounts()) return;
                if (!Fresh()) { DeepNotice("deep.notice.sourcesChanged"); return; }
                var remote = originals.Where(pair => pair.File.ZipMember is null &&
                    issues.GetValueOrDefault(pair.ItemId) == "deep.attachment.unverified").ToArray();
                // Never request a single body if an unsupported, oversized or stale ZIP already blocks the batch.
                if (remote.Length != issues.Count) { ReportMissing("deep.notice.incomplete"); return; }
                if (!_sessionReady) { ReportMissing("deep.notice.login"); return; }
                bool approved;
                _nativeDialogOpen = true;
                try { approved = _confirmDeepRead(keys.Length, remote.Length); }
                finally { _nativeDialogOpen = false; }
                if (!CurrentDeep(scope, token) || !_deepVisible || ReadAccounts()) return;
                if (!approved) { ReportMissing("deep.notice.declined"); return; }
                var cookies = _cookies.ToArray();
                foreach (var (itemId, file) in remote)
                {
                    if (!Fresh() || !_sessionReady) { DeepNotice("deep.notice.sourcesChanged"); return; }
                    DeepNotice("deep.notice.fetching", keys.Length - issues.Count + 1, keys.Length, file.FileName);
                    var copy = await Task.Run(() => DeepOrganizeSources.FetchCopyAsync(_client, cookies, file,
                        sources[itemId].KnownVersion, taskDirectory, itemId, remaining, token), token);
                    Record(itemId, copy);
                    if (!CurrentDeep(scope, token) || !_deepVisible) return;
                    if (copy.Issue is not null)
                    {
                        if (copy.Issue == "deep.attachment.login") RequireSession();
                        ReportMissing("deep.notice.incomplete");
                        return;
                    }
                }
            }

            if (!CurrentDeep(scope, token) || !_deepVisible || ReadAccounts()) return;
            if (!ReferenceEquals(_review, review) || review.Revision != revision || !ReferenceEquals(review.Preview, preview) ||
                !ReferenceEquals(review.Job, job) || !DeepReviewReady(review) || !ReferenceEquals(_library.Capture(), library) ||
                keys.Any(key => DeepVersion(review, courseFiles[key].Single()) != sources[items[Array.IndexOf(keys, key)].ItemId].KnownVersion))
            { DeepNotice("deep.notice.sourcesChanged"); return; }

            var completedManifest = manifest with { Items = items.ToArray() };
            var completedJob = draft with { Manifest = completedManifest, Sources = sources, AttachmentIssues = issues };
            var created = await CommitDeepAsync(() => _deepRegistry.TryCreateStaged(completedJob), token);
            registrationSucceeded = created == DeepOrganizeCreateStatus.Created;
            if (!CurrentDeep(scope, token))
            {
                if (!scope.Persistent) _deepRegistry.ForgetTemporary(scope);
                return;
            }
            if (created != DeepOrganizeCreateStatus.Created)
            { DeepNotice(content && created == DeepOrganizeCreateStatus.Invalid ? "deep.notice.damaged" : DeepCreateNotice(created)); return; }
            _deepTask = taskId;
            DeepNotice(content ? "deep.notice.ready" : "deep.notice.created", items.Count);
        }
        finally
        {
            if (!registrationSucceeded)
            {
                await Task.Run(() => _deepRegistry.DiscardStagedAttachments(taskId, stagedAttachments, taskDirectoryExisted, attachmentDirectoryExisted));
            }
        }
    }

    private static string DeepCreateNotice(DeepOrganizeCreateStatus status) => status switch
    {
        DeepOrganizeCreateStatus.JobCapacity or DeepOrganizeCreateStatus.LedgerCapacity => "deep.notice.capacity",
        DeepOrganizeCreateStatus.CourseAlreadyOpen => "deep.notice.alreadyOpen",
        _ => "deep.notice.registry"
    };

    private sealed record DeepApplyRow(string ItemId, DeepOrganizeSourceStamp Source, BatchDownloadPreviewItem File, string Category);

    private async Task ApplyDeepAsync(DeepOrganizeJob job, JsonElement data, CancellationToken token)
    {
        if (!DeepIds(data, "itemIds", 64, out var ids) || ids.Length == 0 || job.Result is not { } result)
        { DeepNotice("deep.notice.selection"); return; }
        if (_review is not { Preview: { } preview } review || !review.Courses.Any(course => course.Id == job.CourseId))
        { DeepNotice("deep.notice.openReview"); return; }
        if (!DeepReviewReady(review)) { DeepNotice("deep.notice.reviewBusy"); return; }

        var library = _library;
        var snapshot = library.Capture();
        var batch = review.Job;
        var revision = review.Revision;
        var decisions = result.Items.ToLookup(item => item.ItemId, StringComparer.Ordinal);
        var files = preview.Files.Where(file => file.CourseId == job.CourseId).ToLookup(file => file.SelectionKey, StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<DeepApplyRow>();
        foreach (string id in ids)
        {
            if (job.AppliedItemIds.Contains(id, StringComparer.Ordinal) || !job.Sources.TryGetValue(id, out var source) ||
                decisions[id].Take(2).ToArray() is not [{ Decision: "recommend", CategoryId: { } category }] ||
                !job.Manifest.Categories.Any(accepted => accepted.Id == category))
            { DeepNotice("deep.notice.selection"); return; }
            if (files[source.Key].Take(2).ToArray() is not [var file] || !Compatible(file, source, category, snapshot))
            { conflicts.Add(id); continue; }
            rows.Add(new(id, source, file, category));
        }

        if (conflicts.Count == 0 && rows.Any(row => row.Source.Attachment is not null))
        {
            await Task.Run(async () =>
            {
                bool content = job.Manifest.ReviewMode == "content";
                if (content && !DeepOrganizeSources.CheckContent(job, _deepRegistry.JobDirectory(job.Manifest.TaskId)))
                { conflicts.UnionWith(ids); return; }
                foreach (var row in rows)
                    if (row.Source.Attachment is { } attachment && !(content && attachment.DownloadVersion is not null &&
                        attachment.LocalPath is null && row.File.ZipMember is null) && !await DeepOrganizeSources.VerifyAttachmentSourceAsync(
                        row.File, attachment, batch, token).ConfigureAwait(false)) conflicts.Add(row.ItemId);
            }, token);
        }
        if (!CurrentDeep(job.Scope, token) || !_deepVisible || _deepTask != job.Manifest.TaskId || ReadAccounts()) return;
        if (!ReferenceEquals(_review, review) || review.Revision != revision || !ReferenceEquals(review.Preview, preview) ||
            !ReferenceEquals(review.Job, batch) || !ReferenceEquals(_library, library) || !DeepReviewReady(review))
        { DeepNotice("deep.notice.sourcesChanged"); return; }
        snapshot = library.Capture();
        foreach (var row in rows)
            if (!Compatible(row.File, row.Source, row.Category, snapshot)) conflicts.Add(row.ItemId);
        if (conflicts.Count > 0)
        {
            if (!_deepConflicts.TryGetValue(job.Manifest.TaskId, out var earlier)) _deepConflicts[job.Manifest.TaskId] = earlier = [];
            earlier.ExceptWith(ids);
            earlier.UnionWith(conflicts);
            DeepNotice("deep.notice.conflicts", conflicts.Count);
            PublishDeepState();
            return;
        }

        var writes = rows.Select(row => new DeepOrganizeOverride(row.Source.Key, row.Source.OriginalOverride, row.Source.EditStamp, row.Category)).ToArray();
        var intent = job with { JournalVersion = job.JournalVersion + 1, ApplyIntent = new(Guid.NewGuid(), ids) };
        var account = CatalogAccount;
        string[] adopted = [.. job.AppliedItemIds, .. ids];
        bool full = result.Items.All(item => item.Decision == "unresolved" || adopted.Contains(item.ItemId, StringComparer.Ordinal));
        var completed = intent with { JournalVersion = intent.JournalVersion + 1, ApplyIntent = null, AppliedItemIds = adopted,
            Phase = full ? DeepOrganizeTaskPhase.Applied : DeepOrganizeTaskPhase.Review };
        (bool Saved, string Message) Commit()
        {
            if (!_deepRegistry.TryUpdate(job, intent)) return (false, "deep.notice.registry");
            var applied = library.TryApplyDeepOrganizeOverrides(writes, job.Scope.Persistent,
                account is null ? null : baseline => baseline.HasSameDeepBaseline(_libraryStore.Load(account)));
            if (applied != DeepOrganizeApplyResult.Saved)
            {
                bool recorded = _deepRegistry.TryUpdate(intent, job with { JournalVersion = intent.JournalVersion + 1 });
                return (false, !recorded ? "deep.notice.uncertain" : applied == DeepOrganizeApplyResult.SaveFailed
                    ? "deep.notice.saveFailed" : "deep.notice.baselineChanged");
            }
            _deepBeforeReceipt?.Invoke(); // Exercise a real receipt I/O failure after the library commit.
            return (true, _deepRegistry.TryUpdate(intent, completed) ? "deep.notice.applied" : "deep.notice.uncertain");
        }
        var commit = CommitDeepAsync(Commit, token);
        _libraryWrite = commit;
        var outcome = await commit;
        if (!CurrentDeep(job.Scope, token) || !ReferenceEquals(_library, library)) return;
        if (!outcome.Saved) { DeepNotice(outcome.Message); return; }
        if (_deepConflicts.TryGetValue(job.Manifest.TaskId, out var knownConflicts)) knownConflicts.ExceptWith(ids);
        PublishLibraryOverrides();
        if (ReferenceEquals(_review, review))
            PublishReview(review, checkRemote: false, deepChangedKeys: rows.Select(row => row.Source.Key).ToArray());
        if (_deepTask == job.Manifest.TaskId) DeepNotice(outcome.Message, ids.Length);

        bool Compatible(BatchDownloadPreviewItem file, DeepOrganizeSourceStamp source, string category, CourseLibrarySnapshot current) =>
            DeepOrganizeSources.Matches(source, file, DeepVersion(review, file)) &&
            current.Overrides.GetValueOrDefault(source.Key) == source.OriginalOverride &&
            current.GetClassificationStamp(source.Key) == source.EditStamp && current.FindCategory(job.CourseId, category) is not null;
    }
}
