using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private CourseActivityNotice[] ActivityNotices(ReviewSession review)
    {
        var library = _library.Capture();
        return review.Courses.Select(course => CourseActivityNotice.FromDirectory(course.Id, course.Name,
            _courseReviewCache?.FindDirectory(course.Id), library)).OfType<CourseActivityNotice>().ToArray();
    }

    private async Task DismissActivityNoticeAsync(JsonElement data)
    {
        if (_review is not { } review || review.Id != Number(data, "reviewId") || review.Revision != Number(data, "revision"))
            return;
        long courseId = Number(data, "courseId");
        string? signature = TextValue(data, "signature");
        if (ActivityNotices(review).FirstOrDefault(notice => notice.CourseId == courseId && notice.Signature == signature) is not { } current)
            return;
        if (await WriteLibraryAsync(review, library => library.DismissActivityNotice(current.CourseId, current.Signature)) is not bool saved) return;
        if (!saved)
            Send("toast", new { message = L("activity.dismissSaveFailed") });
        // This updates only cached display state. Do not reload activity pages or repeat library inspection.
        Send("activityNotices", new { reviewId = review.Id, review.Revision, notices = ActivityNotices(review) });
    }
}
