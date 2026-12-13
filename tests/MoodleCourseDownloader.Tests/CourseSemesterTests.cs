using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static async Task CourseDatesFromMoodle()
    {
        DateTimeOffset start = AtSchoolTime(2026, 9, 27);
        DateTimeOffset end = AtSchoolTime(2027, 1, 10);
        var result = await ListFromFixture((offset, _) => offset == 0
            ? Json($$$"""
                [{"error":false,"data":{"courses":[
                    {"id":10,"fullname":"Course without a term in its title",
                     "startdate":{{{start.ToUnixTimeSeconds()}}},"enddate":{{{end.ToUnixTimeSeconds()}}} }
                ],"nextoffset":1}}]
                """)
            : CoursePage(offset));

        Equal(ProbeStatus.Success, result.Status);
        var course = result.Courses.Single();
        Equal(new CourseSample(10, "Course without a term in its title") { StartDate = start, EndDate = end }, course);
        Equal<(string?, bool)>(("2026/09", true), CourseSemester.Classify(course));
    }

    private static async Task InvalidCourseDatesFromMoodle()
    {
        var result = await ListFromFixture((offset, _) => offset == 0
            ? Json("""
                [{"error":false,"data":{"courses":[
                    {"id":1,"fullname":"2026/04 Course","startdate":null,"enddate":0},
                    {"id":2,"fullname":"Course","startdate":-1,"enddate":253402300800},
                    {"id":3,"fullname":"Course","startdate":"1780000000","enddate":1.5},
                    {"id":4,"fullname":"Course","startdate":9223372036854775808},
                    {"id":5,"fullname":"Course"}
                ],"nextoffset":5}}]
                """)
            : CoursePage(offset));

        Equal(ProbeStatus.Success, result.Status);
        Equal(5, result.Courses.Count);
        foreach (var course in result.Courses)
        {
            Equal<DateTimeOffset?>(null, course.StartDate);
            Equal<DateTimeOffset?>(null, course.EndDate);
        }
        Equal<(string?, bool)>(("2026/04", false), CourseSemester.Classify(result.Courses[0]));
    }

    private static Task TitleBasedSemesters()
    {
        var javaCourse = new CourseSample(13848, "CST210 OOP-Java (CYS) Dr Nahar 09_2026");
        Equal<(string?, bool)>(("2026/09", false), CourseSemester.Classify(javaCourse));

        var cases = new[]
        {
            ("2026/04 Algorithms", "2026/04"),
            ("2026_04 Algorithms", "2026/04"),
            ("02/2026 Algorithms", "2026/02"),
            ("02_2026 Algorithms", "2026/02"),
            ("2025&#47;09 (09&#95;2025, 09&#47;2025, 2025&#95;09)", "2025/09"),
            ("2026/09 Course with 2026/12 event", "2026/09"),
            ("2027/09 Course", "2027/09")
        };
        foreach (var (title, expected) in cases)
        {
            var course = new CourseSample(1, title)
            {
                StartDate = AtSchoolTime(2026, 9, 27),
                EndDate = AtSchoolTime(2027, 1, 10)
            };
            Equal<(string?, bool)>((expected, false), CourseSemester.Classify(course));
        }
        return Task.CompletedTask;
    }

    private static Task SlashMonthBeforeYearInTitle()
    {
        var course = new CourseSample(11308, "MPU1.1-I BAHASA MELAYU KOMUNIKASI 2 09/2025 (MARYANI AHMAD)")
        {
            StartDate = AtSchoolTime(2025, 9, 9),
            EndDate = AtSchoolTime(2026, 1, 31)
        };

        Equal<(string?, bool)>(("2025/09", false), CourseSemester.Classify(course));
        return Task.CompletedTask;
    }

    private static Task BlockedTitleSemesters()
    {
        var cases = new[]
        {
            "2026/09 and 09_2025", "2026/04 and 09_2026", "2026/09 and 09/2025",
            "2026_04 and 09/2026", "2025/09/2026",
            "Course 2026/12", "Course 12_2026", "Course 12/2026", "Course 2026_12", "Course 2026/07"
        };
        Equal<(string?, bool)>((null, false), CourseSemester.Classify(new CourseSample(1, "12026/09 and 2026/090")));
        Equal<(string?, bool)>((null, false), CourseSemester.Classify(new CourseSample(1, "109_2026 and 09_20260")));
        Equal<(string?, bool)>((null, false), CourseSemester.Classify(new CourseSample(1, "12026_09 and 2026_090")));
        Equal<(string?, bool)>((null, false), CourseSemester.Classify(new CourseSample(1, "109/2026 and 09/20260")));
        foreach (string title in cases)
        {
            var course = new CourseSample(1, title)
            {
                StartDate = AtSchoolTime(2026, 9, 27),
                EndDate = AtSchoolTime(2027, 1, 10)
            };
            Equal<(string?, bool)>((null, false), CourseSemester.Classify(course));
        }
        return Task.CompletedTask;
    }

    private static Task CalendarBasedSemesters()
    {
        DateTimeOffset fallStart = AtSchoolTime(2026, 9, 25);
        DateTimeOffset fallEnd = AtSchoolTime(2027, 1, 21, 23, 59);
        DateTimeOffset sharedDay = AtSchoolTime(2026, 4, 3);
        var cases = new (DateTimeOffset? Start, DateTimeOffset? End, string? Expected)[]
        {
            (fallStart.ToUniversalTime(), fallEnd.ToUniversalTime(), "2026/09"),
            (fallStart.AddSeconds(-1), fallEnd, null),
            (fallStart, AtSchoolTime(2027, 1, 22), null),
            (null, fallEnd, null),
            (fallStart, null, null),
            (fallEnd, fallStart, null),
            (fallStart, fallStart, null),
            (AtSchoolTime(2025, 9, 25), AtSchoolTime(2026, 1, 10), null),
            (AtSchoolTime(2026, 8, 1), AtSchoolTime(2026, 9, 1), null),
            (AtSchoolTime(2026, 2, 20), sharedDay.AddHours(8), "2026/02"),
            (sharedDay, AtSchoolTime(2026, 7, 31, 23, 59), "2026/04"),
            (sharedDay, sharedDay.AddHours(8), null),
            (sharedDay.AddDays(-1), sharedDay.AddDays(1), null)
        };
        foreach (var (start, end, expected) in cases)
        {
            var course = new CourseSample(1, "Course") { StartDate = start, EndDate = end };
            Equal<(string?, bool)>((expected, expected is not null), CourseSemester.Classify(course));
        }
        return Task.CompletedTask;
    }

    private static DateTimeOffset AtSchoolTime(int year, int month, int day, int hour = 0, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.FromHours(8));
}
