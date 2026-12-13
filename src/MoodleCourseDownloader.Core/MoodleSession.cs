namespace MoodleCourseDownloader.Core;

// A CookieManager result is validated before import and is always narrowed to the Moodle origin.
public sealed record MoodleCookie(string Name, string Value, string Path, DateTimeOffset? ExpiresUtc, bool HttpOnly)
{
    public static bool IsAllowedDomain(string? domain) =>
        string.Equals(domain, "l.xmu.edu.my", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(domain, ".l.xmu.edu.my", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(domain, ".xmu.edu.my", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(domain, "xmu.edu.my", StringComparison.OrdinalIgnoreCase);

    public bool IsValid() => MoodleCookieRules.IsValid(this);

    public override string ToString() => "MoodleCookie { [protected] }";
}

internal static class MoodleCookieRules
{
    public static bool IsValid(MoodleCookie? cookie) =>
        cookie is { Name.Length: <= 128, Value.Length: > 0 and <= 4096, Path.Length: > 0 and <= 1024 } &&
        cookie.Name.StartsWith("MoodleSession", StringComparison.Ordinal) &&
        cookie.Name.All(IsNameCharacter) &&
        cookie.Value.All(IsValueCharacter) &&
        cookie.Path[0] == '/' && cookie.Path.All(c => c is >= ' ' and <= '~' and not ';');

    private static bool IsNameCharacter(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

    private static bool IsValueCharacter(char c) =>
        c is '\x21' or >= '\x23' and <= '\x2B' or >= '\x2D' and <= '\x3A' or >= '\x3C' and <= '\x5B' or >= '\x5D' and <= '\x7E';
}

public enum ProbeStatus { Success, NoCourses, AuthenticationRequired, PermissionDenied, NetworkError, UnexpectedResponse }

public enum ProbeFailureStage
{
    SessionImport,
    CoursesPage,
    CoursesPageConfiguration,
    CoursesService,
    CoursesServiceError,
    CoursesPagination
}

public sealed record CourseSample(long Id, string Name)
{
    public DateTimeOffset? StartDate { get; init; }
    public DateTimeOffset? EndDate { get; init; }
}

public sealed record MoodleProbeResult(
    ProbeStatus Status,
    CourseSample? Course = null,
    IReadOnlyList<MoodleCookie>? UpdatedCookies = null)
{
    public IReadOnlyList<CourseSample> Courses { get; internal init; } =
        Course is null ? Array.Empty<CourseSample>() : Array.AsReadOnly(new[] { Course });
    public ProbeFailureStage? FailureStage { get; init; }
    public string? MoodleErrorCode { get; internal init; }
    internal int? NextOffset { get; init; }
}
