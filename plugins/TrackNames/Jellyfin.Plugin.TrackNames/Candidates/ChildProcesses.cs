using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.TrackNames.Files;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.TrackNames.Candidates;

/// <summary>
/// Ends the programs Track Names runs (ffmpeg, ffprobe, mkvpropedit) with the server, however the server ends. On
/// Windows each is put in one job object made to kill its processes when its last handle closes
/// (<c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>); the handle is never closed, so the system closes it when the server's
/// process ends, a crash or a kill included, and an ffmpeg writing a copy ends with it rather than writing on. On
/// Linux .NET has no way to give a child <c>PR_SET_PDEATHSIG</c> (it must be set in the child between its fork and its
/// exec): an ffmpeg can outlive a killed server there until it ends on its own, and the next start's recovery waits for
/// a copy still being written before deleting it.
/// </summary>
internal static class ChildProcesses
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;

    private static readonly Lazy<SafeFileHandle?> Job = new(Create);

    /// <summary>
    /// Puts a started process in the job (Windows); nothing elsewhere, or when the system refuses it.
    /// </summary>
    /// <param name="process">The process, just started.</param>
    /// <returns>Whether it ends with the server.</returns>
    public static bool Bind(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsWindows() || Job.Value is not { IsInvalid: false } job)
        {
            return false;
        }

        try
        {
            return NativeMethods.AssignProcessToJobObject(job, process.SafeHandle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            // Exited already, or not a system that has job objects.
            return false;
        }
    }

    private static SafeFileHandle? Create()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid)
            {
                return null;
            }

            var limits = new NativeMethods.JobObjectExtendedLimitInformation { LimitFlags = KillOnJobClose };
            if (!NativeMethods.SetInformationJobObject(job, ExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf<NativeMethods.JobObjectExtendedLimitInformation>()))
            {
                job.Dispose();
                return null;
            }

            return job;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}
