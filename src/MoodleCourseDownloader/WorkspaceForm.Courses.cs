using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private readonly Dictionary<long, WorkspaceCourse> _courses = [];
    private CourseReviewCache? _courseReviewCache;
    private PreviewRequest? _previewRequest;
    private bool _courseViewVisible = true;

    private sealed record WorkspaceCourse(long Id, string Name, string? Semester, bool InferredFromDates);

    private void SetCourses(IReadOnlyList<CourseSample> courses, bool restored = false, bool manualRefresh = false)
    {
        var prior = _courses.ToDictionary();
        var cache = _courseReviewCache ??= new(_client, _cookies);
        cache.UpdateCookies(_cookies);
        _catalogCourses = courses;
        _courses.Clear();
        foreach (CourseSample course in courses)
        {
            var (semester, inferred) = CourseSemester.Classify(course);
            _courses.TryAdd(course.Id, new(course.Id, course.Name, semester, inferred));
        }
        foreach (var course in prior.Values)
        {
            if (!_courses.TryGetValue(course.Id, out var current))
            {
                cache.Forget(course.Id);
                _catalogDue.Remove(course.Id);
            }
            if (!manualRefresh && current != course && _review is { } existing &&
                (ReviewIncludesCourse(existing, course) || current is not null && ReviewIncludesCourse(existing, current)))
                FlagCatalogReviewChange(course.Id);
        }
        foreach (var course in _courses.Values)
        {
            if (manualRefresh)
            {
                cache.InvalidateDetails(course.Id, null);
                _catalogDue.Remove(course.Id);
            }
            else if (!restored && !prior.ContainsKey(course.Id) &&
                _review is { } existing && ReviewIncludesCourse(existing, course))
                FlagCatalogReviewChange(course.Id);
        }
        string? semesterNow = CoursePreferences.GetAutomaticSemester(_today());
        Send("courses", new
        {
            courses = _courses.Values,
            semesterNow,
            semesterTotal = _courses.Values.Count(course => semesterNow is not null && course.Semester == semesterNow),
            startupSemester = _preferences.ResolveStartupSemester(_today(), AvailableTerms()), restored
        });
        if (manualRefresh && _review is { } review)
        {
            _catalogReviewChanges.Clear();
            review.NeedsRefresh = true;
            PublishReview(review);
        }
    }

    private IEnumerable<string> AvailableTerms() => _courses.Values.Select(course => course.Semester)
        .OfType<string>().Distinct().OrderDescending();

    private async Task ShowDirectoryAsync(long id)
    {
        if (!_courses.ContainsKey(id))
            return;
        if (_courseReviewCache is not { } cache || (!_sessionReady || _refreshing) && cache.FindDirectory(id) is null)
        {
            Send("directory", new { course = id, error = L("course.refreshOrLoginFirst") });
            return;
        }

        CancellationToken token = _identity.Token;
        var before = cache.FindDirectory(id);
        _foregroundDirectories++;
        try
        {
            var result = await cache.GetDirectoryAsync(id, token);
            if (!Current(token) || !ReferenceEquals(_courseReviewCache, cache) || !_courses.ContainsKey(id))
                return;
            if (result.Status == ProbeStatus.Success && cache.FindDirectory(id) is { } sections)
            {
                if (before is null)
                {
                    CatalogDirectoryChecked(id);
                    WarmCatalogFromForeground(id, cache, token);
                }
                PublishDirectory(id, sections);
            }
            else
            {
                if (result.Status == ProbeStatus.AuthenticationRequired && _sessionReady && !_refreshing)
                    RequireSession();
                // Settle requests even after the user selects a different course; the UI renders by course ID.
                Send("directory", new { course = id, error = ProbeMessage(result.Status) });
            }
        }
        finally { --_foregroundDirectories; }
    }

    private Task SelectCatalogCourseAsync(long id)
    {
        long selected = _courses.ContainsKey(id) ? id : 0;
        if (_selectedCourse != selected && _previewRequest is { InOrganizer: false } preview)
            preview.Cancellation.Cancel();
        _selectedCourse = selected;
        return Task.CompletedTask;
    }

    private void PublishDirectory(long id, IReadOnlyList<MoodleCourseSection> sections, bool catalogUpdate = false)
    {
        Send("directory", new
        {
            course = id,
            catalogUpdate,
            sections = sections.Select(section => new
            {
                section.Name,
                items = section.Items.Select(item => new { item.Id, item.Name, item.Module, item.IsFile, item.IsFolder, item.CanBatchDownload })
            })
        });
    }

    private MoodleCourseItem? FindActivity(long course, long activity) =>
        _courseReviewCache?.FindDirectory(course)?.SelectMany(section => section.Items).FirstOrDefault(item => item.Id == activity);

    private Task OpenMoodleAsync(long course, long activity)
    {
        if (!_courses.ContainsKey(course))
            return Task.CompletedTask;
        Uri? location = activity == 0 ? MoodleClient.CoursePageUri(course) : FindActivity(course, activity)?.Url;
        if (location is not null && !_openMoodleLocation(location.AbsoluteUri))
            Send("toast", new { message = L("common.browserFailed") });
        return Task.CompletedTask;
    }

    private async Task PreviewAsync(long course, long activity)
    {
        if (_refreshing || !_sessionReady)
        {
            Send("toast", new { message = _refreshing ? L("preview.waitRefresh") :
                L("preview.offline") });
            return;
        }
        if (_previewRequest is not null || _nativeDialogOpen)
        {
            Send("toast", new { message = L("preview.busy") });
            return;
        }
        if (!_courseViewVisible || _selectedCourse != course || _courseReviewCache is not { } cache ||
            FindActivity(course, activity) is not { IsFile: true } item)
        {
            Send("toast", new { message = L("preview.directoryChanged") });
            return;
        }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_identity.Token);
        var request = new PreviewRequest(false, 0, cancellation);
        _previewRequest = request;
        CancellationToken token = cancellation.Token;
        bool StillListed() => Current(token) && ReferenceEquals(_courseReviewCache, cache) && _courseViewVisible &&
            _selectedCourse == course && FindActivity(course, activity) == item;
        Send("toast", new { message = L("preview.reading") });
        try
        {
            var file = await cache.PreviewFileAsync(course, activity, token, allowOffice: true);
            if (!StillListed())
                return;
            if (_refreshing || !_sessionReady || _nativeDialogOpen || _closingAfterCatalogSave)
            {
                Send("toast", new { message = L("preview.stateChanged") });
                return;
            }
            if (file.Status != ProbeStatus.Success)
            {
                if (file.Status == ProbeStatus.AuthenticationRequired)
                    RequireSession();
                Send("toast", new { message = L("preview.openFailed", ProbeMessage(file.Status)) });
                return;
            }

            QueueCatalogSave();

            var decision = await PresentPreviewAsync(item.Name, file, () => StillListed() && _sessionReady && !_refreshing, token);
            if (decision == DialogResult.OK && StillListed())
                await OpenReviewAsync("single", course, default, [activity]);
        }
        finally
        {
            if (ReferenceEquals(_previewRequest, request))
                _previewRequest = null;
        }
    }
}
