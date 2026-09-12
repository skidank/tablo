using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TabloTV.Core;

/// <summary>
/// Ties a child process's lifetime to this one's, so it cannot outlive us.
///
/// <para>A remux can run for a while, and the cooperative cancellation path in
/// <see cref="TabloDownloader.RemuxAsync"/> only covers an exit we actually
/// observe. Close the app mid-remux — or kill it from Task Manager, or lose
/// power — and ffmpeg keeps running headless, still writing an .mp4 nobody is
/// waiting for.</para>
///
/// <para>A Windows Job Object with <c>KILL_ON_JOB_CLOSE</c> solves it at the OS
/// level: the job handle is deliberately never closed, so the kernel closes it
/// when this process dies by any means and terminates everything still assigned
/// to it. Best effort throughout — if any step fails we simply carry on with the
/// pre-existing behaviour.</para>
/// </summary>
internal static class ChildProcessReaper
{
    private static readonly Lock Gate = new();
    private static IntPtr _job = IntPtr.Zero;
    private static bool _initialized;

    internal static void Adopt(Process process)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                if (!_initialized)
                {
                    _initialized = true;
                    _job = CreateJob();
                }
                if (_job == IntPtr.Zero)
                {
                    return;
                }
                AssignProcessToJobObject(_job, process.Handle);
            }
        }
        catch (Exception)
        {
            // No job object: the child simply keeps today's behaviour.
        }
    }

    private static IntPtr CreateJob()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose,
            },
        };

        int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, buffer, (uint)size))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return job;
    }

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
