using System.Globalization;
using System.Text.RegularExpressions;

namespace MoodleCourseDownloader.Core;

public static class CourseDownloadName
{
    private const RegexOptions Labels = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Week = new(
        @"(?<![A-Za-z0-9])(?:week|wk)(?<plural>s)?\s*(?<number>[0-9]{1,4})(?![A-Za-z0-9])|第\s*(?<number>[0-9]{1,4})\s*[周週]", Labels);
    private static readonly Regex RangeTail = new(
        @"\G\s*(?:(?:[-‐‑‒–—~〜～/,，、&+]|\band\b|\bto\b|与|和|至|到)\s*(?:weeks?\s*|wks?\s*|第\s*)?[0-9]|\.[0-9])", Labels);
    private static readonly Regex ChineseRange = new(@"第\s*[0-9]+\s*[-‐‑‒–—~〜～/,，、&+与和至到]\s*(?:第\s*)?[0-9]+\s*[周週]");

    // A separate save name never replaces the Moodle name, the selection key or the archive member path.
    public static string? WeekName(BatchDownloadPreviewItem file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.PendingMetadata || CourseZipArchive.IsZip(file.FileName) || Week.IsMatch(file.FileName) ||
            ChineseRange.IsMatch(file.FileName))
            return null;

        int week = 0;
        foreach (string? label in new[] { file.Section, file.SourceFolder })
        {
            if (string.IsNullOrWhiteSpace(label)) continue;
            if (ChineseRange.IsMatch(label)) return null;
            foreach (Match match in Week.Matches(label))
            {
                if (match.Groups["plural"].Success || RangeTail.IsMatch(label, match.Index + match.Length) ||
                    !int.TryParse(match.Groups["number"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                    number is < 1 or > 999 || week != 0 && week != number)
                    return null;
                week = number;
            }
        }
        if (week == 0) return null;
        string fallback = FormattableString.Invariant($"Moodle-{file.ActivityId}");
        return CourseBatchDownload.SafeName(FormattableString.Invariant($"Week{week}-") +
            CourseBatchDownload.SafeName(file.FileName, fallback, 160, keepExtension: true), fallback, 160, keepExtension: true);
    }
}
