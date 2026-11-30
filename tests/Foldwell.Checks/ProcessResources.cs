using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Foldwell.Checks;

internal static class ProcessResources
{
    internal static string Memory(Process process)
    {
        process.Refresh();
        var size = (uint)Marshal.SizeOf<MemoryCounters>();
        var counters = new MemoryCounters { Size = size };
        var privateWorkingSet = GetProcessMemoryInfo(process.SafeHandle, ref counters, size)
            ? $"{counters.PrivateWorkingSet / 1048576d:F2} MiB" : "unavailable";
        return $"working set {process.WorkingSet64 / 1048576d:F2} MiB · private working set {privateWorkingSet} · " +
            $"private commit {process.PrivateMemorySize64 / 1048576d:F2} MiB";
    }

    internal static int? ParentId(Process process)
    {
        try
        {
            return NtQueryInformationProcess(process.SafeHandle, 0, out var info,
                (uint)Marshal.SizeOf<ProcessInformation>(), out _) == 0 ? (int)info.ParentId : null;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal nint ExitStatus, PebAddress, AffinityMask, BasePriority, ProcessId, ParentId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        internal uint Size, PageFaultCount;
        internal nuint PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool, NonPagedPool;
        internal nuint Pagefile, PeakPagefile, PrivateCommit, PrivateWorkingSet;
        internal ulong SharedCommit;
    }

    [DllImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, ref MemoryCounters counters, uint size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, uint kind,
        out ProcessInformation information, uint size, out uint returned);
}
