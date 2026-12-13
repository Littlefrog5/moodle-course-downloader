namespace MoodleCourseDownloader.Core;

public enum CoursePreviewKind { Pdf, Image, PowerPoint, Word, Excel }

public enum CoursePreviewMode { BuiltIn, SystemDefault, Custom }

public sealed record CoursePreviewApplication(CoursePreviewMode Mode, string? ExecutablePath = null)
{
    public static bool HasBuiltInViewer(CoursePreviewKind kind) => kind is CoursePreviewKind.Pdf or CoursePreviewKind.Image;

    public static CoursePreviewApplication Default(CoursePreviewKind kind) =>
        new(HasBuiltInViewer(kind) ? CoursePreviewMode.BuiltIn : CoursePreviewMode.SystemDefault);

    public static CoursePreviewKind? KindFor(string? fileName) => ExtensionFor(fileName) switch
    {
        ".pdf" => CoursePreviewKind.Pdf,
        ".pptx" => CoursePreviewKind.PowerPoint,
        ".docx" => CoursePreviewKind.Word,
        ".xlsx" => CoursePreviewKind.Excel,
        not null => CoursePreviewKind.Image,
        null => null
    };

    public static string? ExtensionFor(string? fileName) => Path.GetExtension(fileName)?.ToLowerInvariant() switch
    {
        ".jpeg" => ".jpg",
        string extension when extension is ".pdf" or ".png" or ".jpg" or ".gif" or ".bmp" or ".webp" or ".pptx" or ".docx" or ".xlsx" => extension,
        _ => null
    };

    // Accept a drive-qualified Windows .exe path, never a command line, a UNC path or a device/ADS path.
    public static bool IsExecutablePath(string? path) => path is { Length: >= 7 } &&
        char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        path.AsSpan(2).IndexOfAny(":\"<>|*?") < 0 && !path.Any(char.IsControl) &&
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(path);
}
