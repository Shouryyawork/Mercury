using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell.Search;

internal abstract record ToolRequest;
internal sealed record OpenApplication(string AppId) : ToolRequest;
internal sealed record OpenExplorer : ToolRequest;
internal sealed record OpenPath(string Path, bool Folder) : ToolRequest;
internal sealed record OpenService(string Address) : ToolRequest
{
    internal static bool Valid(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Host.Length > 0;
}
internal sealed record OpenSetting(string Page) : ToolRequest;
internal sealed record OpenEntry(SearchKind Kind, Guid Id) : ToolRequest;
internal sealed record CreateEntry(SearchKind Kind, string Title) : ToolRequest;
internal sealed record CreatePath(string Parent, string Name, bool Folder) : ToolRequest;
internal sealed record MoveFile(string Source, string Destination, bool Confirmed = false) : ToolRequest;
internal sealed record FindItems(string Query) : ToolRequest;
internal sealed record MusicControl(MediaAction Action) : ToolRequest;
internal sealed record LauncherControl(LauncherAction Action) : ToolRequest;
internal sealed record WindowsControl(SystemCommand Command) : ToolRequest;
internal sealed record OpenSystemControls : ToolRequest;
internal enum MediaAction { Play, Pause, Next, Previous, NowPlaying, Shuffle }
internal enum LauncherAction { Workspace, Settings, Diagnostics, Exit }
internal sealed record ToolResult(bool Success, string? Message = null, bool KeepOpen = false, ToolRequest? FollowUp = null);
internal sealed record ToolDefinition(Type Parameters, string Permission, string Description);

internal sealed partial class Tools(Func<ToolRequest, Task<ToolResult>> workspace, Func<LauncherAction, Task<ToolResult>> launcher,
    Func<string> workspaceRoot, Func<SearchItem[]> catalog, SearchProfile profile)
{
    internal static readonly ToolDefinition[] Definitions =
    [
        new(typeof(OpenApplication), "Windows Shell", "Launch a discovered application"),
        new(typeof(OpenExplorer), "Windows Shell", "Open File Explorer"),
        new(typeof(OpenPath), "Local read", "Open a fully qualified local file or folder"),
        new(typeof(OpenService), "HTTPS through default browser", "Open a configured HTTPS shortcut"),
        new(typeof(OpenSetting), "Windows Settings", "Open an allowlisted Settings page"),
        new(typeof(OpenEntry), "Workspace read", "Open a note, project or recording by stable ID"),
        new(typeof(CreateEntry), "Workspace write", "Add a note or project via the workspace lease"),
        new(typeof(CreatePath), "Local write", "Create a new file or folder without replacement"),
        new(typeof(MoveFile), "Local write · second confirmation", "Move a file on the same drive without replacement"),
        new(typeof(FindItems), "Local read", "Restrict the query to files and folders"),
        new(typeof(MusicControl), "Apple Music session", "Control only the installed Apple Music media session"),
        new(typeof(WindowsControl), "Windows system control", "Run an explicit, validated native command"),
        new(typeof(OpenSystemControls), "Mercury UI", "Open interactive Windows controls"),
        new(typeof(LauncherControl), "Mercury UI", "Open Mercury Desktop, settings or diagnostics, or exit Search")
    ];

    internal static readonly SearchItem[] BuiltIns =
    [
        Action("Open Mercury Desktop", new LauncherControl(LauncherAction.Workspace), "workspace notes titanium"),
        Action("Mercury Search settings", new LauncherControl(LauncherAction.Settings), "hotkey shortcut personalization services"),
        Action("Exit Mercury Search", new LauncherControl(LauncherAction.Exit), "quit launcher"),
        Action("System controls", new OpenSystemControls(), "brightness volume mixer power timer theme media radio"),
        Action("Play music", new MusicControl(MediaAction.Play), "resume playback"),
        Action("Pause music", new MusicControl(MediaAction.Pause), "pause playback"),
        Action("Next song", new MusicControl(MediaAction.Next), "skip track"),
        Action("Previous song", new MusicControl(MediaAction.Previous), "previous track"),
        Action("Show the currently playing song", new MusicControl(MediaAction.NowPlaying), "now playing track"),
        Action("Shuffle my playlist", new MusicControl(MediaAction.Shuffle), "shuffle current queue")
    ];

    private static SearchItem Action(string title, ToolRequest request, string keywords = "", string? detail = null) =>
        new("command:" + title, title, detail ?? "Native command", SearchKind.Command, request, keywords);

    internal static SearchItem? Parse(string query)
    {
        query = query.Trim();
        if (query.Length > 512) return null;
        if (WindowsSystem.Parse(query) is { } system)
            return Action(system.Label, new WindowsControl(system), query, "Windows system control");
        string normalized = SearchRanker.Normalize(query);
        if (normalized is "resume playback" or "resume music")
            return Action("Resume Apple Music", new MusicControl(MediaAction.Play), normalized);
        if (normalized is "now playing" or "show currently playing song")
            return Action("Show the currently playing song", new MusicControl(MediaAction.NowPlaying), normalized);
        if (normalized.StartsWith("play my ", StringComparison.Ordinal) && normalized.EndsWith(" playlist", StringComparison.Ordinal))
            return null;
        var match = CreatePattern().Match(query);
        if (match.Success)
        {
            var type = match.Groups["type"].Value.ToLowerInvariant();
            var name = Unquote(match.Groups["name"].Value);
            if (name.Length == 0) return null;
            if (type is "note" or "project")
            {
                if (match.Groups["where"].Success) return null;
                var kind = type == "note" ? SearchKind.Note : SearchKind.Project;
                return Action($"Create {type} “{name}”", new CreateEntry(kind, name), normalized, "Create in the Mercury workspace");
            }
            var parent = match.Groups["where"].Success ? ResolveLocation(Unquote(match.Groups["where"].Value)) :
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (parent is not null)
                return Action($"Create {type} “{name}”", new CreatePath(parent, name, type == "folder"), normalized, parent);
            return null;
        }
        var move = MovePattern().Match(query);
        if (move.Success)
        {
            var from = move.Groups["from"].Value;
            var to = move.Groups["to"].Value;
            if (Path.IsPathFullyQualified(from) && Path.IsPathFullyQualified(to))
                return Action($"Move {Path.GetFileName(from)}", new MoveFile(from, to), normalized, to);
        }
        if (normalized.StartsWith("find ", StringComparison.Ordinal))
            return Action("Find files and folders", new FindItems(Unquote(query[5..])), normalized);
        if (normalized.StartsWith("open ", StringComparison.Ordinal))
        {
            var path = Unquote(query[5..]);
            if (Path.IsPathFullyQualified(path))
                return Action($"Open {Path.GetFileName(path.TrimEnd('\\', '/'))}", new OpenPath(path, Directory.Exists(path)), normalized, path);
        }
        return null;
    }

    internal static string LookupText(string query) => query.StartsWith("open ", StringComparison.OrdinalIgnoreCase)
        ? query[5..].Trim() : query;

    private static string Unquote(string value) => value.Trim().Trim('"').Trim();
    private static string? ResolveLocation(string value)
    {
        if (Path.IsPathFullyQualified(value)) return value;
        var name = SearchRanker.Normalize(value).Replace("my ", "");
        return SearchCatalog.KnownPaths().FirstOrDefault(root => root.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Path;
    }

    [GeneratedRegex(@"^create\s+(?:an?\s+)?(?:titanium\s+)?(?<type>note|project|folder|file)\s+(?:(?:called|named)\s+)?(?<name>""[^""]+""|.+?)(?:\s+(?:on|in)\s+(?<where>.+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreatePattern();
    [GeneratedRegex(@"^move\s+""(?<from>[^""]+)""\s+to\s+""(?<to>[^""]+)""$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MovePattern();

    internal async Task<ToolResult> Execute(ToolRequest action)
    {
        ToolResult result;
        try
        {
            result = action switch
            {
                OpenApplication app when catalog().Any(item => item.Action is OpenApplication installed &&
                    installed.AppId.Equals(app.AppId, StringComparison.OrdinalIgnoreCase)) =>
                    Launch(WindowsCatalog.ApplicationTarget(app.AppId)),
                OpenPath target => OpenLocal(target),
                OpenExplorer => Launch(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")),
                OpenService service when SearchServices.Allows(service.Address, profile.Options) =>
                    Launch(service.Address),
                OpenSetting setting when SearchCatalog.Settings.Any(entry => entry.Page == setting.Page) =>
                    Launch("ms-settings:" + setting.Page),
                OpenEntry { Kind: SearchKind.Note or SearchKind.Project or SearchKind.Recording } entry => await workspace(entry),
                CreateEntry { Kind: SearchKind.Note or SearchKind.Project } entry when !string.IsNullOrWhiteSpace(entry.Title)
                     && entry.Title.Length <= 160 => await workspace(entry),
                CreatePath entry => await Task.Run(() => Create(entry)),
                MoveFile move => await Task.Run(() => Move(move)),
                MusicControl music => await AppleMusic.Execute(music.Action),
                WindowsControl system => new(true, await WindowsSystem.ExecuteAsync(system.Command), KeepOpen: true),
                LauncherControl control => await launcher(control.Action),
                FindItems find when !string.IsNullOrWhiteSpace(find.Query) => new(true, KeepOpen: true, FollowUp: find),
                _ => new(false, "The requested action is unavailable or its parameters are invalid.", true)
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
                                       or ArgumentException or InvalidOperationException or COMException)
        {
            SearchDiagnostics.Log("Error", "Native tool", $"{action.GetType().Name} · {error.GetType().Name} · 0x{error.HResult:X8}");
            return new(false, error.Message, true);
        }
        SearchDiagnostics.Log(result.Success ? "Information" : "Warning", "Native tool",
            $"{action.GetType().Name} · {(result.Success ? "succeeded" : "unavailable")}");
        return result;
    }

    private static ToolResult OpenLocal(OpenPath target)
    {
        var path = SafeLocalPath(target.Path);
        if (!(target.Folder ? Directory.Exists(path) : File.Exists(path)))
            return new(false, "This item no longer exists or is unavailable.", true);
        return Launch(path);
    }

    private static ToolResult Launch(string target)
    {
        using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Verb = "open" });
        return new(true);
    }

    private ToolResult Create(CreatePath entry)
    {
        var name = entry.Name;
        if (name.Length is 0 or > 240 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' ') || ReservedName().IsMatch(name))
            return new(false, "Use a valid Windows file or folder name.", true);

        var parent = Writable(entry.Parent);
        if (!Directory.Exists(parent)) return new(false, "The destination folder is unavailable.", true);
        PlainAncestors(parent);
        var path = Path.Combine(parent, name);
        if (entry.Folder)
        {
            if (!CreateDirectory(path, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        else
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        return new(true);
    }

    private ToolResult Move(MoveFile move)
    {
        var source = Writable(move.Source);
        var destination = Writable(move.Destination);
        if (Directory.Exists(destination)) destination = Writable(Path.Combine(destination, Path.GetFileName(source)));
        if (!File.Exists(source)) return new(false, "The source file is unavailable.", true);
        if (!string.Equals(Path.GetPathRoot(source), Path.GetPathRoot(destination), StringComparison.OrdinalIgnoreCase))
            return new(false, "Choose a destination on the same drive.", true);
        if (File.Exists(destination) || Directory.Exists(destination)) return new(false, "The destination already exists.", true);
        var parent = Path.GetDirectoryName(destination);
        if (parent is null || !Directory.Exists(parent)) return new(false, "The destination folder is unavailable.", true);
        PlainAncestors(source);
        PlainAncestors(parent);
        if (!move.Confirmed) return new(true, "Press Enter again to confirm this move.", true, move with { Destination = destination, Confirmed = true });
        File.Move(source, destination, overwrite: false);
        return new(true);
    }

    private string Writable(string value)
    {
        var path = SafeLocalPath(value);
        var protectedPaths = new[] { workspaceRoot(), TitaniumPaths.SettingsFolder, Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), AppContext.BaseDirectory };
        if (protectedPaths.Where(root => !string.IsNullOrWhiteSpace(root)).Any(root =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Equals(Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase)
            || LocalFiles.IsWithin(root, path)))
            throw new IOException("This action cannot modify a managed workspace, application or system location.");
        return path;
    }

    private static string SafeLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.Length < 3 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new IOException("Choose a fully qualified local drive path.");
        var full = LocalFiles.LocalPath(path);
        if (full[3..].Split(['\\', '/']).Any(part => ReservedName().IsMatch(part) || part.EndsWith(' ') || part.EndsWith('.')))
            throw new IOException("The path contains a reserved Windows name.");
        return full;
    }

    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedName();

    private static void PlainAncestors(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            LocalFiles.RequirePlainPath(current);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, nint security);
}
