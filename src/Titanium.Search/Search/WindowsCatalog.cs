using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Foldwell.Search;

internal static class WindowsCatalog
{
    internal static SearchItem[] Applications()
    {
        object? shell = null, folder = null, items = null;
        var results = new List<SearchItem>();
        try
        {
            shell = Create("Shell.Application");
            folder = Call(shell, "NameSpace", "shell:AppsFolder");
            if (folder is null) return [];
            items = Call(folder, "Items");
            if (items is null) return [];
            var count = (int)(Get(items, "Count") ?? 0);
            for (var i = 0; i < count; i++)
            {
                object? item = null;
                try
                {
                    item = Call(items, "Item", i);
                    if (item is null) continue;
                    var name = Get(item, "Name") as string;
                    var id = Get(item, "Path") as string;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) continue;
                    var detail = id.Contains('!') ? "Packaged application" : "Desktop application";
                    var keywords = IsAppleMusic(id) ? "music apple play audio" : "";
                    results.Add(new("app:" + id, name, detail, SearchKind.Application, new OpenApplication(id), keywords));
                }
                catch (COMException) { }
                finally { Release(item); }
            }
        }
        finally { Release(items); Release(folder); Release(shell); }

        return results.DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string ApplicationTarget(string appId) =>
        Path.IsPathFullyQualified(appId) ? appId : @"shell:AppsFolder\" + appId;

    internal static bool IsAppleMusic(string id) =>
        id.StartsWith("AppleInc.AppleMusicWin_", StringComparison.OrdinalIgnoreCase) && id.EndsWith("!App", StringComparison.OrdinalIgnoreCase);

    internal static (SearchItem[] Items, string Status, double Milliseconds) IndexedFiles(string query, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0 || terms.Length > 8 || query.Length < 2) return ([], "Query too short or too broad", 0);
        // Use the index's word breakers for ordinary names. LIKE with a leading wildcard
        // scans the catalog and stalls each new query on large Windows installations.
        var tokens = System.Text.RegularExpressions.Regex.Matches(query, @"[\p{L}\p{N}]+")
            .Select(match => match.Value).Take(8).ToArray();
        if (tokens.Length == 0) return ([], "No searchable words", 0);
        var expression = string.Join(" AND ", tokens.Select(word => $"\"{word}*\""));
        var filename = $"CONTAINS(System.FileName, '{expression}')";
        var content = tokens.All(word => word.Length >= 3) ? $"CONTAINS(System.Search.Contents, '{expression}')" : "";
        object? connection = null, rows = null;
        try
        {
            connection = Create("ADODB.Connection");
            Set(connection, "ConnectionTimeout", 2);
            Set(connection, "CommandTimeout", 2);
            Call(connection, "Open", "Provider=Search.CollatorDSO;Extended Properties=\"Application=Windows\";");
            var results = new List<SearchItem>();
            void Read(string restriction, int limit, string keywords)
            {
                try
                {
                    rows = Call(connection, "Execute", $"SELECT TOP {limit} System.ItemPathDisplay, System.ItemNameDisplay, System.ItemType, System.Size, System.DateModified " +
                        $"FROM SYSTEMINDEX WHERE {restriction} ORDER BY System.Search.Rank DESC");
                    if (rows is null || Get(rows, "EOF") is true) return;
                    // GetRows crosses COM once for the batch. Shell validates the selected path again on open.
                    if (Call(rows, "GetRows") is not object[,] values) return;
                    for (var row = 0; row < values.GetLength(1); row++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (values[0, row] is not string path || values[1, row] is not string title ||
                            !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\")) continue;
                        var folder = string.Equals(values[2, row] as string, "Directory", StringComparison.OrdinalIgnoreCase);
                        var size = values[3, row] is long bytes ? bytes : (long?)null;
                        var modified = values[4, row] is DateTime date ? date : (DateTime?)null;
                        results.Add(FileItem(path, folder, title, keywords, size, modified));
                    }
                }
                finally { if (rows is not null) { Release(rows); rows = null; } }
            }
            Read(filename, 40, "");
            token.ThrowIfCancellationRequested();
            if (content.Length > 0 && results.Count < 40) Read(content, 20, query);
            return (results.DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray(), "Available", watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return ([], $"Unavailable ({error.GetType().Name})", watch.Elapsed.TotalMilliseconds);
        }
        finally { Release(connection); }
    }

    internal static SearchItem FileItem(string path, bool folder, string? title = null, string keywords = "",
        long? size = null, DateTime? modified = null)
    {
        var name = title ?? Path.GetFileName(path);
        var parent = Path.GetDirectoryName(path) ?? path;
        var extension = Path.GetExtension(path);
        var type = folder ? "Folder" : extension.Length > 1 ? $"{extension[1..].ToUpperInvariant()} file" : "File";
        if (!folder && (size is null || modified is null))
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists) { size ??= info.Length; modified ??= info.LastWriteTime; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        var location = Path.GetFileName(Path.TrimEndingDirectorySeparator(parent));
        var detail = string.Join("  ·  ", new[] { type, size is { } length ? FormatSize(length) : null,
            modified?.ToString("d"), keywords.Length > 0 ? "Indexed content" : null,
            string.IsNullOrEmpty(location) ? parent : location }.OfType<string>());
        return new("path:" + path.ToUpperInvariant(), name, detail, folder ? SearchKind.Folder : SearchKind.File,
            new OpenPath(path, folder), Content: keywords, Modified: modified);
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1073741824 => $"{bytes / 1073741824d:0.#} GB",
        >= 1048576 => $"{bytes / 1048576d:0.#} MB",
        >= 1024 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes:N0} B"
    };

    internal static SearchItem[] RecentFiles(CancellationToken token)
    {
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (!Directory.Exists(folder)) return [];
        object? shell = null;
        var files = new List<SearchItem>();
        try
        {
            shell = Create("WScript.Shell");
            foreach (var link in new DirectoryInfo(folder).EnumerateFiles("*.lnk")
                         .OrderByDescending(link => link.LastWriteTimeUtc).Take(60))
            {
                token.ThrowIfCancellationRequested();
                object? shortcut = null;
                try
                {
                    shortcut = Call(shell, "CreateShortcut", link.FullName);
                    if (shortcut is null || Get(shortcut, "TargetPath") is not string target) continue;
                    if (Path.IsPathFullyQualified(target) && !target.StartsWith(@"\\") && File.Exists(target))
                        files.Add(FileItem(target, false));
                }
                catch (COMException) { }
                finally { Release(shortcut); }
            }
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or
            Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        finally { Release(shell); }
        return files.DistinctBy(file => file.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string Downloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(ref id, 0x4000, 0, out var path) != 0) return "";
        try { return Marshal.PtrToStringUni(path) ?? ""; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    internal static ImageSource? Icon(SearchItem item)
    {
        var path = item.Action switch
        {
            OpenApplication app => ApplicationTarget(app.AppId),
            OpenPath file => file.Path,
            OpenExplorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
            OpenSetting => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "ImmersiveControlPanel", "SystemSettings.exe"),
            _ => null
        };
        if (path is null) return null;
        nint pidl = 0;
        try
        {
            if (SHParseDisplayName(path, 0, out pidl, 0, out _) < 0) return null;
            var size = (uint)Marshal.SizeOf<ShellFileInfo>();
            var handle = SHGetFileInfo(pidl, 0, out var info, size, 0x4008) == 0 ? 0 : HighResolutionIcon(info.IconIndex);
            if (handle == 0 && SHGetFileInfo(pidl, 0, out info, size, 0x108) != 0) handle = info.Icon;
            if (handle == 0) return null;
            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(handle, System.Windows.Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
            finally { DestroyIcon(handle); }
        }
        finally { if (pidl != 0) Marshal.FreeCoTaskMem(pidl); }
    }

    private static nint HighResolutionIcon(int index)
    {
        var iid = typeof(IShellImageList).GUID;
        if (SHGetImageList(2, ref iid, out var list) < 0 || list is null) return 0;
        try { return list.GetIcon(index, 1, out var icon) >= 0 ? icon : 0; }
        finally { Marshal.ReleaseComObject(list); }
    }

    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellImageList
    {
        // The native slots before GetIcon are present for vtable layout; this interface uses only GetIcon.
        [PreserveSig] int Add(nint image, nint mask, out int index);
        [PreserveSig] int ReplaceIcon(int index, nint icon, out int newIndex);
        [PreserveSig] int SetOverlayImage(int image, int overlay);
        [PreserveSig] int Replace(int index, nint image, nint mask);
        [PreserveSig] int AddMasked(nint image, uint mask, out int index);
        [PreserveSig] int Draw(nint parameters);
        [PreserveSig] int Remove(int index);
        [PreserveSig] int GetIcon(int index, uint flags, out nint icon);
    }

    private static object Create(string id) => Activator.CreateInstance(Type.GetTypeFromProgID(id, throwOnError: true)!)!;
    private const BindingFlags Dispatch = BindingFlags.DoNotWrapExceptions | BindingFlags.OptionalParamBinding;
    private static object? Call(object target, string member, params object[] args) =>
        target.GetType().InvokeMember(member, Dispatch | BindingFlags.InvokeMethod, null, target, args);
    private static object? Get(object target, string member) =>
        target.GetType().InvokeMember(member, Dispatch | BindingFlags.GetProperty, null, target, null);
    private static void Set(object target, string member, object value) =>
        target.GetType().InvokeMember(member, Dispatch | BindingFlags.SetProperty, null, target, [value]);

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, nint token, out nint path);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint bindingContext, out nint pidl, uint attributes, out uint returned);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(nint path, uint attributes, out ShellFileInfo info, uint size, uint flags);
    [DllImport("shell32.dll")] private static extern int SHGetImageList(int size, ref Guid iid, out IShellImageList? list);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }
}
