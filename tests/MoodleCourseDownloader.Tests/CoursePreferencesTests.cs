using System.Globalization;
using MoodleCourseDownloader.Core;

internal static class CoursePreferencesTests
{
    internal static IEnumerable<(string Name, Func<Task> Test)> Cases =>
    new (string Name, Func<Task> Test)[]
    {
        ("automatic semester follows the local date across years", AutomaticSemesterByDate),
        ("all mode and unavailable semesters resolve to all courses", MissingAvailableSemesters),
        ("fixed semester values are validated", FixedSemesterValidation),
        ("preferences persist and missing files default to automatic", PreferencesPersistence),
        ("corrupt or invalid preferences default to automatic", InvalidPreferences),
        ("preference write failures propagate", WriteFailurePropagates),
        ("first launch, legacy and invalid values follow Windows UI culture; manual choice wins", LegacyAndInvalidLanguage),
        ("interface language round trips and a failed save preserves the previous file", LanguagePersistence),
        ("embedded UI strings have matching placeholders and preserve raw values", LocalizedCopy)
    };

    private static Task AutomaticSemesterByDate()
    {
        var preferences = new CoursePreferences();
        (DateOnly Date, string Expected)[] cases =
        [
            (new DateOnly(2026, 12, 6), "2026/09"),
            (new DateOnly(2027, 1, 1), "2026/09"),
            (new DateOnly(2027, 2, 28), "2027/02"),
            (new DateOnly(2027, 3, 31), "2027/02"),
            (new DateOnly(2027, 4, 1), "2027/04"),
            (new DateOnly(2027, 8, 31), "2027/04"),
            (new DateOnly(2027, 9, 1), "2027/09")
        ];

        string[] available = ["2027/09", "2027/04", "2027/02", "2026/09"];
        foreach (var (date, expected) in cases)
            CheckEqual(expected, preferences.ResolveStartupSemester(date, available));

        return Task.CompletedTask;
    }

    private static Task MissingAvailableSemesters()
    {
        CheckEqual<string?>(null,
            new CoursePreferences(StartupCourseFilterMode.All).ResolveStartupSemester(
                new DateOnly(2026, 12, 6), ["2026/09"]));
        CheckEqual<string?>(null,
            new CoursePreferences().ResolveStartupSemester(new DateOnly(2026, 12, 6), ["2026/04"]));
        CheckEqual<string?>(null,
            new CoursePreferences(StartupCourseFilterMode.FixedSemester, "2025/09")
                .ResolveStartupSemester(new DateOnly(2026, 12, 6), ["2026/09"]));
        CheckEqual("2025/09",
            new CoursePreferences(StartupCourseFilterMode.FixedSemester, "2025/09")
                .ResolveStartupSemester(new DateOnly(2026, 12, 6), ["2025/09", "2026/09"]));
        return Task.CompletedTask;
    }

    private static Task FixedSemesterValidation()
    {
        foreach (string invalid in new[] { "2026/12", "2026/2", "0000/09", "26/09", "２０２６/09" })
        {
            CheckEqual<string?>(null,
                new CoursePreferences(StartupCourseFilterMode.FixedSemester, invalid)
                    .ResolveStartupSemester(new DateOnly(2026, 12, 6), [invalid]));
            CheckThrows<ArgumentException>(() => new CoursePreferencesStore(
                TemporaryPath("invalid-preferences.json")).Save(
                new CoursePreferences(StartupCourseFilterMode.FixedSemester, invalid)));
        }

        return Task.CompletedTask;
    }

    private static Task PreferencesPersistence()
    {
        string directory = TemporaryDirectory();
        string filePath = Path.Combine(directory, "preferences.json");
        try
        {
            var store = new CoursePreferencesStore(filePath);
            CheckEqual(new CoursePreferences(), store.Load());

            var expected = new CoursePreferences(StartupCourseFilterMode.FixedSemester, "2025/04");
            store.Save(expected);
            CheckEqual(expected, store.Load());
            Check(File.Exists(filePath), "Saving preferences should create the requested file.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static Task InvalidPreferences()
    {
        string directory = TemporaryDirectory();
        string filePath = Path.Combine(directory, "preferences.json");
        try
        {
            var store = new CoursePreferencesStore(filePath);
            File.WriteAllText(filePath, "{ invalid json");
            CheckEqual(new CoursePreferences(), store.Load());

            File.WriteAllText(filePath, "{\"Mode\":2,\"Semester\":\"2026/12\"}");
            CheckEqual(new CoursePreferences(), store.Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static Task WriteFailurePropagates()
    {
        string directory = TemporaryDirectory();
        string fileUsedAsDirectory = Path.Combine(directory, "not-a-directory");
        File.WriteAllText(fileUsedAsDirectory, "block");
        try
        {
            var store = new CoursePreferencesStore(Path.Combine(fileUsedAsDirectory, "preferences.json"));
            CheckThrows<IOException>(() => store.Save(new CoursePreferences()));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        return Task.CompletedTask;
    }

    private static Task LegacyAndInvalidLanguage()
    {
        string directory = TemporaryDirectory();
        string file = Path.Combine(directory, "preferences.json");
        CultureInfo originalUi = CultureInfo.CurrentUICulture;
        CultureInfo originalFormat = CultureInfo.CurrentCulture;
        try
        {
            var store = new CoursePreferencesStore(file);
            const string legacy = """{"Mode":2,"Semester":"2026/09","CheckLikelyExistingFiles":true,"PreviewApplications":{"Pdf":{"Mode":1}}""";
            string[] languageValues = ["", "\"fr\"", "\"EN\"", "null", "42", "true", "{\"nested\":\"en\"}", "[\"en\"]"];
            foreach (var (osLanguage, appLanguage) in new[] { ("zh-CN", UiStrings.Chinese), ("zh-TW", UiStrings.Chinese),
                ("zh-HK", UiStrings.Chinese), ("en-US", UiStrings.English), ("ja-JP", UiStrings.English), ("fr-FR", UiStrings.English) })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(osLanguage);
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(appLanguage == UiStrings.Chinese ? "en-US" : "zh-CN");
                File.Delete(file);
                CheckEqual(appLanguage, store.Load().Language);
                foreach (string value in languageValues)
                {
                    File.WriteAllText(file, (value.Length == 0 ? legacy : legacy + ",\"Language\":" + value) + "}");
                    var loaded = store.Load();
                    CheckEqual(appLanguage, loaded.Language);
                    CheckEqual(StartupCourseFilterMode.FixedSemester, loaded.Mode);
                    CheckEqual("2026/09", loaded.Semester);
                    Check(loaded.CheckLikelyExistingFiles && loaded.PreviewApplications!.ContainsKey(CoursePreviewKind.Pdf),
                        "The missing or unusable language cannot erase other settings.");
                }
                string manual = appLanguage == UiStrings.Chinese ? UiStrings.English : UiStrings.Chinese;
                store.Save(store.Load() with { Language = manual });
                CheckEqual(manual, store.Load().Language);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUi;
            CultureInfo.CurrentCulture = originalFormat;
            Directory.Delete(directory, recursive: true);
        }
        return Task.CompletedTask;
    }

    private static Task LanguagePersistence()
    {
        string directory = TemporaryDirectory();
        string file = Path.Combine(directory, "preferences.json");
        try
        {
            var store = new CoursePreferencesStore(file);
            var settings = new CoursePreferences(StartupCourseFilterMode.FixedSemester, "2026/09")
            {
                Language = UiStrings.English, CheckLikelyExistingFiles = true,
                PreviewApplications = new() { [CoursePreviewKind.Pdf] = new(CoursePreviewMode.SystemDefault) }
            };
            store.Save(settings);
            var english = new CoursePreferencesStore(file).Load();
            CheckEqual(UiStrings.English, english.Language);
            byte[] saved = File.ReadAllBytes(file);
            CheckThrows<ArgumentException>(() => store.Save(settings with { Language = "fr" }));
            bool lockedSaveFailed = false;
            using (var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { store.Save(settings with { Language = UiStrings.Chinese }); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { lockedSaveFailed = true; }
            }
            Check(lockedSaveFailed, "An open handle without delete sharing must prevent replacement.");
            Check(saved.SequenceEqual(File.ReadAllBytes(file)), "Failed saves must leave the working preference file byte-for-byte unchanged.");
            Check(!Directory.EnumerateFiles(directory, "*.tmp").Any(), "No temporary write remains after a failed save.");

            store.Save(english with { Language = UiStrings.Chinese });
            var chinese = new CoursePreferencesStore(file).Load();
            CheckEqual(UiStrings.Chinese, chinese.Language);
            CheckEqual(settings.Mode, chinese.Mode);
            CheckEqual(settings.Semester, chinese.Semester);
            Check(chinese.CheckLikelyExistingFiles, "Unchanged verification setting survives the switch.");
            CheckEqual(CoursePreviewMode.SystemDefault, chinese.GetPreviewApplication(CoursePreviewKind.Pdf).Mode);
        }
        finally { Directory.Delete(directory, recursive: true); }
        return Task.CompletedTask;
    }

    private static Task LocalizedCopy()
    {
        static int[] Placeholders(string value) => System.Text.RegularExpressions.Regex.Matches(value, @"\{(\d+)\}")
            .Select(match => int.Parse(match.Groups[1].Value)).Distinct().Order().ToArray();
        foreach (var (key, texts) in UiStrings.Catalog)
        {
            Check(texts.Count == 2 && texts.All(text => !string.IsNullOrWhiteSpace(text)), "Missing language for " + key);
            Check(Placeholders(texts[0]).SequenceEqual(Placeholders(texts[1])), "Mismatched placeholders for " + key);
            var args = Enumerable.Range(0, System.Text.CompositeFormat.Parse(texts[0]).MinimumArgumentCount)
                .Select(i => (object?)i).ToArray();
            foreach (string language in new[] { UiStrings.English, UiStrings.Chinese })
                Check(UiStrings.Render(UiMessage.L(key, args), language) != key, "Formatting failed for " + key);
        }
        const string raw = "课程资料 {0}.pdf";
        var nested = UiMessage.L("download.transferProgress", UiMessage.L("download.transferring"), 1, 2, raw);
        CheckEqual("Downloading files 1/2 · " + raw, UiStrings.Render(nested, UiStrings.English));
        CheckEqual("下载文件 1/2 · " + raw, UiStrings.Render(nested, UiStrings.Chinese));
        return Task.CompletedTask;
    }

    private static string TemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"moodle-preferences-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string TemporaryPath(string fileName) =>
        Path.Combine(Path.GetTempPath(), $"moodle-preferences-test-{Guid.NewGuid():N}", fileName);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void CheckEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected <{expected}> but was <{actual}>.");
    }

    private static void CheckThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}
