using System.IO;
using System.Runtime.InteropServices;

namespace Foldwell.Storage;

internal enum InkTool { Pen, Pencil, Highlighter, Eraser }
internal enum InkColor { Ink, Plum, Blue, Green, Coral, Gold }

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct InkSample(float X, float Y, float Pressure);

internal sealed record InkStroke(InkTool Tool, InkColor Color, float Width, InkSample[] Points);

internal sealed record PlanDrawing(Guid SourceNote, double Width, double Height, InkStroke[] Strokes, double Left = 0, double Top = 0)
{
    internal const int MaxStrokes = 4096;
    internal const int MaxSamplesPerStroke = 8192;
    internal const int MaxSamples = 120_000;
    internal const double MaxPageSize = 320_000;

    internal void Validate()
    {
        if (SourceNote == Guid.Empty || !double.IsFinite(Width) || !double.IsFinite(Height) ||
            !double.IsFinite(Left) || !double.IsFinite(Top) || Math.Abs(Left) > MaxPageSize || Math.Abs(Top) > MaxPageSize ||
            Width < 1 || Height < 1 || Width > MaxPageSize || Height > MaxPageSize ||
            Math.Abs(Left + Width) > MaxPageSize || Math.Abs(Top + Height) > MaxPageSize ||
            Strokes is null || Strokes.Length > MaxStrokes)
            throw new InvalidDataException("The plan page has invalid bounds or drawing data.");
        var count = 0;
        foreach (var stroke in Strokes)
        {
            if (stroke is null || stroke.Points is not { Length: > 0 and <= MaxSamplesPerStroke } points ||
                !Enum.IsDefined(stroke.Tool) || stroke.Tool == InkTool.Eraser || !Enum.IsDefined(stroke.Color) ||
                !float.IsFinite(stroke.Width) || stroke.Width is < 1 or > 40 ||
                (count += points.Length) > MaxSamples ||
                points.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Pressure) ||
                    point.X < Left - 1 || point.X > Left + Width + 1 || point.Y < Top - 1 || point.Y > Top + Height + 1 ||
                    point.Pressure is < 0 or > 1))
                throw new InvalidDataException("The plan page contains an invalid stroke.");
        }
    }
}
