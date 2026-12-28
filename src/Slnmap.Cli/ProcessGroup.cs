using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Slnmap.Cli;

/// <summary>
/// A started process with everything it starts, which ends when this is disposed. Killing the process tree is not enough on
/// Windows: the tree is walked by parent, and npx is a node whose shell dies with it, so the extractor below that shell is no
/// longer found and goes on. A job object holds them all, and Windows ends them also when slnmap itself is killed.
/// Elsewhere the tree is walked before anything in it is killed, and this holds nothing.
/// </summary>
internal sealed class ProcessGroup : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    private readonly SafeFileHandle? _job;

    private ProcessGroup(SafeFileHandle? job) => _job = job;

    /// <summary>Holds <paramref name="process"/>; call it right after the start, before the process starts others. Where
    /// Windows refuses, the group is empty and killing the tree is what is left.</summary>
    public static ProcessGroup Of(Process process) => new(OperatingSystem.IsWindows() ? JobOf(process) : null);

    public void Dispose() => _job?.Dispose();

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle? JobOf(Process process)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
        try
        {
            if (!job.IsInvalid
                && SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>())
                && AssignProcessToJobObject(job, process.Handle))
            {
                return job;
            }
        }
        catch (InvalidOperationException)
        {
            // It ended before it could be held.
        }

        job.Dispose();
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations;
        public ulong WriteOperations;
        public ulong OtherOperations;
        public ulong ReadBytes;
        public ulong WriteBytes;
        public ulong OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
