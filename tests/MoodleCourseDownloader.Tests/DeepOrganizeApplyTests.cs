using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static Task DeepApplyAtomic()
    {
        using var temp = new DeepTestDirectory();
        bool saveOk = false;
        CourseLibrarySnapshot? persisted = null;
        string original = Path.Combine(temp.Path, "original.pdf");
        File.WriteAllText(original, "original fixture bytes");
        var records = new[] { new CourseLibraryFileRecord("101:11", temp.Path, original,
            new(StrongETag: "\"original\""), new string('A', 64)) };
        var state = new CourseLibraryState(CourseLibrarySnapshot.Empty with { Files = records }, value =>
        {
            if (!saveOk) return false;
            persisted = value;
            return true;
        });
        var before = state.Capture();
        var write = new DeepOrganizeOverride("101:11", null, before.GetClassificationStamp("101:11"), "Lecture");
        Equal(DeepOrganizeApplyResult.SaveFailed, state.TryApplyDeepOrganizeOverrides([write], requirePersistence: true));
        Equal(before, state.Capture());
        saveOk = true;
        Equal(DeepOrganizeApplyResult.Saved, state.TryApplyDeepOrganizeOverrides([write], requirePersistence: true));
        var after = state.Capture();
        Equal(after, persisted);
        Equal("Lecture", after.Overrides["101:11"]);
        Equal(false, after.Overrides.ContainsKey("101:12"));
        Equal(true, before.Files.SequenceEqual(after.Files));
        Equal("original fixture bytes", File.ReadAllText(original));
        Equal(false, after.GetClassificationStamp("101:11") == before.GetClassificationStamp("101:11"));
        Equal(DeepOrganizeApplyResult.SaveFailed, new CourseLibraryState().TryApplyDeepOrganizeOverrides([write], requirePersistence: true));
        return Task.CompletedTask;
    }

    private static Task DeepApplyConflicts()
    {
        var state = new CourseLibraryState();
        var before = state.Capture();
        var first = new DeepOrganizeOverride("101:11", null, before.GetClassificationStamp("101:11"), "Lecture");
        var second = new DeepOrganizeOverride("101:12", null, before.GetClassificationStamp("101:12"), "Tutorial");
        Equal(true, state.SetOverrides(new Dictionary<string, string?> { [first.Key] = "Lab" }));
        Equal(true, state.SetOverrides(new Dictionary<string, string?> { [first.Key] = null }));
        Equal(DeepOrganizeApplyResult.Conflict, state.TryApplyDeepOrganizeOverrides([first, second], requirePersistence: false));
        Equal(0, state.Capture().Overrides.Count);
        Equal(DeepOrganizeApplyResult.Conflict, state.TryApplyDeepOrganizeOverrides([second, second], requirePersistence: false));
        Equal(DeepOrganizeApplyResult.Conflict, state.TryApplyDeepOrganizeOverrides([second with { CategoryId = "custom-missing" }], requirePersistence: false));
        Equal(DeepOrganizeApplyResult.Saved, state.TryApplyDeepOrganizeOverrides([second], requirePersistence: false));
        Equal(1, state.Capture().Overrides.Count);
        Equal("Tutorial", state.Capture().Overrides[second.Key]);
        return Task.CompletedTask;
    }
}
