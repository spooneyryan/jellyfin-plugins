using System;
using System.IO;

namespace Jellyfin.Plugin.Bookmarks.Clips;

/// <summary>
/// Reads what an <see cref="IOException"/> says on every operating system Jellyfin runs on.
/// </summary>
/// <remarks>
/// On Windows an <see cref="IOException"/>'s <see cref="Exception.HResult"/> is a Win32 error as an HRESULT
/// (<c>0x8007xxxx</c>, a negative number); on Linux and macOS .NET puts the raw <c>errno</c> there (a small positive
/// number). The two never overlap, so both are accepted everywhere, which also lets the Windows test run check the Linux
/// values.
/// </remarks>
internal static class IoErrors
{
    /// <summary><c>ERROR_FILE_EXISTS</c> as an HRESULT.</summary>
    public const int WindowsFileExists = unchecked((int)0x80070050);

    /// <summary><c>ERROR_ALREADY_EXISTS</c> as an HRESULT.</summary>
    public const int WindowsAlreadyExists = unchecked((int)0x800700B7);

    /// <summary><c>ERROR_DISK_FULL</c> as an HRESULT.</summary>
    public const int WindowsDiskFull = unchecked((int)0x80070070);

    /// <summary><c>ERROR_HANDLE_DISK_FULL</c> as an HRESULT.</summary>
    public const int WindowsHandleDiskFull = unchecked((int)0x80070027);

    /// <summary><c>EEXIST</c> (Linux and macOS).</summary>
    public const int UnixAlreadyExists = 17;

    /// <summary><c>ENOSPC</c> (Linux and macOS).</summary>
    public const int UnixNoSpace = 28;

    /// <summary><c>EDQUOT</c> on Linux: the user's disk quota is used up, which for a clip is the same as a full disk.</summary>
    public const int LinuxQuotaExceeded = 122;

    /// <summary><c>EDQUOT</c> on macOS.</summary>
    public const int MacQuotaExceeded = 69;

    /// <summary>
    /// Whether an exception says the destination exists already: <c>ERROR_FILE_EXISTS</c> or <c>ERROR_ALREADY_EXISTS</c>
    /// on Windows, <c>EEXIST</c> elsewhere.
    /// </summary>
    /// <param name="exception">The exception.</param>
    /// <returns>Whether it does.</returns>
    public static bool IsAlreadyExists(Exception exception)
        => exception is IOException && exception.HResult is WindowsFileExists or WindowsAlreadyExists or UnixAlreadyExists;

    /// <summary>
    /// Whether an <see cref="IOException"/>'s <c>HResult</c> is a full disk: <c>ERROR_DISK_FULL</c> or
    /// <c>ERROR_HANDLE_DISK_FULL</c> on Windows, <c>ENOSPC</c> or <c>EDQUOT</c> elsewhere.
    /// </summary>
    /// <param name="hresult">The <c>HResult</c>.</param>
    /// <returns>Whether it is one.</returns>
    public static bool IsDiskFull(int? hresult)
        => hresult is WindowsDiskFull or WindowsHandleDiskFull or UnixNoSpace or LinuxQuotaExceeded or MacQuotaExceeded;
}
