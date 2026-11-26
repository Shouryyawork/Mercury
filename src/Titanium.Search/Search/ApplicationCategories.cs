namespace Foldwell.Search;

internal static class ApplicationCategories
{
    internal static readonly string[] Names =
        ["All", "Productivity", "Utilities", "Developer Tools", "Entertainment", "Creativity", "Communication", "Other"];

    private static readonly (string Name, string[] Terms)[] Rules =
    [
        ("Developer Tools", ["visual studio", "vscode", "github", "gitlab", "jetbrains", "intellij", "pycharm",
            "webstorm", "android studio", "docker", "powershell", "terminal", "postman", "wireshark", "dev home"]),
        ("Communication", ["outlook", "thunderbird", "slack", "teams", "discord", "zoom", "signal",
            "telegram", "whatsapp", "skype", "phone link", "messenger", "mail"]),
        ("Creativity", ["photoshop", "illustrator", "lightroom", "premiere", "adobe", "affinity", "blender", "figma",
            "davinci", "clipchamp", "paint", "gimp", "inkscape", "obs studio", "audacity", "capcut", "photo"]),
        ("Entertainment", ["apple music", "applemusic", "spotify", "netflix", "youtube", "roblox", "steam", "xbox",
            "minecraft", "epic games", "solitaire", "vlc", "media player", "prime video", "game"]),
        ("Productivity", ["calendar", "word", "excel", "powerpoint", "onenote", "microsoft 365", "notion", "obsidian",
            "todo", "to do", "acrobat", "notepad", "titanium", "foldwell", "libreoffice", "office", "document"]),
        ("Utilities", ["calculator", "clock", "settings", "explorer", "task manager", "snipping tool", "security",
            "store", "backup", "remote desktop", "control panel", "7-zip", "winrar", "chrome", "firefox", "edge",
            "weather", "camera", "maps", "password", "installer"])
    ];

    internal static string Classify(SearchItem item)
    {
        var title = SearchRanker.Normalize(item.Title);
        foreach (var (name, terms) in Rules)
            if (terms.Any(term => title.Contains(term, StringComparison.Ordinal)))
                return name;
        return item.Action is OpenApplication app && WindowsCatalog.IsAppleMusic(app.AppId) ? "Entertainment" : "Other";
    }
}
