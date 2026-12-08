using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.TrackNames.Files;

/// <summary>
/// The system calls of the file checks: a folder's free space, which is right for a volume mounted into a folder too
/// (where <see cref="System.IO.DriveInfo"/> takes the drive letter's), and a file's count of hard links (Windows'
/// <c>GetFileInformationByHandle</c>, Linux's <c>statx</c>). Never called with a device or network path
/// (<see cref="WritePaths.CheckForm"/>). And the durable saves of the plugin's own files (<see cref="DurableFiles"/>): a
/// move that returns once it is on the disk (Windows' <c>MoveFileExW</c> with <c>MOVEFILE_WRITE_THROUGH</c>), and a
/// folder's entries flushed (Linux's <c>open</c>, <c>fsync</c> and <c>close</c>). And the job object that ends the
/// server's ffmpeg and ffprobe with it on Windows (<see cref="Candidates.ChildProcesses"/>).
/// </summary>
internal static class NativeMethods
{
    /// <summary>
    /// <c>GetDiskFreeSpaceExW</c>: the free space of the volume a folder is on.
    /// </summary>
    /// <param name="directoryName">A folder on the volume, with a trailing backslash.</param>
    /// <param name="freeBytesAvailableToCaller">The bytes the server's account may still write.</param>
    /// <param name="totalNumberOfBytes">The bytes the account may use in all.</param>
    /// <param name="totalNumberOfFreeBytes">The volume's free bytes.</param>
    /// <returns>Whether it worked.</returns>
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailableToCaller, out ulong totalNumberOfBytes, out ulong totalNumberOfFreeBytes);

    /// <summary>
    /// <c>GetFileInformationByHandle</c>: an open file's information, its count of hard links among it.
    /// </summary>
    /// <param name="file">The open file.</param>
    /// <param name="information">The information.</param>
    /// <returns>Whether it worked.</returns>
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    /// <summary>
    /// Linux's <c>statx</c>: a file's status; <c>stx_nlink</c> (its count of hard links) is the 32 bits at offset 16 of
    /// the buffer on every architecture.
    /// </summary>
    /// <param name="directory">The folder a relative path is read from: <c>AT_FDCWD</c> (-100).</param>
    /// <param name="path">The file.</param>
    /// <param name="flags">0: a link is followed.</param>
    /// <param name="mask">What is asked: <c>STATX_NLINK</c> (4).</param>
    /// <param name="buffer">The 256-byte <c>struct statx</c>.</param>
    /// <returns>0 when it worked.</returns>
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    public static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] buffer);

    /// <summary>
    /// <c>MoveFileExW</c>: moves a file, here over another (<c>MOVEFILE_REPLACE_EXISTING</c>, 1) and not returning until
    /// the move is on the disk (<c>MOVEFILE_WRITE_THROUGH</c>, 8).
    /// </summary>
    /// <param name="existingFileName">The file.</param>
    /// <param name="newFileName">Where it goes.</param>
    /// <param name="flags">The flags.</param>
    /// <returns>Whether it worked.</returns>
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool MoveFileEx(string existingFileName, string newFileName, uint flags);

    /// <summary>
    /// Linux's <c>open</c>, for a folder here (<c>O_RDONLY</c>, 0).
    /// </summary>
    /// <param name="path">The folder.</param>
    /// <param name="flags">The flags.</param>
    /// <returns>The descriptor, or -1.</returns>
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    public static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    /// <summary>
    /// Linux's <c>fsync</c>: a descriptor's data and entries flushed to the disk.
    /// </summary>
    /// <param name="descriptor">The descriptor.</param>
    /// <returns>0 when it worked.</returns>
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    public static extern int Fsync(int descriptor);

    /// <summary>
    /// Linux's <c>close</c>.
    /// </summary>
    /// <param name="descriptor">The descriptor.</param>
    /// <returns>0 when it worked.</returns>
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    public static extern int Close(int descriptor);

    /// <summary>
    /// <c>GetProcessIoCounters</c>: the bytes a process has read and written so far, for a long run's progress.
    /// </summary>
    /// <param name="process">The process.</param>
    /// <param name="counters">The counters.</param>
    /// <returns>Whether it worked.</returns>
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessIoCounters(Microsoft.Win32.SafeHandles.SafeProcessHandle process, out IoCounters counters);

    /// <summary>
    /// Linux's <c>link</c>: a second name for a file (the MP4 swap's <c>.tnbak</c>, so the original name never goes
    /// missing).
    /// </summary>
    /// <param name="existing">The file.</param>
    /// <param name="newPath">The new name.</param>
    /// <returns>0 when it worked.</returns>
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    public static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string newPath);

    /// <summary>
    /// Linux's <c>chown</c>: a file's owner and group (-1 keeps one).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="owner">The user id.</param>
    /// <param name="group">The group id.</param>
    /// <returns>0 when it worked.</returns>
    [DllImport("libc", EntryPoint = "chown", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    public static extern int Chown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int owner, int group);

    /// <summary>
    /// <c>CreateJobObjectW</c>: a job object, unnamed here; its processes are killed when its last handle closes (with
    /// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>), which the system does when the server ends, however it ends.
    /// </summary>
    /// <param name="attributes">Null: the default security.</param>
    /// <param name="name">Null: unnamed.</param>
    /// <returns>The job's handle; invalid when it failed.</returns>
    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static extern SafeFileHandle CreateJobObject(System.IntPtr attributes, string? name);

    /// <summary>
    /// <c>SetInformationJobObject</c> with <c>JobObjectExtendedLimitInformation</c> (9).
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="informationClass">9.</param>
    /// <param name="information">The limits.</param>
    /// <param name="length">Their size.</param>
    /// <returns>Whether it worked.</returns>
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref JobObjectExtendedLimitInformation information, uint length);

    /// <summary>
    /// <c>AssignProcessToJobObject</c>: a process into a job.
    /// </summary>
    /// <param name="job">The job.</param>
    /// <param name="process">The process.</param>
    /// <returns>Whether it worked.</returns>
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AssignProcessToJobObject(SafeFileHandle job, Microsoft.Win32.SafeHandles.SafeProcessHandle process);

    /// <summary>
    /// <c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c> (with its <c>JOBOBJECT_BASIC_LIMIT_INFORMATION</c> inline).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct JobObjectExtendedLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public System.UIntPtr MinimumWorkingSetSize;
        public System.UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public System.UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public IoCounters IoInfo;
        public System.UIntPtr ProcessMemoryLimit;
        public System.UIntPtr JobMemoryLimit;
        public System.UIntPtr PeakProcessMemoryUsed;
        public System.UIntPtr PeakJobMemoryUsed;
    }

    /// <summary>
    /// <c>IO_COUNTERS</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    /// <summary>
    /// <c>BY_HANDLE_FILE_INFORMATION</c>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
