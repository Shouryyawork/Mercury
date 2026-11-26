using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Foldwell.Storage;

namespace Foldwell.Views;

internal static partial class PlanInk
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Vertex(float X, float Y)
    {
        internal Vertex(Point p) : this((float)p.X, (float)p.Y) { }
        internal Point Point => new(X, Y);
    }

    internal static bool TrySample(Point point, float pressure, InkSample? previous, Rect bounds, out InkSample sample) =>
        Sample(new InkSample((float)point.X, (float)point.Y, pressure), previous.GetValueOrDefault(), previous.HasValue ? 1u : 0u,
            (float)bounds.Left, (float)bounds.Top, (float)bounds.Right, (float)bounds.Bottom, out sample) != 0;

    internal static unsafe StreamGeometry Outline(ReadOnlySpan<InkSample> points, float width, InkTool tool)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
        if (!points.IsEmpty)
        {
            var buffer = ArrayPool<Vertex>.Shared.Rent(points.Length * 6 + 16);
            try
            {
                int written;
                fixed (InkSample* input = points)
                fixed (Vertex* output = buffer)
                    written = (int)Outline(input, (nuint)points.Length, width, (uint)tool, output, (nuint)buffer.Length);
                using var draw = geometry.Open();
                if (written > 0)
                {
                    draw.BeginFigure(buffer[0].Point, isFilled: true, isClosed: true);
                    for (var index = 1; index < written; index++)
                        draw.LineTo(buffer[index].Point, isStroked: false, isSmoothJoin: false);
                }
            }
            finally { ArrayPool<Vertex>.Shared.Return(buffer); }
        }
        geometry.Freeze();
        return geometry;
    }

    internal static unsafe bool Hit(InkStroke stroke, Point from, Point to, float radius)
    {
        fixed (InkSample* points = stroke.Points)
            return Hit(points, (nuint)stroke.Points.Length, stroke.Width, (uint)stroke.Tool, new Vertex(from), new Vertex(to), radius) != 0;
    }

    internal static Color ResolveColor(InkColor color, bool dark) => color switch
    {
        InkColor.Plum => dark ? Color.FromRgb(194, 168, 241) : Color.FromRgb(112, 66, 163),
        InkColor.Blue => dark ? Color.FromRgb(123, 180, 245) : Color.FromRgb(31, 104, 190),
        InkColor.Green => dark ? Color.FromRgb(121, 201, 152) : Color.FromRgb(30, 120, 78),
        InkColor.Coral => dark ? Color.FromRgb(246, 149, 143) : Color.FromRgb(183, 56, 57),
        InkColor.Gold => dark ? Color.FromRgb(247, 207, 104) : Color.FromRgb(161, 106, 18),
        _ => dark ? Color.FromRgb(237, 237, 239) : Color.FromRgb(32, 32, 38)
    };

    internal static SolidColorBrush Brush(InkColor color, InkTool tool, bool dark)
    {
        var brush = new SolidColorBrush(ResolveColor(color, dark))
        {
            Opacity = tool switch { InkTool.Highlighter => dark ? .42 : .31, InkTool.Pencil => .78, _ => 1 }
        };
        brush.Freeze();
        return brush;
    }

    internal static void ExportSvg(PlanDrawing plan, string path)
    {
        var svg = new StringBuilder();
        svg.Append(FormattableString.Invariant($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"{plan.Left:G} {plan.Top:G} {plan.Width:G} {plan.Height:G}\">"));
        svg.Append(FormattableString.Invariant($"<rect x=\"{plan.Left:G}\" y=\"{plan.Top:G}\" width=\"{plan.Width:G}\" height=\"{plan.Height:G}\" fill=\"#ffffff\"/>"));
        foreach (var stroke in plan.Strokes)
        {
            var brush = Brush(stroke.Color, stroke.Tool, dark: false);
            var color = brush.Color;
            var data = Outline(stroke.Points, stroke.Width, stroke.Tool).ToString(CultureInfo.InvariantCulture);
            // WPF's fill-rule prefix is separate from the path syntax in SVG.
            if (data.StartsWith("F1", StringComparison.Ordinal)) data = data[2..];
            svg.Append(FormattableString.Invariant(
                $"<path fill=\"#{color.R:X2}{color.G:X2}{color.B:X2}\" fill-opacity=\"{brush.Opacity:G}\" d=\"{data}\"/>"));
        }
        svg.Append("</svg>");
        LocalFiles.WriteText(path, svg.ToString(), replace: false);
    }

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_ink_sample")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static partial uint Sample(InkSample point, InkSample previous, uint hasPrevious, float left, float top,
        float right, float bottom, out InkSample sample);

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_ink_outline")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static unsafe partial nuint Outline(InkSample* points, nuint count, float width, uint tool, Vertex* output, nuint capacity);

    [LibraryImport("foldwell_layout", EntryPoint = "foldwell_ink_hit")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static unsafe partial uint Hit(InkSample* points, nuint count, float width, uint tool, Vertex from, Vertex to, float radius);
}
