using MoodleCourseDownloader.Core;

internal static class WeekDownloadTests
{
    internal static IEnumerable<(string Name, Func<Task> Test)> Cases =>
    [
        ("week names require one explicit week and keep existing labels and archive names", Names),
        ("week names persist for one account/course and recognize either configured filename", PersistAndMatch)
    ];

    private static BatchDownloadPreviewItem Row(string section, string name = "课堂例题.pptx", string? folder = null) =>
        new(50, "Test course", section, folder, "Lecture", name,
            CourseMaterialClassifier.Assess("Test course", new(50, "Lecture", "resource", new Uri("https://l.xmu.edu.my/mod/resource/view.php?id=50")), section, name, null))
        { CourseId = 426, ActivityId = 50, SelectionKey = "426:50" };

    private static Task Names()
    {
        Check(CourseDownloadName.WeekName(Row("Week 3")) == "Week3-课堂例题.pptx", "explicit week");
        Check(CourseDownloadName.WeekName(Row("第03周：课程")) == "Week3-课堂例题.pptx", "Chinese numbered week");
        Check(CourseDownloadName.WeekName(Row("课程资料", folder: "Notes / Wk3.zip / Slides")) == "Week3-课堂例题.pptx", "explicit source archive label");
        Check(CourseDownloadName.WeekName(Row("Week 3", new string('a', 190) + ".pptx")) is { Length: 160 } limited &&
            limited.StartsWith("Week3-") && limited.EndsWith(".pptx"), "limit preserves prefix and extension");
        foreach (var unchanged in new[] { Row("Topic 3"), Row("Week 3–4"), Row("Weeks 3 & 4"), Row("Week 3 / 4"),
            Row("Week 3.4"), Row("Week 0"), Row("Week 3", folder: "Week4"), Row("Week 3", "wk03 - 课件.pptx"),
            Row("Week 3", "Lecture - Week 4.pdf"), Row("Week 3", "Source archive.ZIP") })
            Check(CourseDownloadName.WeekName(unchanged) is null, $"{unchanged.Section} / {unchanged.SourceFolder} / {unchanged.FileName}");
        return Task.CompletedTask;
    }

    private static Task PersistAndMatch()
    {
        string root = Directory.CreateTempSubdirectory("moodle-week-tests-").FullName;
        try
        {
            var accounts = new AccountStore(Path.Combine(root, "account.dpapi"));
            var first = accounts.Add("week-fixture-first", "fixture-one");
            var second = accounts.Add("week-fixture-second", "fixture-two");
            var store = new CourseLibraryStore(Path.Combine(root, "state"));
            var state = new CourseLibraryState(null, snapshot => store.Save(first, snapshot));
            var row = Row("Week 3", "Unclear.pdf");
            Check(state.SetRoot(426, Path.Combine(root, "library")) && state.SetDownloadWeekPrefix(426, true), "save setting");
            var saved = new CourseLibraryStore(Path.Combine(root, "state")).Load(first)!;
            Check(saved.GetCourse(426).PrefixDownloadWeek && !saved.GetCourse(427).PrefixDownloadWeek && store.Load(second) is null, "account and course isolation");
            string directory = saved.ResolveDirectory(426, "Lecture")!;
            Directory.CreateDirectory(directory);
            var scope = new CourseLibraryMatchScope([row], new HashSet<long> { 426 }, new Dictionary<long, string>());
            CourseLibraryFileState Inspect(CourseLibrarySnapshot snapshot) =>
                CourseLibraryInspector.Inspect(snapshot, [row], new Dictionary<string, MoodleFileVersion>(), scope: scope).Single();
            string prefixPath = Path.Combine(directory, "Week3-Unclear.pdf");
            string originalPath = Path.Combine(directory, row.FileName);
            Check(Inspect(saved).Plan()?.Path == prefixPath, "missing file uses prefixed path");
            File.WriteAllText(originalPath, "original bytes");
            Check(Inspect(saved) is { Status: CourseLibraryFileStatus.ExistingUnknown } original && original.Path == originalPath, "enabling recognizes original");
            File.WriteAllText(prefixPath, "prefix bytes");
            Check(Inspect(saved).Status == CourseLibraryFileStatus.Ambiguous, "two unverified paths are ambiguous");
            Check(state.SetDownloadWeekPrefix(426, false), "disable setting");
            string isolated = Path.Combine(root, "other");
            Directory.CreateDirectory(Path.Combine(isolated, "Lecture"));
            string onlyPrefixed = Path.Combine(isolated, "Lecture", "Week3-Unclear.pdf");
            File.WriteAllText(onlyPrefixed, "other bytes");
            Check(state.SetRoot(426, isolated), "use second library");
            var switched = store.Load(first)!;
            Check(!switched.GetCourse(426).PrefixDownloadWeek && Inspect(switched).Path == onlyPrefixed &&
                Inspect(switched).Status == CourseLibraryFileStatus.ExistingUnknown, "disabling recognizes prefix");
            Check(File.ReadAllText(originalPath) == "original bytes", "existing file unchanged");
        }
        finally { Directory.Delete(root, recursive: true); }
        return Task.CompletedTask;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
