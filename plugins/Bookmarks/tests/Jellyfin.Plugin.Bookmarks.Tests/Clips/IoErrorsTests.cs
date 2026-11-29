using System;
using System.IO;
using Jellyfin.Plugin.Bookmarks.Clips;
using Xunit;

namespace Jellyfin.Plugin.Bookmarks.Tests.Clips;

/// <summary>
/// "Already exists" and "disk full" read from an <see cref="IOException"/> as Windows reports them (a Win32 HRESULT) and
/// as .NET reports them on Linux and macOS (the raw errno), on every operating system.
/// </summary>
public sealed class IoErrorsTests
{
    [Theory]
    [InlineData(unchecked((int)0x80070050), true)] // ERROR_FILE_EXISTS
    [InlineData(unchecked((int)0x800700B7), true)] // ERROR_ALREADY_EXISTS
    [InlineData(17, true)] // EEXIST
    [InlineData(28, false)] // ENOSPC
    [InlineData(unchecked((int)0x80070020), false)] // a sharing violation
    public void AlreadyExists_IsKnownOnWindowsAndLinux(int hresult, bool exists)
    {
        Assert.Equal(exists, IoErrors.IsAlreadyExists(new IOException("The file exists.", hresult)));

        // Only an IOException says it: another exception with the same number doesn't.
        Assert.False(IoErrors.IsAlreadyExists(new InvalidOperationException("17") { HResult = hresult }));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070070), true)] // ERROR_DISK_FULL
    [InlineData(unchecked((int)0x80070027), true)] // ERROR_HANDLE_DISK_FULL
    [InlineData(28, true)] // ENOSPC
    [InlineData(122, true)] // EDQUOT, Linux
    [InlineData(69, true)] // EDQUOT, macOS
    [InlineData(17, false)] // EEXIST
    [InlineData(unchecked((int)0x80070005), false)] // access denied
    [InlineData(null, false)]
    public void DiskFull_IsKnownOnWindowsAndLinux(int? hresult, bool full)
        => Assert.Equal(full, IoErrors.IsDiskFull(hresult));
}
