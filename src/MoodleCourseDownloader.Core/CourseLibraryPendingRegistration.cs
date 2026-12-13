using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MoodleCourseDownloader.Core;

internal readonly record struct CourseLibraryFileIdentity(
    uint VolumeSerialNumber,
    uint FileIndexHigh,
    uint FileIndexLow)
{
    internal bool IsValid => FileIndexHigh != 0 || FileIndexLow != 0;

    internal static bool TryRead(FileStream stream, out CourseLibraryFileIdentity identity)
    {
        identity = default;
        if (!OperatingSystem.IsWindows() ||
            !GetFileInformationByHandle(stream.SafeFileHandle, out ByHandleFileInformation information))
            return false;

        identity = new(information.VolumeSerialNumber, information.FileIndexHigh, information.FileIndexLow);
        return identity.IsValid;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal uint FileAttributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }
}

internal sealed record CourseLibraryPendingRegistration(
    Guid Id,
    string Key,
    long CourseId,
    CourseMaterialCategory AutomaticCategory,
    string CategoryId,
    string Directory,
    string TargetPath,
    CourseLibraryTransferMode Mode,
    bool PrefixDownloadWeek,
    CourseLibraryFileRecord? PreviousFile,
    CourseDownloadedPath? PreviousTemporary,
    string? BaselineSha256,
    CourseLibraryFileRecord IntendedRecord,
    string StagedPath,
    CourseLibraryFileIdentity StagedIdentity,
    CourseLibraryFileIdentity? PreviousFileIdentity,
    string? BackupPath);
