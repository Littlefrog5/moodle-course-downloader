using System.Security.Cryptography;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed record CourseActivityNoticeItem(long Id, string Name, string Module, string Section, long? ContentRevision);

// Titles/types are the already-cached directory entries, not scraped forum posts or assignment descriptions.
public sealed record CourseActivityNotice(long CourseId, string Course, string Signature, bool Dismissed,
    IReadOnlyList<CourseActivityNoticeItem> Items)
{
    public static CourseActivityNotice? FromDirectory(long courseId, string name, IReadOnlyList<MoodleCourseSection>? sections,
        CourseLibrarySnapshot library)
    {
        var items = (sections ?? []).SelectMany(section => section.Items.Where(item => !item.CanBatchDownload)
            .Select(item => new CourseActivityNoticeItem(item.Id, item.Name, item.Module, section.Name, item.ContentRevision)))
            .DistinctBy(item => item.Id).ToArray();
        if (items.Length == 0) return null;
        // Mere reordering or refresh timestamps must not re-open a dismissed notice.
        var signature = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(items.OrderBy(item => item.Id))));
        return new(courseId, name, signature, library.ActivityNoticeDismissals.GetValueOrDefault(courseId) == signature,
            Array.AsReadOnly(items));
    }
}
