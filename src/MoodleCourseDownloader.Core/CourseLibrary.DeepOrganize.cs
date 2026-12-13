using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace MoodleCourseDownloader.Core;

public sealed record DeepOrganizeOverride(string Key, string? ExpectedOverride, CourseCategoryEditStamp ExpectedStamp, string CategoryId);
public enum DeepOrganizeApplyResult { Saved, Conflict, SaveFailed }

public sealed partial record CourseLibrarySnapshot
{
    private const int MaxClassificationMarks = 2048;

    // Optional fields keep format 1 backward-readable. The epoch changes only on bounded journal rollover.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid ClassificationEditEpoch { get; init; }
    public IReadOnlyDictionary<string, Guid> ClassificationEditMarks { get; init; } = FreezeClassificationMarks(new Dictionary<string, Guid>());

    public CourseCategoryEditStamp GetClassificationStamp(string key) =>
        new(ClassificationEditEpoch, ClassificationEditMarks.GetValueOrDefault(ClassificationKey(key)));

    private static string ClassificationKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static IReadOnlyDictionary<string, Guid> FreezeClassificationMarks(IReadOnlyDictionary<string, Guid> marks) =>
        new ReadOnlyDictionary<string, Guid>(marks.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));

    private static bool HasValidClassificationMarks(CourseLibrarySnapshot snapshot) =>
        snapshot.ClassificationEditMarks is { Count: <= MaxClassificationMarks } marks &&
        marks.All(pair => pair.Key is { Length: 64 } && pair.Key.All(char.IsAsciiHexDigit) && pair.Value != Guid.Empty);

    internal CourseLibrarySnapshot WithClassificationChanges(Dictionary<string, string> overrides, IReadOnlyCollection<string> changed)
    {
        if (changed.Count == 0) return this;
        var keys = changed.Select(ClassificationKey).Distinct(StringComparer.Ordinal).ToArray();
        Guid epoch = ClassificationEditEpoch;
        var marks = ClassificationEditMarks.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (marks.Count + keys.Count(key => !marks.ContainsKey(key)) > MaxClassificationMarks)
        {
            epoch = Guid.NewGuid();
            marks.Clear();
        }
        foreach (string key in keys.Take(MaxClassificationMarks)) marks[key] = Guid.NewGuid();
        return this with
        {
            Overrides = new ReadOnlyDictionary<string, string>(overrides), ClassificationEditEpoch = epoch,
            ClassificationEditMarks = new ReadOnlyDictionary<string, Guid>(marks)
        };
    }

    // Check a separately loaded disk baseline without failing merely because the immutable collections were deserialized.
    public bool HasSameDeepBaseline(CourseLibrarySnapshot? stored)
    {
        stored ??= Empty;
        return ClassificationEditEpoch == stored.ClassificationEditEpoch && Courses.Count == stored.Courses.Count &&
            Courses.Zip(stored.Courses).All(pair => pair.First.CourseId == pair.Second.CourseId &&
                pair.First.RootDirectory == pair.Second.RootDirectory && pair.First.PrefixDownloadWeek == pair.Second.PrefixDownloadWeek &&
                pair.First.Categories.SequenceEqual(pair.Second.Categories)) &&
            Files.SequenceEqual(stored.Files) && TemporaryDownloads.SequenceEqual(stored.TemporaryDownloads) &&
            Same(Overrides, stored.Overrides) && Same(ActivityNoticeDismissals, stored.ActivityNoticeDismissals) &&
            Same(ClassificationEditMarks, stored.ClassificationEditMarks);

        static bool Same<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> a, IReadOnlyDictionary<TKey, TValue> b) where TKey : notnull =>
            a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out TValue? value) && EqualityComparer<TValue>.Default.Equals(pair.Value, value));
    }
}

public sealed partial class CourseLibraryState
{
    public DeepOrganizeApplyResult TryApplyDeepOrganizeOverrides(IReadOnlyList<DeepOrganizeOverride> writes, bool requirePersistence,
        Func<CourseLibrarySnapshot, bool>? confirmBaseline = null)
    {
        if (writes is not { Count: > 0 and <= DeepOrganizeProtocol.MaxItems }) return DeepOrganizeApplyResult.Conflict;
        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return DeepOrganizeApplyResult.SaveFailed;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var changes = new List<string>();
            var overrides = _snapshot.Overrides.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            foreach (var write in writes)
            {
                if (write is null || !CourseLibrarySnapshot.TryParseOverrideKey(write.Key, out long courseId) || !seen.Add(write.Key) ||
                    _snapshot.Overrides.GetValueOrDefault(write.Key) != write.ExpectedOverride ||
                    _snapshot.GetClassificationStamp(write.Key) != write.ExpectedStamp ||
                    _snapshot.FindCategory(courseId, write.CategoryId) is null)
                    return DeepOrganizeApplyResult.Conflict;
                if (overrides.GetValueOrDefault(write.Key) != write.CategoryId)
                {
                    overrides[write.Key] = write.CategoryId;
                    changes.Add(write.Key);
                }
            }
            var candidate = _snapshot.WithClassificationChanges(overrides, changes);
            if (!CourseLibrarySnapshot.IsValid(candidate)) return DeepOrganizeApplyResult.Conflict;
            if (requirePersistence && _persist is null) return DeepOrganizeApplyResult.SaveFailed;
            var frozen = CourseLibrarySnapshot.Freeze(candidate);
            try
            {
                if (confirmBaseline is not null && !confirmBaseline(_snapshot)) return DeepOrganizeApplyResult.Conflict;
                if (_persist is not null && !_persist(frozen)) return DeepOrganizeApplyResult.SaveFailed;
            }
            catch (Exception) { return DeepOrganizeApplyResult.SaveFailed; }
            _snapshot = frozen;
            if (_persist is not null) _persistent = true;
            return DeepOrganizeApplyResult.Saved;
        }
    }
}
