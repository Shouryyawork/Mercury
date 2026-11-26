using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Foldwell.AI;

internal static class AiProcess
{
    internal static async Task RunAsync(string executable, IEnumerable<string> args, bool quiet,
        IProgress<string>? progress, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!File.Exists(executable)) throw new FileNotFoundException("A local AI runtime is missing. Reinstall Mercury.", executable);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var job = CreateKillOnCloseJob();
        using var process = Start(start);
        if (!process.HasExited && !AssignProcessToJobObject(job, process.SafeHandle))
        {
            var error = Marshal.GetLastWin32Error();
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
                throw new Win32Exception(error, "Mercury could not set up automatic AI worker cleanup.");
            }
        }
        using var cancel = cancellation.Register(job.Dispose);
        if (quiet)
        {
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = ReadProgressAsync(process, progress);
        await process.WaitForExitAsync();
        await stdout;
        var errorText = (await stderr).Trim();
        cancellation.ThrowIfCancellationRequested();
        if (process.ExitCode is unchecked((int)0xC0000428) or unchecked((int)0xC0E90002))
            throw SecurityBlock();
        if (process.ExitCode != 0)
            throw new IOException(errorText.Length == 0 ? $"The local worker exited with code {process.ExitCode}."
                : errorText.Length > 1500 ? errorText[..1500] : errorText);
    }

    private static Process Start(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new IOException("The local AI worker could not start."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 577 or 1260 or 4551)
        {
            throw SecurityBlock(ex);
        }
    }

    private static IOException SecurityBlock(Exception? cause = null) => new(
        "Windows Application Control blocked the local AI worker. This PC needs a Mercury release that Windows trusts.", cause);

    private static async Task ReadProgressAsync(Process process, IProgress<string>? progress)
    {
        while (await process.StandardOutput.ReadLineAsync() is { } line)
            if (line.Length > 0) progress?.Report(line.Length > 200 ? line[..200] : line);
    }

    private static SafeFileHandle CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var settings = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(job, 9, ref settings, (uint)Marshal.SizeOf<ExtendedLimits>()))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose();
            throw new Win32Exception(error);
        }
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        internal uint ActiveProcessLimit;
        internal UIntPtr Affinity;
        internal uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        internal BasicLimits Basic;
        internal IoCounters Io;
        internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits settings, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
