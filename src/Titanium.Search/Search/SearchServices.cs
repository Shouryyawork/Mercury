namespace Foldwell.Search;

internal static class SearchServices
{
    private sealed record Service(string Name, string? Address, string[] Aliases, string Glyph,
        Func<SearchItem, bool> MatchesApp);

    private static readonly Service[] Registry =
    [
        new("Gmail", "https://mail.google.com/", ["mail", "email", "inbox", "google mail"], "\uE715", Named("Gmail", "Google Mail")),
        new("Apple Music", "https://music.apple.com/", ["music", "songs", "playlists"], "\uE8D6",
            item => item.Action is OpenApplication app && WindowsCatalog.IsAppleMusic(app.AppId) || NamedApp(item, "Apple Music")),
        new("Google Drive", "https://drive.google.com/", ["drive", "cloud storage"], "\uE753", Named("Google Drive")),
        new("Google Calendar", "https://calendar.google.com/", ["calendar", "schedule"], "\uE787", Named("Google Calendar")),
        new("Google Docs", "https://docs.google.com/", ["docs", "documents"], "\uE8A5", Named("Google Docs")),
        new("YouTube", "https://www.youtube.com/", ["videos"], "\uE768", Named("YouTube")),
        new("Windows Settings", null, ["settings", "preferences"], "\uE713",
            item => item.Action is OpenApplication app && app.AppId.StartsWith("windows.immersivecontrolpanel_", StringComparison.OrdinalIgnoreCase)),
        new("File Explorer", null, ["explorer", "files", "folders"], "\uE8B7",
            item => item.Action is OpenApplication app && app.AppId.Equals("Microsoft.Windows.Explorer", StringComparison.OrdinalIgnoreCase))
    ];

    internal static bool Allows(string address, SearchOptions options) => OpenService.Valid(address) &&
        (Registry.Any(service => SameAddress(service.Address, address)) ||
         options.Services?.Any(item => item is not null && SameAddress(item.Address, address)) == true);

    internal static SearchItem[] Merge(SearchItem[] apps, SearchOptions options)
    {
        var remaining = apps.ToList();
        var configured = (options.Services ?? []).Where(item => item is not null &&
            !string.IsNullOrWhiteSpace(item.Name) && OpenService.Valid(item.Address)).ToList();
        var results = new List<SearchItem>();
        foreach (var service in Registry)
        {
            var installed = remaining.Where(service.MatchesApp).ToArray();
            remaining.RemoveAll(item => installed.Contains(item));
            var app = installed.FirstOrDefault(item => item.Action is OpenApplication candidate && WindowsCatalog.IsAppleMusic(candidate.AppId))
                ?? installed.FirstOrDefault();
            var replacements = service.Address is null ? [] : configured.Where(item => SameAddress(item.Address, service.Address) ||
                item.Name.Equals(service.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var aliases = service.Aliases.Concat(replacements.Select(item => item.Keywords ?? "")).ToArray();
            configured.RemoveAll(item => replacements.Contains(item));
            var address = replacements.FirstOrDefault()?.Address ?? service.Address;
            var id = service.Address is not null ? "service:" + service.Address :
                service.Name == "Windows Settings" ? "settings:" : app?.Id ?? "app:Microsoft.Windows.Explorer";
            ToolRequest fallback = address is not null ? new OpenService(address) :
                service.Name == "Windows Settings" ? new OpenSetting("") : new OpenExplorer();
            var kind = app is not null || fallback is OpenExplorer ? SearchKind.Application :
                fallback is OpenSetting ? SearchKind.Setting : SearchKind.Service;
            results.Add(new(id, replacements.FirstOrDefault()?.Name ?? service.Name,
                app?.Detail ?? (fallback is OpenService ? "Website" : "Windows"), kind, app?.Action ?? fallback,
                string.Join(' ', aliases), Aliases: aliases, Glyph: service.Glyph, PreviousId: app?.Id == id ? null : app?.Id));
        }
        results.AddRange(configured.DistinctBy(item => new Uri(item.Address)).Select(item =>
            new SearchItem("service:" + item.Address, item.Name, "Website", SearchKind.Service,
                new OpenService(item.Address), item.Keywords ?? "")));
        return [.. remaining, .. results];
    }

    private static Func<SearchItem, bool> Named(params string[] names) => item => NamedApp(item, names);
    private static bool NamedApp(SearchItem item, params string[] names) => item.Action is OpenApplication &&
        names.Any(name => name.Equals(item.Title, StringComparison.OrdinalIgnoreCase));

    private static bool SameAddress(string? first, string? second) => Uri.TryCreate(first, UriKind.Absolute, out var a) &&
        Uri.TryCreate(second, UriKind.Absolute, out var b) && a.Equals(b);
}
