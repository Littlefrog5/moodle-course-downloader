namespace MoodleCourseDownloader;

internal static class Branding
{
    // Process lifetime: all windows share the same multi-resolution resource, even in a test host.
    internal static Icon WindowIcon { get; } = new(typeof(Branding), "Moodly.ico");
}
