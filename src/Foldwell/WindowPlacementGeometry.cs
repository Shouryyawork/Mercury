namespace Foldwell;

// Physical pixels make remembered placement independent of the monitor's current DPI.
internal sealed record WindowBounds(int X, int Y, int Width, int Height, bool Maximized = false);

internal static class WindowPlacementGeometry
{
    internal static bool IsMinimizedPlaceholder(WindowBounds? bounds) => bounds is { X: -32000, Y: -32000 };

    internal static WindowBounds Fit(WindowBounds? saved, WindowBounds work, int minimumWidth, int minimumHeight)
    {
        if (IsMinimizedPlaceholder(saved)) saved = null;
        var workWidth = Math.Max(1, work.Width);
        var workHeight = Math.Max(1, work.Height);
        var minWidth = Math.Min(Math.Max(1, minimumWidth), workWidth);
        var minHeight = Math.Min(Math.Max(1, minimumHeight), workHeight);
        var width = saved is { Width: > 0 } ? saved.Width : (int)Math.Round(workWidth * .9);
        var height = saved is { Height: > 0 } ? saved.Height : (int)Math.Round(workHeight * .9);
        width = Math.Clamp(width, minWidth, workWidth);
        height = Math.Clamp(height, minHeight, workHeight);
        // Use long arithmetic for hand-edited/corrupt preferences and negative monitor origins.
        var x = saved?.X ?? work.X + (workWidth - width) / 2;
        var y = saved?.Y ?? work.Y + (workHeight - height) / 2;
        x = (int)Math.Clamp((long)x, work.X, (long)work.X + workWidth - width);
        y = (int)Math.Clamp((long)y, work.Y, (long)work.Y + workHeight - height);
        return new WindowBounds(x, y, width, height, saved?.Maximized ?? false);
    }
}
