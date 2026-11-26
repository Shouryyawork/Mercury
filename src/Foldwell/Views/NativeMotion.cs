using System.Runtime.InteropServices;

namespace Foldwell.Views;

internal static partial class NativeMotion
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Offset(double X, double Y);

    internal static unsafe void Drift(Span<Offset> points, double seconds)
    {
        fixed (Offset* buffer = points)
            Drift(buffer, (nuint)points.Length, seconds);
    }

    internal static unsafe double SampleMeter(Span<double> history, double peak, double prior)
    {
        fixed (double* buffer = history)
            return SampleMeter(buffer, (nuint)history.Length, peak, prior);
    }

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_graph_drift")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static unsafe partial void Drift(Offset* output, nuint count, double seconds);

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_meter_sample")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static unsafe partial double SampleMeter(double* history, nuint count, double peak, double prior);
}
