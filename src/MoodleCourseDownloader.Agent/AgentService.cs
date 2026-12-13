using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.Agent;

internal sealed partial class AgentService(MoodleClient client, AccountStore accounts,
    CourseCatalogStore catalogs, CourseLibraryStore libraries)
{
    internal const string Policy = "AI 不覆盖原文件；查到新版不会自动下载，用户明确要求且有证据时才另存为 (Moodle新版)。";
    private const int PageSize = 50, MaxSelection = 30;
    private static readonly IReadOnlyDictionary<string, CourseMaterialCategory> NoOverrides =
        new ReadOnlyDictionary<string, CourseMaterialCategory>(new Dictionary<string, CourseMaterialCategory>());
    private readonly SemaphoreSlim _signIn = new(1);
    // SavedMoodleAccount includes both the account ID and its credential revision.
    private readonly InFlightReads<(SavedMoodleAccount, bool), ReadResult<IReadOnlyList<CourseSample>>> _courses = new();
    private readonly InFlightReads<(SavedMoodleAccount, long, bool), MaterialRead> _materials = new();
    private readonly InFlightReads<(SavedMoodleAccount, long, string), Inspection> _checks = new();
    private static readonly Regex MaterialId = new(@"\A[0-9]{1,19}:[0-9]{1,19}(?::[A-F0-9]{64})?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal async Task<object> ListCoursesAsync(string? query, string? semester, bool refresh, int page, CancellationToken token)
    {
        VerifyPage(query, page);
        if (semester is not null && !CoursePreferences.IsValidSemester(semester))
            throw Problem("invalid_arguments", "semester 使用 YYYY/MM，例如 2026/09。");
        var account = RequireAccount();
        var read = await ReadCoursesAsync(account, refresh, token).ConfigureAwait(false);
        var matches = read.Value.Select(course => (Course: course, Term: CourseSemester.Classify(course)))
            .Where(entry => (semester is null || entry.Term.Semester == semester) && Matches(entry.Course.Name, query))
            .OrderByDescending(entry => entry.Term.Semester, StringComparer.Ordinal)
            .ThenBy(entry => entry.Course.Name, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.Course.Id).ToArray();
        RequireCurrent(account);
        return new
        {
            source = read.Source, checked_at = read.CheckedAt, cache_saved_at = read.CacheSavedAt,
            page, next_page = NextPage(page, matches.Length), total = matches.Length,
            courses = Slice(matches, page).Select(entry => new { course_id = entry.Course.Id, name = entry.Course.Name,
                semester = entry.Term.Semester, semester_inferred = entry.Term.InferredFromDates }).ToArray()
        };
    }

    internal async Task<object> ListMaterialsAsync(long courseId, string? query, bool refresh, int page, CancellationToken token)
    {
        VerifyPage(query, page);
        VerifyCourseId(courseId);
        var account = RequireAccount();
        var read = await _materials.ReadAsync((account, courseId, refresh),
            ct => ReadMaterialsAsync(account, courseId, refresh, ct), token).ConfigureAwait(false);
        var matches = read.Preview.Files.Where(file => Matches(file.FileName, query) || Matches(file.Activity, query))
            .OrderBy(file => file.Id).ToArray();
        RequireCurrent(account);
        return new
        {
            course_id = courseId, source = read.Source, checked_at = read.CheckedAt, cache_saved_at = read.CacheSavedAt,
            page, next_page = NextPage(page, matches.Length),
            total = matches.Length, incomplete = !CourseLibraryMatchScope.IsComplete(read.Preview),
            pending_count = read.Preview.ProvisionalFiles.Count + read.Preview.Failures.Count,
            materials = Slice(matches, page).Select(file => new { material_id = file.SelectionKey, file_name = file.FileName,
                section = file.Section, source_folder = file.SourceFolder, activity = file.Activity }).ToArray()
        };
    }

    internal async Task<object> CheckUpdatesAsync(long courseId, string[] materialIds, CancellationToken token)
    {
        VerifySelection(courseId, materialIds);
        var account = RequireAccount();
        // Only this read-only endpoint shares inspections. Jobs always get their own mutable batch.
        string selection = string.Join(',', materialIds.Order(StringComparer.Ordinal));
        var inspection = await _checks.ReadAsync((account, courseId, selection),
            ct => InspectAsync(account, courseId, materialIds, ct), token).ConfigureAwait(false);
        RequireCurrent(account);
        return new
        {
            course_id = courseId, source = "moodle", checked_at = inspection.CheckedAt,
            items = materialIds.Select(id => new { material_id = id, file_name = inspection.Files[id].FileName,
                status = ItemStatus(inspection.States[id]), path = inspection.States[id].Status == CourseLibraryFileStatus.Missing
                    ? null : inspection.States[id].Path,
                metadata_status = ProbeCode(inspection.Versions[id].Status) }).ToArray()
        };
    }

    internal object Doctor()
    {
        var loaded = accounts.Load();
        var account = loaded.DefaultAccount;
        string directory = AppContext.BaseDirectory;
        return new
        {
            server = "xmum-moodle", transport = "stdio", version = AgentHost.Version,
            executable = Environment.ProcessPath,
            setup_present = File.Exists(Path.Combine(directory, "AGENT-SETUP.md")),
            platform_supported = OperatingSystem.IsWindows() && Environment.Is64BitProcess,
            account_store_status = JsonNamingPolicy.SnakeCaseLower.ConvertName(loaded.Status.ToString()),
            default_account_saved = account is not null,
            download_location_configured = account is not null && libraries.Load(account)?.Courses.Any(course =>
                course.RootDirectory is not null || course.Categories.Any(category => category.Directory is not null)) == true,
            policy = Policy
        };
    }

    private Task<ReadResult<IReadOnlyList<CourseSample>>> ReadCoursesAsync(SavedMoodleAccount account, bool refresh, CancellationToken token) =>
        _courses.ReadAsync((account, refresh), ct => LoadCoursesAsync(account, refresh, ct), token);

    private async Task<ReadResult<IReadOnlyList<CourseSample>>> LoadCoursesAsync(SavedMoodleAccount account, bool refresh, CancellationToken token)
    {
        var agentStore = catalogs.ForAgentSnapshot();
        if (!refresh && ReadCachedCatalog(account, agentStore) is { } cached)
            return new(cached.Value.Courses, cached.Source, cached.CheckedAt, cached.CacheSavedAt);

        var result = await WithSessionAsync(account, async cookies =>
        {
            var response = await client.ListCoursesAsync(cookies, token).ConfigureAwait(false);
            if (response.Status is not (ProbeStatus.Success or ProbeStatus.NoCourses)) throw FromProbe(response.Status);
            if (response.UpdatedCookies is { Count: > 0 } updated && !cookies.SequenceEqual(updated)) SaveSession(account, updated);
            return response;
        }, token).ConfigureAwait(false);
        var checkedAt = DateTimeOffset.UtcNow;
        RequireCurrent(account);
        _ = agentStore.Save(account, new(result.Courses, [], NoOverrides), token, checkedAt);
        return new(result.Courses, "moodle", checkedAt);
    }

    private async Task<MaterialRead> ReadMaterialsAsync(SavedMoodleAccount account, long courseId, bool refresh, CancellationToken token)
    {
        var agentStore = catalogs.ForAgentSnapshot(courseId);
        if (!refresh && ReadCachedCatalog(account, agentStore, courseId) is { } cached)
        {
            var cachedCourse = cached.Value.Courses.First(entry => entry.Id == courseId);
            var cache = new CourseReviewCache(client, [], headOnly: true);
            cache.Restore(cached.Value);
            var batch = NewBatch(cachedCourse);
            var preview = await batch.PrepareCachedAsync(cache, token).ConfigureAwait(false);
            return new(batch, preview, cached.Source, cached.CheckedAt, cached.CacheSavedAt);
        }

        var course = await FindCourseAsync(account, courseId, token).ConfigureAwait(false);
        return await WithSessionAsync(account, cookies => ReadOnlineMaterialsAsync(account, course, cookies, token), token).ConfigureAwait(false);
    }

    private ReadResult<CourseCatalogSnapshot>? ReadCachedCatalog(SavedMoodleAccount account, CourseCatalogStore agentStore, long? courseId = null)
    {
        var desktop = catalogs.Load(account, out var desktopTime, out var desktopSaved);
        var agent = agentStore.Load(account, out var agentTime, out var agentSaved);
        bool HasData(CourseCatalogSnapshot? snapshot) => snapshot is not null && (courseId is null ||
            snapshot.Catalogs.Any(entry => entry.CourseId == courseId));
        // The desktop's legacy snapshot has no per-read timestamp: its write time is not a Moodle check.
        if (HasData(agent) && (!HasData(desktop) || (agentTime ?? agentSaved) >= (desktopTime ?? desktopSaved)))
            return new(agent!, "cache", agentTime, agentSaved);
        return HasData(desktop) ? new(desktop!, "cache", desktopTime, desktopSaved) : null;
    }

    private async Task<CourseSample> FindCourseAsync(SavedMoodleAccount account, long courseId, CancellationToken token)
    {
        var known = await ReadCoursesAsync(account, refresh: false, token).ConfigureAwait(false);
        if (known.Value.FirstOrDefault(entry => entry.Id == courseId) is { } course) return course;
        if (known.Source == "cache") known = await ReadCoursesAsync(account, refresh: true, token).ConfigureAwait(false);
        return known.Value.FirstOrDefault(entry => entry.Id == courseId)
            ?? throw Problem("course_not_found", "在当前默认账号中找不到该 course_id；请重新查询课程。");
    }

    private CourseBatchDownload NewBatch(CourseSample course) => CourseBatchDownload.ForReview(client, [new(course.Id, course.Name)]);

    private async Task<MaterialRead> ReadOnlineMaterialsAsync(SavedMoodleAccount account, CourseSample course,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken token)
    {
        var cache = new CourseReviewCache(client, cookies, headOnly: true);
        var batch = NewBatch(course);
        var preview = await batch.PrepareWithCacheAsync(cache, cancellationToken: token).ConfigureAwait(false);
        if (preview.NeedsLogin) throw FromProbe(ProbeStatus.AuthenticationRequired);
        if (cache.FindDirectory(course.Id) is null) throw FromBatch(preview.Failures.FirstOrDefault()?.Error ?? BatchDownloadError.ReadFailed);
        var checkedAt = DateTimeOffset.UtcNow;
        RequireCurrent(account);
        // A partial online listing is usable now but must not overwrite an offline complete listing.
        if (CourseLibraryMatchScope.IsComplete(preview))
            _ = catalogs.ForAgentSnapshot(course.Id).Save(account, cache.Capture([course], NoOverrides), token, checkedAt);
        return new(batch, preview, "moodle", checkedAt);
    }

    private async Task<Inspection> InspectAsync(SavedMoodleAccount account, long courseId, string[] ids, CancellationToken token)
    {
        var course = await FindCourseAsync(account, courseId, token).ConfigureAwait(false);
        return await WithSessionAsync(account, async cookies =>
        {
            var read = await ReadOnlineMaterialsAsync(account, course, cookies, token).ConfigureAwait(false);
            var available = read.Preview.Files.ToDictionary(file => file.SelectionKey, StringComparer.Ordinal);
            if (ids.Any(id => !available.ContainsKey(id)))
                throw CourseLibraryMatchScope.IsComplete(read.Preview)
                    ? Problem("material_not_found", "至少一个课件 ID 已不在该课程中；请刷新课件列表。")
                    : Problem("material_unverified", "无法核对至少一个课件 ID；本次未下载。请刷新课件列表再试。");

            var files = ids.ToDictionary(id => id, id => available[id], StringComparer.Ordinal);
            var versions = new Dictionary<string, MoodleCourseFileResult>(StringComparer.Ordinal);
            foreach (var group in files.Values.Chunk(4))
            {
                RequireCurrent(account);
                var results = await Task.WhenAll(group.Select(file => file.FolderMember is { } folder
                    ? client.GetFolderFileVersionAsync(folder, cookies, token)
                    : client.GetCourseFileVersionAsync(file.ActivityId, cookies, token))).ConfigureAwait(false);
                for (int i = 0; i < results.Length; i++)
                {
                    if (results[i].Status == ProbeStatus.AuthenticationRequired) throw FromProbe(results[i].Status);
                    versions.Add(group[i].SelectionKey, results[i]);
                }
            }
            var checkedAt = DateTimeOffset.UtcNow;
            var known = versions.Where(entry => entry.Value is { Status: ProbeStatus.Success, Version: not null })
                .ToDictionary(entry => entry.Key, entry => entry.Value.Version!, StringComparer.Ordinal);
            var library = libraries.OpenShared(account, null, accounts);
            if (!library.RefreshShared()) throw Problem("library_unavailable", "无法读取课件库；请在桌面端检查课件库。");
            var snapshot = library.Capture();
            var scope = new CourseLibraryMatchScope(read.Preview.Files,
                CourseLibraryMatchScope.IsComplete(read.Preview) ? new HashSet<long> { courseId } : new HashSet<long>(),
                CourseSemester.Classify(course).Semester is { } term ? new Dictionary<long, string> { [courseId] = term } : new Dictionary<long, string>());
            // Include unselected rows when matching names, otherwise a same-name sibling could be mistaken for the selected ID.
            var states = CourseLibraryInspector.Inspect(snapshot, files.Values.ToArray(), known, token, scope: scope)
                .ToDictionary(state => state.Key, StringComparer.Ordinal);
            RequireCurrent(account);
            return new Inspection(read.Batch, files, states, versions, library, snapshot, cookies, checkedAt);
        }, token).ConfigureAwait(false);
    }

    private async Task<T> WithSessionAsync<T>(SavedMoodleAccount account,
        Func<IReadOnlyList<MoodleCookie>, Task<T>> read, CancellationToken token)
    {
        RequireCurrent(account);
        var session = accounts.ReadDefaultSession(account);
        if (session.Count != 0)
        {
            try { return await read(session).ConfigureAwait(false); }
            catch (AgentError exception) when (exception.Code == "login_required") { }
        }
        session = await RenewSessionAsync(account, session, token).ConfigureAwait(false);
        try { return await read(session).ConfigureAwait(false); }
        catch (AgentError exception) when (exception.Code == "login_required") { throw LoginRequired(); }
    }

    private async Task<IReadOnlyList<MoodleCookie>> RenewSessionAsync(SavedMoodleAccount account,
        IReadOnlyList<MoodleCookie> rejected, CancellationToken token)
    {
        await _signIn.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireCurrent(account);
            var current = accounts.ReadDefaultSession(account);
            if (current.Count != 0 && !current.SequenceEqual(rejected)) return current;
            if (accounts.ReadDefaultPassword(account) is not { } password) throw LoginRequired();
            var signIn = await client.SignInAsync(account.Username, password, token).ConfigureAwait(false);
            RequireCurrent(account);
            if (signIn.Status == MoodleSignInStatus.NetworkError) throw FromProbe(ProbeStatus.NetworkError);
            if (signIn is not { Status: MoodleSignInStatus.Success, Courses.UpdatedCookies.Count: > 0 }) throw LoginRequired();
            var cookies = signIn.Courses.UpdatedCookies!;
            SaveSession(account, cookies);
            return cookies;
        }
        finally { _signIn.Release(); }
    }

    private void SaveSession(SavedMoodleAccount account, IReadOnlyList<MoodleCookie> cookies)
    {
        if (!accounts.SaveDefaultSession(account, cookies)) RequireCurrent(account);
    }

    private SavedMoodleAccount RequireAccount()
    {
        var loaded = accounts.Load();
        return loaded.DefaultAccount ?? throw (loaded.Status is SessionLoadStatus.Invalid or SessionLoadStatus.Unavailable
            ? Problem("account_store_unavailable", "无法读取账号设置；请打开桌面下载器检查账号。")
            : Problem("no_default_account", "请先在桌面下载器保存并设定默认 Moodle 账号。"));
    }

    private void RequireCurrent(SavedMoodleAccount account)
    {
        if (accounts.Load().DefaultAccount != account)
            throw Problem("account_changed", "默认账号已变化；请在当前账号下重新查找课件。");
    }

    private static string ItemStatus(CourseLibraryFileState state)
    {
        var comparison = CourseLibraryInspector.Compare(state.Record?.Version, state.RemoteVersion);
        return state.Status switch
        {
            CourseLibraryFileStatus.Unconfigured => "no_destination",
            CourseLibraryFileStatus.UpdateAvailable when comparison != MoodleVersionComparison.Changed => "version_unknown",
            CourseLibraryFileStatus.Conflict when comparison != MoodleVersionComparison.Changed &&
                state is { LocalSha256: not null, Record.Sha256: not null } => "local_modified",
            CourseLibraryFileStatus.ExistingUnknown or CourseLibraryFileStatus.NameVariant => "version_unknown",
            _ => JsonNamingPolicy.SnakeCaseLower.ConvertName(state.Status.ToString())
        };
    }

    private static void VerifyCourseId(long id)
    {
        if (id <= 0) throw Problem("invalid_arguments", "请使用 list_courses 返回的 course_id。");
    }

    private static void VerifySelection(long courseId, string[]? ids)
    {
        VerifyCourseId(courseId);
        string prefix = FormattableString.Invariant($"{courseId}:");
        if (ids is null || ids.Length is < 1 or > MaxSelection || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
            ids.Any(id => id is null || id.Length > 104 || !id.StartsWith(prefix, StringComparison.Ordinal) || !MaterialId.IsMatch(id)))
            throw Problem("invalid_arguments", $"请提供该课程中 1 至 {MaxSelection} 个不重复、明确选中的 material_id。");
    }

    private static void VerifyPage(string? query, int page)
    {
        if (query?.Length > 250 || page is < 1 or > 10_000)
            throw Problem("invalid_arguments", "请输入不超过 250 个字符的筛选词，以及大于等于 1 的页码。");
    }

    private static bool Matches(string value, string? query) => string.IsNullOrWhiteSpace(query) ||
        value.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
    private static T[] Slice<T>(T[] values, int page) => values.Skip((page - 1) * PageSize).Take(PageSize).ToArray();
    private static int? NextPage(int page, int total) => total > page * PageSize ? page + 1 : null;
    private static string ProbeCode(ProbeStatus status) => JsonNamingPolicy.SnakeCaseLower.ConvertName(status.ToString());

    private static AgentError FromProbe(ProbeStatus status) => status switch
    {
        ProbeStatus.AuthenticationRequired => LoginRequired(),
        ProbeStatus.NetworkError => Problem("network_error", "无法联系 Moodle；缓存查询不保证是当前数据。"),
        ProbeStatus.PermissionDenied => Problem("permission_denied", "当前默认账号无权访问该 Moodle 项目。"),
        _ => Problem("unexpected_response", "Moodle 没有返回可识别的目录或元数据。")
    };

    private static AgentError FromBatch(BatchDownloadError error) => error switch
    {
        BatchDownloadError.LoginRequired => LoginRequired(),
        BatchDownloadError.PermissionDenied => FromProbe(ProbeStatus.PermissionDenied),
        BatchDownloadError.UnexpectedResponse => FromProbe(ProbeStatus.UnexpectedResponse),
        _ => FromProbe(ProbeStatus.NetworkError)
    };

    private static AgentError LoginRequired() => Problem("login_required", "默认账号会话失效或需要额外验证；请在桌面端检查登录后重试，不要把密码发给 AI。");
    private static AgentError Problem(string code, string message) => new(code, message);

    private sealed record ReadResult<T>(T Value, string Source, DateTimeOffset? CheckedAt, DateTimeOffset? CacheSavedAt = null);
    private sealed record MaterialRead(CourseBatchDownload Batch, BatchDownloadPreview Preview, string Source,
        DateTimeOffset? CheckedAt, DateTimeOffset? CacheSavedAt = null);
    private sealed record Inspection(CourseBatchDownload Batch, Dictionary<string, BatchDownloadPreviewItem> Files,
        Dictionary<string, CourseLibraryFileState> States, Dictionary<string, MoodleCourseFileResult> Versions,
        CourseLibraryState Library, CourseLibrarySnapshot Snapshot, IReadOnlyList<MoodleCookie> Cookies, DateTimeOffset CheckedAt);
}

internal sealed class AgentError(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}
