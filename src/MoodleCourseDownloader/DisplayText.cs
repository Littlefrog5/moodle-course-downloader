namespace MoodleCourseDownloader;

internal static class DisplayText
{
    internal static string DisplayItem(string item) => new(item.Take(200)
        .Select(character => char.IsControl(character) ? ' ' : character).ToArray());
}
