using System.Text;
using System.Text.Json;

namespace Titanium.Intelligence;

internal sealed record PdfSource(int? Page, string Text)
{
    internal static PdfSource[] Read(string json, bool ocrConfigured, int limit)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var byPage = new SortedDictionary<int, StringBuilder>();
        var characters = 0;
        var evidence = false;
        var nodes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var kind in new[] { "groups", "texts", "tables", "pictures", "key_value_items", "form_items" })
            foreach (var item in Elements(root, kind))
                if (String(item, "self_ref") is { } key) nodes[key] = item;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Visit(Property(root, "body"), [], 0);
        if (!evidence)
            throw new IOException(ocrConfigured ? "Docling found no readable text, captions or table cells in this PDF."
                : "This PDF has no readable text layer. Configure local Docling OCR models to analyze scans.");
        if (Property(root, "pages") is { ValueKind: JsonValueKind.Object } pages)
            foreach (var page in pages.EnumerateObject())
                if (int.TryParse(page.Name, out var number) && number > 0 && !byPage.ContainsKey(number))
                    Add(number, ocrConfigured ? "[No readable content was extracted on this page.]" :
                        "[No text layer on this page. It may be blank or require OCR.]");
        return byPage.Select(item => new PdfSource(item.Key, item.Value.ToString())).ToArray();

        void Visit(JsonElement item, int[] inheritedPages, int depth)
        {
            if (depth > 128) throw new IOException("The PDF has too many nested content groups.");
            if (String(item, "self_ref") is { } reference && !seen.Add(reference)) return;
            var provenance = Elements(item, "prov").Select(entry => Number(entry, "page_no")).Where(page => page > 0).Distinct().ToArray();
            var locations = provenance.Length == 0 ? inheritedPages : provenance;
            var label = String(item, "label");
            var text = String(item, "text");
            var hasContent = true;
            if (label == "table") text = Table(item);
            if (label == "picture")
            {
                var captions = Elements(item, "captions").Select(link => String(link, "$ref"))
                    .Where(key => key is not null && nodes.ContainsKey(key)).Select(key => String(nodes[key!], "text")).OfType<string>();
                var annotations = Elements(item, "annotations").Select(annotation =>
                    String(annotation, "text") ?? String(annotation, "description")).OfType<string>();
                var detail = string.Join(" ", captions.Concat(annotations));
                hasContent = detail.Length > 0;
                text = hasContent ? $"[Figure] {detail}" : "[Figure detected. No caption or description extracted.]";
            }
            if (!string.IsNullOrWhiteSpace(text) && locations.Length > 0)
            {
                evidence |= hasContent;
                foreach (var page in locations) Add(page, text.Trim());
            }
            foreach (var link in Elements(item, "children"))
                if (String(link, "$ref") is { } child && nodes.TryGetValue(child, out var value)) Visit(value, locations, depth + 1);
        }

        void Add(int page, string text)
        {
            characters += text.Length + 4;
            if (characters > limit) throw new IOException("The extracted content exceeds 100,000 characters. Split the document before analysis.");
            if (!byPage.TryGetValue(page, out var output)) byPage.Add(page, output = new());
            output.AppendLine(text).AppendLine();
        }
    }

    private static string? Table(JsonElement item)
    {
        var cells = Elements(Property(item, "data"), "table_cells").Select(cell =>
            (Row: Number(cell, "start_row_offset_idx"), Column: Number(cell, "start_col_offset_idx"), Text: String(cell, "text") ?? ""))
            .Where(cell => cell.Row >= 0 && cell.Column >= 0).ToArray();
        return cells.Length == 0 ? null : "[Table]\n" + string.Join("\n", cells.GroupBy(cell => cell.Row).OrderBy(row => row.Key)
            .Select(row => string.Join(" | ", row.OrderBy(cell => cell.Column).Select(cell => cell.Text.ReplaceLineEndings(" ")))));
    }

    private static JsonElement Property(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    private static IEnumerable<JsonElement> Elements(JsonElement item, string key) =>
        Property(item, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
    private static string? String(JsonElement item, string key) =>
        Property(item, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static int Number(JsonElement item, string key) =>
        Property(item, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : -1;
}
