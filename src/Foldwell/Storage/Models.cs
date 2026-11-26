using System.Text.Json.Serialization;
using Foldwell.AI;

namespace Foldwell.Storage;

internal enum LibraryView { Grid, List, Graph }

internal sealed record WorkspaceInfo(int Version, Guid Id, DateTimeOffset Created);
internal sealed record Folder(Guid Id, Guid? ProjectId, Guid? ParentId, string Name);
internal sealed record Note(Guid Id, string Title, Guid? ProjectId, Guid? FolderId, string[] Tags,
    bool Favorite, bool Pinned, EntryState State, EntryState? PreviousState, DateTimeOffset Created, DateTimeOffset Modified,
    Dictionary<string, Guid>? WikiBindings = null, DateTimeOffset? TrashedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SpatialLayout? Spatial = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanDrawing? Plan = null);
internal sealed record NoteFile(Note Info, string Body);
internal sealed record CaptureDraft(Recording Info,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? JournalNoteId = null);
internal sealed record Preferences(string? Workspace = null, LibraryView View = LibraryView.Grid,
    double Volume = .75, bool Dark = true, bool KeepAwake = true,
    InterfacePreferences? Ui = null, bool ClearTrashAfter30Days = false, AiPreferences? Ai = null, string? MicrophoneId = null);

internal sealed record InterfacePreferences(string Scheme = "System", string Accent = "System",
    string InterfaceFont = "Segoe UI", string TextFont = "Segoe UI", string MonoFont = "Consolas",
    double TextSize = 16, double Zoom = 1, bool QuickFontAdjustment = true, bool ReducedMotion = false,
    bool ShowRibbon = true, bool ShowTabTitles = true, bool NativeMenu = false, bool NativeFrame = false,
    bool SeparateSettings = false, bool Graph = true, bool Backlinks = true,
    string[]? RibbonCommands = null, Dictionary<string, string>? Hotkeys = null, bool? FollowWindowsAccent = null);
