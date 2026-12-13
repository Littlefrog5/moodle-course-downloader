using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MoodleCourseDownloader.Core;

public enum StartupCourseFilterMode
{
    Automatic,
    All,
    FixedSemester
}

public sealed record CoursePreferences(
    StartupCourseFilterMode Mode = StartupCourseFilterMode.Automatic,
    string? Semester = null)
{
    public bool CheckLikelyExistingFiles { get; init; }
    public Dictionary<CoursePreviewKind, CoursePreviewApplication>? PreviewApplications { get; init; }
    [JsonConverter(typeof(UiLanguageConverter))]
    public string Language { get; init; } = UiStrings.SystemLanguage;

    public CoursePreviewApplication GetPreviewApplication(CoursePreviewKind kind) =>
        PreviewApplications?.GetValueOrDefault(kind) switch
        {
            { Mode: CoursePreviewMode.BuiltIn } choice when CoursePreviewApplication.HasBuiltInViewer(kind) => choice,
            { Mode: CoursePreviewMode.SystemDefault or CoursePreviewMode.Custom } choice => choice,
            _ => CoursePreviewApplication.Default(kind)
        };

    public string? ResolveStartupSemester(DateOnly localDate, IEnumerable<string> availableSemesters)
    {
        ArgumentNullException.ThrowIfNull(availableSemesters);

        string? target = Mode switch
        {
            StartupCourseFilterMode.Automatic => GetAutomaticSemester(localDate),
            StartupCourseFilterMode.FixedSemester when IsValidSemester(Semester) => Semester,
            _ => null
        };

        return target is not null && availableSemesters.Contains(target, StringComparer.Ordinal)
            ? target
            : null;
    }

    public static bool IsValidSemester(string? semester)
    {
        if (semester is not { Length: 7 } ||
            !IsAsciiDigit(semester[0]) || !IsAsciiDigit(semester[1]) ||
            !IsAsciiDigit(semester[2]) || !IsAsciiDigit(semester[3]) ||
            semester[4] != '/' ||
            semester[5..] is not ("02" or "04" or "09"))
            return false;

        return int.TryParse(semester.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int year) && year > 0;
    }

    private static bool IsAsciiDigit(char value) => value is >= '0' and <= '9';

    public static string? GetAutomaticSemester(DateOnly localDate)
    {
        int year = localDate.Year;
        string month;

        if (localDate.Month == 1)
        {
            year--;
            month = "09";
        }
        else if (localDate.Month <= 3)
        {
            month = "02";
        }
        else if (localDate.Month <= 8)
        {
            month = "04";
        }
        else
        {
            month = "09";
        }

        return year > 0
            ? $"{year.ToString("D4", CultureInfo.InvariantCulture)}/{month}"
            : null;
    }
}

public sealed class CoursePreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _filePath;

    public CoursePreferencesStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MoodleCourseDownloader", "preferences.json")) { }

    public CoursePreferencesStore(string filePath) => _filePath = Path.GetFullPath(filePath);

    public CoursePreferences Load()
    {
        try
        {
            byte[] json = File.ReadAllBytes(_filePath);
            CoursePreferences? preferences = JsonSerializer.Deserialize<CoursePreferences>(json, JsonOptions);
            if (preferences is null || !IsValidPreferences(preferences))
                return new();

            return preferences.Mode == StartupCourseFilterMode.FixedSemester
                ? preferences
                : preferences with { Semester = null };
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new();
        }
    }

    public void Save(CoursePreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (!IsValidPreferences(preferences))
            throw new ArgumentException("The course preferences are invalid.", nameof(preferences));
        if (!UiStrings.IsSupported(preferences.Language))
            throw new ArgumentException("The interface language is invalid.", nameof(preferences));

        var storedPreferences = preferences.Mode == StartupCourseFilterMode.FixedSemester
            ? preferences
            : preferences with { Semester = null };
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(storedPreferences, JsonOptions);

        string directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $"preferences-{Guid.NewGuid():N}.tmp");
        bool ownsTemporaryFile = false;

        try
        {
            using (var file = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                ownsTemporaryFile = true;
                file.Write(json);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, _filePath, overwrite: true);
            ownsTemporaryFile = false;
        }
        finally
        {
            if (ownsTemporaryFile)
            {
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsValidPreferences(CoursePreferences preferences) =>
        preferences.Mode switch
        {
            StartupCourseFilterMode.Automatic or StartupCourseFilterMode.All => true,
            StartupCourseFilterMode.FixedSemester => CoursePreferences.IsValidSemester(preferences.Semester),
            _ => false
        };
}

internal sealed class UiLanguageConverter : JsonConverter<string>
{
    public override bool HandleNull => true;

    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } language && UiStrings.IsSupported(language))
            return language;
        reader.Skip();
        return UiStrings.SystemLanguage;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}
