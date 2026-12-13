using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed record DeepOrganizeMark(string Key, string SourceSignature, string Note);

public sealed partial class DeepOrganizeRegistry
{
    public const int MaxManualMarks = 5000;

    private sealed record MarkLedger(int Version, string Site, DeepOrganizeScope Scope, DeepOrganizeMark[] Marks);

    private string MarkBase(DeepOrganizeScope scope) => Path.Combine(PrivateDirectory,
        $"marks-{scope.AccountId:N}-{scope.AccountRevision:N}");

    public bool TryReadMarks(DeepOrganizeScope scope, out DeepOrganizeMark[] marks)
    {
        marks = [];
        if (!scope.Valid || !scope.Persistent) return false;
        try
        {
            marks = LoadMarks(scope);
            return true;
        }
        catch (Exception error) when (IsLedgerError(error)) { return false; }
    }

    public bool TryWriteMark(DeepOrganizeScope scope, string key, DeepOrganizeMark? mark, out DeepOrganizeMark[] marks)
    {
        marks = [];
        if (!scope.Valid || !scope.Persistent || key is not { Length: > 0 and <= 2048 } ||
            (mark is not null && (!ValidMark(mark) || mark.Key != key))) return false;
        try
        {
            CourseLibraryFileSystem.CheckDirectory(PrivateDirectory, create: true);
            string lockPath = MarkBase(scope) + ".lock";
            if (CourseLibraryFileSystem.Exists(lockPath)) CourseLibraryFileSystem.EnsureRegularFile(lockPath);
            using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            var current = LoadMarks(scope);
            var next = current.Where(entry => entry.Key != key).ToList();
            if (mark is not null) next.Add(mark);
            if (next.Count > MaxManualMarks) return false;
            var updated = next.ToArray();
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(new MarkLedger(1, MoodleClient.Origin.AbsoluteUri, scope, updated),
                DeepOrganizeProtocol.Json);
            if (plain.Length > MaxLedgerBytes) return false;
            byte[] encrypted = Dpapi.Protect(plain);
            if (encrypted.Length > MaxLedgerBytes) return false;
            WriteAtomic(MarkBase(scope) + ".dpapi", encrypted, replace: true);
            marks = updated;
            return true;
        }
        catch (Exception error) when (IsLedgerError(error)) { return false; }
    }

    private DeepOrganizeMark[] LoadMarks(DeepOrganizeScope scope)
    {
        CourseLibraryFileSystem.CheckDirectory(PrivateDirectory, create: false);
        string target = MarkBase(scope) + ".dpapi";
        if (!CourseLibraryFileSystem.Exists(target)) return [];
        CourseLibraryFileSystem.EnsureRegularFile(target);
        using var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > MaxLedgerBytes) throw new InvalidDataException();
        byte[] encrypted = new byte[(int)stream.Length];
        stream.ReadExactly(encrypted);
        byte[] plain = Dpapi.Unprotect(encrypted);
        if (plain.Length is <= 0 or > MaxLedgerBytes) throw new InvalidDataException();
        var record = JsonSerializer.Deserialize<MarkLedger>(plain, DeepOrganizeProtocol.Json);
        if (record is not { Version: 1, Marks: { Length: <= MaxManualMarks } marks } || record.Scope != scope ||
            record.Site != MoodleClient.Origin.AbsoluteUri || !marks.All(ValidMark) ||
            marks.Select(mark => mark.Key).Distinct(StringComparer.Ordinal).Count() != marks.Length)
            throw new InvalidDataException();
        return marks;
    }

    private static bool ValidMark(DeepOrganizeMark? mark) => mark is
        { Key.Length: > 0 and <= 2048, SourceSignature.Length: 64, Note.Length: <= 513 } &&
        mark.SourceSignature.All(Uri.IsHexDigit);
}
