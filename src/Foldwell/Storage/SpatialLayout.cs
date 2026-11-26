using System.IO;
using System.Text.Json.Serialization;

namespace Foldwell.Storage;

internal enum SpatialKind { Body, Text, Image, Web, Recording, File, Note }

internal sealed record SpatialBounds(double X, double Y, double Width, double Height);

internal sealed record SpatialItem(Guid Id, SpatialKind Kind, SpatialBounds Bounds, string Markdown = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExactImageBounds = false);

// Items are ordered back to front. The Body item points to the note's ordinary Markdown.
internal sealed record SpatialLayout(bool ShowCanvas, SpatialItem[] Items)
{
    internal const int MaxItems = 256;
    internal const int MaxItemMarkdownLength = 32_768;
    internal const double MaxCoordinate = 100_000;
    internal const double MinItemSize = 1;
    internal const double MaxItemSize = 10_000;

    internal static SpatialLayout Create(bool showCanvas = true) =>
        new(showCanvas, [new(Guid.Empty, SpatialKind.Body, new(24, 24, 520, 440))]);

    internal void Validate()
    {
        if (Items is null || Items.Length == 0 || Items.Length > MaxItems)
            throw new InvalidDataException($"A canvas must contain between 1 and {MaxItems} items.");

        var ids = new HashSet<Guid>();
        foreach (var item in Items)
        {
            if (item is null || !Enum.IsDefined(item.Kind) || !ids.Add(item.Id))
                throw new InvalidDataException("The canvas contains an invalid or repeated item.");

            if (item.Kind == SpatialKind.Body ? item.Id != Guid.Empty || item.Markdown != "" : item.Id == Guid.Empty)
                throw new InvalidDataException("The canvas must keep the note body in its own item.");

            if (item.Markdown is null || item.Markdown.Length > MaxItemMarkdownLength)
                throw new InvalidDataException($"A canvas item can contain up to {MaxItemMarkdownLength:N0} characters.");

            if (item.Bounds is not { } bounds ||
                !InRange(bounds.X, -MaxCoordinate, MaxCoordinate) || !InRange(bounds.Y, -MaxCoordinate, MaxCoordinate) ||
                !InRange(bounds.Width, MinItemSize, MaxItemSize) || !InRange(bounds.Height, MinItemSize, MaxItemSize))
                throw new InvalidDataException("A canvas item has an invalid position or size.");
        }

        if (!ids.Contains(Guid.Empty))
            throw new InvalidDataException("The canvas is missing the note body.");
    }

    private static bool InRange(double value, double min, double max) => value >= min && value <= max;
}
