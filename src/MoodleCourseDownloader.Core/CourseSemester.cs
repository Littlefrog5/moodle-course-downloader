using System.Net;
using System.Text.RegularExpressions;

namespace MoodleCourseDownloader.Core;

public static class CourseSemester
{
    // Look ahead so conflicting markers are both found if they share a year or month.
    private static readonly Regex TitlePattern = new(
        """
        (?<![0-9])
        (?=
            (?:
                (?<year>[0-9]{4}) [/_] (?<month>0[1-9]|1[0-2])
              | (?<month>0[1-9]|1[0-2]) [/_] (?<year>[0-9]{4})
            )
            (?![0-9])
        )
        """,
        RegexOptions.IgnorePatternWhitespace);

    // XMUM's published 2026 undergraduate calendar. The last day is included in each window.
    // https://www.xmu.edu.my/sites/default/files/2025-08/2026-Undergraduate-Academic-Calendar.jpg
    private static readonly (string Semester, DateTimeOffset Start, DateTimeOffset EndExclusive)[] Calendar =
    [
        ("2026/02", SchoolMidnight(2026, 2, 20), SchoolMidnight(2026, 4, 3).AddDays(1)),
        ("2026/04", SchoolMidnight(2026, 4, 3), SchoolMidnight(2026, 7, 31).AddDays(1)),
        ("2026/09", SchoolMidnight(2026, 9, 25), SchoolMidnight(2027, 1, 21).AddDays(1))
    ];

    public static (string? Semester, bool InferredFromDates) Classify(CourseSample course)
    {
        string? titleSemester = null;
        bool hasTitleMarker = false;
        foreach (Match match in TitlePattern.Matches(WebUtility.HtmlDecode(course.Name)))
        {
            hasTitleMarker = true;
            string month = match.Groups["month"].Value;
            if (month is not ("02" or "04" or "09"))
                continue;

            string term = $"{match.Groups["year"].Value}/{month}";
            if (titleSemester is not null && titleSemester != term)
                return default;

            titleSemester = term;
        }

        if (hasTitleMarker)
            return (titleSemester, false);

        if (course.StartDate is not { } start || course.EndDate is not { } end || end <= start)
            return default;

        string? dateSemester = null;
        foreach (var (semester, windowStart, windowEndExclusive) in Calendar)
        {
            if (start < windowStart || end >= windowEndExclusive)
                continue;
            if (dateSemester is not null)
                return default;

            dateSemester = semester;
        }

        return (dateSemester, dateSemester is not null);
    }

    private static DateTimeOffset SchoolMidnight(int year, int month, int day) =>
        new(year, month, day, 0, 0, 0, TimeSpan.FromHours(8));
}
