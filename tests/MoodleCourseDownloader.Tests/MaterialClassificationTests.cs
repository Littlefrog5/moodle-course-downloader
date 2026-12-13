using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.CourseMaterialCategory;

internal static partial class Program
{
    private static Task MaterialNames()
    {
        Equal(new(Lecture), Material("Counting techniques class notes"));
        Equal(new(Lecture), Material("Week 8", "Lecture 08.pdf"));
        Equal(new(Lecture), Material("Solution Lecture12"));
        Equal(new(Tutorial), Material("SolutionTutorial3"));
        Equal(new(Tutorial), Material("Poisson Exercise Q6 & Q8"));
        Equal(new(Tutorial), Material("Answers for exercises"));
        Equal(new(Tutorial), Material("Tutorial 3 solutions"));
        Equal(new(Lab), Material("Solution Lab2"));
        Equal(new(Lab), Material("Ｌａｂ０２", "02.pdf"));
        Equal(new(Assignment), Material("Group Assignment"));
        Equal(new(Assignment), Material("COVER PAGE TEMPLATE FOR GROUP VIDEO SUBMISSION"));
        Equal(new(Others), Material("Course Syllabus"));
        Equal(new(Others), Material("Final Project Presentation Date and time"));
        Equal(new(Others), Material("JavaFx Installation"));
        Equal(new(Others), Material("Sample HCI Paper"));
        Equal(new(Others), Material("MACC Act 2009"));
        Equal(new(Others), Material("实验课补课通知"));
        return Task.CompletedTask;
    }

    private static Task MaterialContext()
    {
        Equal(new(Lecture), Material("Chapter 1 - Introduction", course: "CYS101 Introduction to Cyber Security"));
        Equal(new(Lecture), Material("Correction! Chapter 3 Note_Page 20", course: "CYS103 Linear Algebra"));
        Equal(new(Lecture), Material("Chapter 4 complete", course: "CYS104 Discrete Mathematics"));
        Equal(new(Tutorial), Material("Exercise - Chapter 1", course: "CYS101 Network Security"));
        Equal(new(Lecture), Material("Slide (Part 2)", course: "DMT212 HCI", section: "Ch2: Cognitive and Emotion"));
        Equal(new(Lecture), Material("Lesson 9 - Berjual", course: "MPU1.1-I BAHASA MELAYU KOMUNIKASI 2"));
        Equal(new(Lecture), Material("Module 5", course: "Integrity &amp; Anti-Corruption"));
        Equal(new(Lecture), Material("CHAPTER 1 INTRODUCTION-26-04", course: "Introduction of Software Engineering"));
        Equal(new(Assignment), Material("CST207 Project Group Allocation List", course: "CST207 Algorithms"));
        Equal(new(Assignment), Material("Cover Page and Declaration (for Report)", section: "Coursework"));
        Equal(new(Lab), Material("Packet capture", section: "Lab Notes"));
        Equal(new(Tutorial), Material("Packet capture", "Tutorial 2.pdf", section: "Lab Notes"));
        Equal(new(Others), Material("Group 1", course: "CYS203 Probability and Statistics", section: "Coursework Marks"));
        Equal(new(Tutorial), Material("Q9, Q11, Q12 of Normal distribution", course: "CYS203 Probability and Statistics"));
        Equal(new(Others), Material("Multiple linear regression", course: "CYS203 Probability and Statistics", id: 761171));
        return Task.CompletedTask;
    }

    private static Task MaterialUncertain()
    {
        var insufficient = new CourseMaterialClassification(Others, CourseMaterialReviewReason.InsufficientEvidence);
        var conflicting = new CourseMaterialClassification(Others, CourseMaterialReviewReason.ConflictingEvidence);
        Equal(insufficient, Material("Week 8", "wk8.pdf", course: "CST301 Computer Composition"));
        Equal(insufficient, Material("Counting Techniques", section: "Week 1", course: "CYS203 Probability"));
        Equal(insufficient, Material("Binomial PD examples", course: "CYS203 Probability"));
        Equal(insufficient, Material("Independent sets with answers", course: "CYS203 Probability"));
        Equal(insufficient, Material("Multiple linear regression", course: "CYS203 Probability", id: 761172));
        Equal(insufficient, Material("Chapter 4", course: "An unseen course"));
        Equal(insufficient, Material("An example", "Lecture/An example.pdf"));
        Equal(insufficient, Material("Slide", course: "DMT212 HCI", section: "Week 2"));
        Equal(insufficient, Material("Packet capture", section: "Lecture and Tutorial"));
        Equal(conflicting, Material("Lecture 1", "Tutorial 1.pdf", section: "Lectures"));
        Equal(conflicting, Material("Lab 2 and Tutorial 2"));
        Equal(conflicting, Material("Course Syllabus", "Lab 1.pdf"));
        return Task.CompletedTask;
    }

    private static Task MaterialCst210LabNames()
    {
        (string title, string original)[] examples =
        [
            ("Tutorial 1", "Lab1.pdf"), ("Solution Tutorial 1", "Solution lab1.pdf"),
            ("Tutorial 2", "Lab 2.pdf"), ("Tutorial 03", "Lab3.pdf")
        ];
        foreach (var (title, original) in examples)
        {
            var assessment = CourseMaterialClassifier.Assess("CST210 OOP-Java", BatchItem(10) with { Name = title }, "Week 1", original);
            Equal(new(Lab), assessment.Classification);
            Equal(CourseMaterialEvidence.Cst210LabFileName, assessment.Evidence);
            Equal(new(Others, CourseMaterialReviewReason.ConflictingEvidence), Material(title, original, "Another course"));
        }
        Equal(new(Tutorial), Material("Tutorial 03", "Tutorial 3 Solution.pdf", "CST210 OOP-Java"));
        return Task.CompletedTask;
    }

    private static CourseMaterialClassification Material(string title, string? originalFileName = null,
        string course = "Test course", string section = "Week 1", long id = 10) =>
        CourseMaterialClassifier.Classify(course, BatchItem(id) with { Name = title }, section, originalFileName);
}
