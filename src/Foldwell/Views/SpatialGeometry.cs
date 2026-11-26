using System.Runtime.InteropServices;
using System.Windows;

namespace Foldwell.Views;

[Flags]
internal enum ResizeEdges { None = 0, Left = 1, Right = 2, Top = 4, Bottom = 8 }

internal static partial class SpatialGeometry
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Bounds(double X, double Y, double Width, double Height)
    {
        internal Bounds(Rect rect) : this(rect.X, rect.Y, rect.Width, rect.Height) { }
        internal Rect Rect => new(X, Y, Width, Height);
    }

    internal static Rect Place(Rect original, Vector delta, ResizeEdges edges, double minWidth, double minHeight) =>
        Place(new Bounds(original), delta.X, delta.Y, (int)edges, Math.Min(original.Width, minWidth), Math.Min(original.Height, minHeight)).Rect;

    internal static Rect FitImage(Rect original, double aspect, double border) => FitImage(new Bounds(original), aspect, border).Rect;

    internal static unsafe Rect[] WrapBands(IReadOnlyList<Rect> cards, Vector origin, double lineWidth, double minimumColumn, double lineHeight)
    {
        if (cards.Count == 0) return [];
        Span<Bounds> buffer = cards.Count <= 256 ? stackalloc Bounds[cards.Count] : new Bounds[cards.Count];
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            buffer[i] = new Bounds(card.X - origin.X, card.Y - origin.Y, card.Width, card.Height);
        }
        int count;
        fixed (Bounds* start = buffer)
            count = (int)WrapBands(start, (nuint)buffer.Length, lineWidth, minimumColumn, lineHeight);
        var result = new Rect[count];
        for (var i = 0; i < count; i++) result[i] = buffer[i].Rect;
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct EditRange(nuint Start, nuint Removed, nuint Inserted);

    internal static unsafe SourceEdit DiffText(string before, string after)
    {
        fixed (char* previous = before, next = after)
        {
            var range = DiffText(previous, (nuint)before.Length, next, (nuint)after.Length);
            var start = (int)range.Start;
            return new SourceEdit(start, before.Substring(start, (int)range.Removed), after.Substring(start, (int)range.Inserted));
        }
    }

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_place")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static partial Bounds Place(Bounds original, double dx, double dy, int edges, double minWidth, double minHeight);

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_fit_image")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static partial Bounds FitImage(Bounds original, double aspect, double border);

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_wrap_bands")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static unsafe partial nuint WrapBands(Bounds* buffer, nuint count, double lineWidth, double minimumColumn, double lineHeight);

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_text_edit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static unsafe partial EditRange DiffText(char* before, nuint beforeLength, char* after, nuint afterLength);
}
