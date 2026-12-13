using System.Text;
using System.Text.RegularExpressions;

namespace MoodleCourseDownloader.Core;

public enum CourseMaterialCategory { Lecture, Tutorial, Lab, Assignment, Others }

public enum CourseMaterialReviewReason { InsufficientEvidence, ConflictingEvidence }

public readonly record struct CourseMaterialClassification(
    CourseMaterialCategory Category, CourseMaterialReviewReason? ReviewReason = null);

[Flags]
public enum CourseMaterialEvidence
{
    None = 0, ActivityTitle = 1, FileName = 2, CourseConvention = 4, SectionName = 8, FolderName = 16,
    Cst210LabFileName = 32
}

public readonly record struct CourseMaterialAssessment(
    CourseMaterialClassification Classification, CourseMaterialEvidence Evidence, string? FolderName = null);

public static class CourseMaterialClassifier
{
    private const RegexOptions RuleOptions = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    private static readonly Regex Separators = new(@"[\s_\p{Pd}.]+", RuleOptions);
    private static readonly Regex ReferenceTitle = new(
        @"\b(?:(?:course\s+)?syllabus|course\s+(?:info(?:rmation)?|outline|summary|plan)|teaching\s+plan|" +
        @"time\s*table|replacement\s+class(?:es)?|(?:important\s+)?notice|seating\s+(?:no|plan)|" +
        @"exam\s+(?:coverage|strategy|schedule)|list\s+of\s+formulas?|presentation\s+(?:date|schedule)|" +
        @"additional\s+reading|installation\s+guide)\b|" +
        @"^(?:revision\b|appendix\s+[a-z0-9]\b|javafx\s+installation$|sample\s+hci\s+paper$|macc\s+act\s+[0-9]{4}$)|" +
        @"课程(?:大纲|介绍|说明)|通知|座位表",
        RuleOptions);

    private static readonly (CourseMaterialCategory Category, Regex Pattern)[] Names =
    [
        (CourseMaterialCategory.Lecture, new(@"\b(?:(?:solutions?|code)\s*)?lectures?(?:\b|[0-9])|\bclass\s+notes?\b|讲义|课堂笔记|授课幻灯片", RuleOptions)),
        (CourseMaterialCategory.Tutorial, new(@"\b(?:solutions?\s*)?tutorials?(?:\b|[0-9])|\bexercises?\b|习题|练习|辅导课", RuleOptions)),
        (CourseMaterialCategory.Lab, new(@"\b(?:solutions?\s*)?labs?(?:\b|[0-9])|\blaborator(?:y|ies)\b|实验|上机", RuleOptions)),
        (CourseMaterialCategory.Assignment, new(@"\b(?:assignments?|course\s*work|homework)(?:\b|[0-9])|" +
            @"\b(?:group|final|individual|team)\s+project\b|\b(?:group\s+video|individual\s+vlog)\s+submission\b|作业|课程设计", RuleOptions))
    ];

    public static CourseMaterialClassification Classify(string courseName, MoodleCourseItem activity,
        string sectionName, string? originalFileName) => Assess(courseName, activity, sectionName, originalFileName).Classification;

    public static CourseMaterialAssessment Assess(string courseName, MoodleCourseItem activity,
        string sectionName, string? originalFileName, IReadOnlyList<string>? subfolders = null)
    {
        string title = activity.IsFolder ? string.Empty : Normalize(activity.Name);
        string course = Normalize(courseName);
        string section = Normalize(sectionName);
        string file = Normalize(originalFileName is null ? null :
            Path.GetFileNameWithoutExtension(originalFileName.Replace('\\', '/')));
        // The CST301 weekly wrap-ups contain both the words Lecture and Tutorial, but the audited
        // source course puts them (and its course overview/self-learning note) in Lecture.
        if (IsCourse(course, "cst301") && IsCst301Lecture(file.Length == 0 ? title : file))
            return new(new(CourseMaterialCategory.Lecture), CourseMaterialEvidence.CourseConvention |
                (file.Length == 0 ? CourseMaterialEvidence.ActivityTitle : CourseMaterialEvidence.FileName));
        CourseMaterialCategory[] titleTypes = ExplicitTypes(title).ToArray();
        CourseMaterialCategory[] fileTypes = ExplicitTypes(file).ToArray();
        if (IsCourse(course, "cst210") && titleTypes is [CourseMaterialCategory.Tutorial] &&
            fileTypes is [CourseMaterialCategory.Lab] && Matches(file, @"^(?:solutions?\s*)?lab\s*[0-9]+\b"))
            return new(new(CourseMaterialCategory.Lab), CourseMaterialEvidence.Cst210LabFileName);

        CourseMaterialEvidence evidence = CourseMaterialEvidence.None;
        if (titleTypes.Length > 0)
            evidence |= CourseMaterialEvidence.ActivityTitle;
        if (fileTypes.Length > 0)
            evidence |= CourseMaterialEvidence.FileName;
        if (evidence != CourseMaterialEvidence.None)
            return new(Resolve(titleTypes.Concat(fileTypes).Distinct().ToArray()), evidence);

        if (activity.IsFolder)
        {
            // Start with the closest labelled folder before falling back to the enclosing Moodle section.
            foreach (string folder in (subfolders ?? []).Reverse().Append(activity.Name))
            {
                string normalized = Normalize(folder);
                CourseMaterialCategory[] folderTypes = SectionType(normalized) is { } exact ? [exact] :
                    ExplicitTypes(normalized).ToArray();
                if (folderTypes.Length > 0)
                    return new(Resolve(folderTypes), CourseMaterialEvidence.FolderName, folder);
            }
        }

        CourseMaterialCategory?[] contextualTypes =
        [
            CourseConvention(course, title, section, activity.Id),
            CourseConvention(course, file, section, activity.Id),
            SectionType(section)
        ];
        if (contextualTypes[0].HasValue || contextualTypes[1].HasValue)
            evidence |= CourseMaterialEvidence.CourseConvention;
        if (contextualTypes[2].HasValue)
            evidence |= CourseMaterialEvidence.SectionName;
        return new(Resolve(contextualTypes.OfType<CourseMaterialCategory>().Distinct().ToArray()), evidence);
    }

    private static CourseMaterialClassification Resolve(CourseMaterialCategory[] types) => types.Length switch
    {
        1 => new(types[0]),
        0 => new(CourseMaterialCategory.Others, CourseMaterialReviewReason.InsufficientEvidence),
        _ => new(CourseMaterialCategory.Others, CourseMaterialReviewReason.ConflictingEvidence)
    };

    private static IEnumerable<CourseMaterialCategory> ExplicitTypes(string name)
    {
        if (ReferenceTitle.IsMatch(name))
        {
            yield return CourseMaterialCategory.Others;
            yield break;
        }

        foreach (var (category, pattern) in Names)
            if (pattern.IsMatch(name))
                yield return category;
    }

    private static CourseMaterialCategory? CourseConvention(string course, string name, string section, long activityId)
    {
        if (IsCourse(course, "cys101") || IsCourse(course, "cys103") || IsCourse(course, "cys104") ||
            IsCourse(course, "introduction of software engineering"))
        {
            if (Matches(name, @"^(?:correction[!:\s]+)?chapter\s*[0-9]+\b") ||
                (IsCourse(course, "cys103") && Matches(name, @"^extra notes?\b")))
                return CourseMaterialCategory.Lecture;
        }
        if (IsCourse(course, "dmt212") && Matches(section, @"^(?:ch|chapter)\s*[0-9]+\b") &&
            Matches(name, @"^slides?(?:\s*\(part\s*[0-9]+\))?$"))
            return CourseMaterialCategory.Lecture;

        if ((IsCourse(course, "integrity & anti corruption") && Matches(name, @"^module\s*[0-9]+$")) ||
            (IsCourse(course, "mpu1 1 i") && Matches(name, @"^lesson\s*[0-9]+\b")))
            return CourseMaterialCategory.Lecture;

        if (IsCourse(course, "cst207") && Matches(name, @"^(?:cst207\s+)?project group allocation list$"))
            return CourseMaterialCategory.Assignment;

        if (!IsCourse(course, "cys203"))
            return null;
        if (name == "normal pd theory")
            return CourseMaterialCategory.Lecture;
        if (Matches(name, @"^(?:questions on (?:bpd|ppd|npd)|q[0-9]+(?:\s*,\s*q[0-9]+)+ of normal distribution)$"))
            return CourseMaterialCategory.Tutorial;

        // The reference note is specific to the audited Moodle activity.
        if (name is "normal pd table" or "summary of pd" ||
            (activityId == 761171 && name == "multiple linear regression"))
            return CourseMaterialCategory.Others;
        return null;
    }

    private static CourseMaterialCategory? SectionType(string section) => section switch
    {
        "lecture" or "lectures" or "lecture notes" or "lecture slides" or "讲义" => CourseMaterialCategory.Lecture,
        "tutorial" or "tutorials" or "exercises" or "tutorial and exercises" or "习题" => CourseMaterialCategory.Tutorial,
        "lab" or "labs" or "lab notes" or "lab materials" or "实验资料" => CourseMaterialCategory.Lab,
        "assignment" or "assignments" or "coursework" or "作业" => CourseMaterialCategory.Assignment,
        "coursework marks" => CourseMaterialCategory.Others,
        _ => null
    };

    internal static bool IsCst301Course(string course) => IsCourse(Normalize(course), "cst301");

    private static bool IsCst301Lecture(string name) => Matches(name,
        @"^week\s*[0-9]+\s+conclusion(?:\s+after\s+lecture\s+and\s+tutorial)?$") ||
        Matches(name, @"^chapter\s*0\s+about\s+the\s+course$") ||
        Matches(name, @"^self\s*learning\s+foundation\s+of\s+floating\s+point\s+number$");

    private static bool IsCourse(string value, string name) =>
        value == name || value.StartsWith(name + " ", StringComparison.Ordinal);

    private static bool Matches(string value, string pattern) => Regex.IsMatch(value, pattern, RuleOptions);

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        try { value = value.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { } // Keep usable characters if a name contains invalid UTF-16.
        return Separators.Replace(value.Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase), " ")
            .Trim().ToLowerInvariant();
    }
}
