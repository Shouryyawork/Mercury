using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using Foldwell.Audio;
using Foldwell.Storage;
using NAudio.Wave;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static int count;

    [STAThread]
    private static int Main(string[] args)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"Foldwell-checks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            switch (args)
            {
                case []: StorageChecks(temp); WikiLinkChecks(temp); PlacementChecks(); break;
                case ["--inspect-workspace", var inspectPath]: Check(Workspace.InspectIntegrity(inspectPath) is { } integrity && integrity.Contains("entries parsed"), "Copied workspace integrity"); break;
                case ["--launcher-checks", var path]: LauncherChecks(temp, path); break;
                case ["--search-performance", var path, var variant, var output]: SearchPerformance(temp, path, variant, output); break;
                case ["--search-activation", var path]: SearchActivationOnly(temp, path); break;
                case ["--search-activation-popup", var path, var variant]:
                    SearchActivationPopup(temp, path, variant == "baseline"); break;
                case ["--desktop-resources", var path]: DesktopResources(temp, path); break;
                case ["--search-surfaces", var shots]: SearchSurfaceChecks(temp, Path.GetFullPath(shots)); break;
                case ["--assistant-desktop", var driver, var output]: AssistantDesktop(temp, driver, output); break;
                case ["--assistant-desktop", var driver, var output, "--screen"]: AssistantDesktop(temp, driver, output, includeScreen: true); break;
                case ["--gpu", var pid]: Console.WriteLine(Foldwell.Search.SearchSettingsWindow.SampleGpu(int.Parse(pid))); break;
                case ["--indexed-document"]: IndexedDocumentCheck(temp); break;
                case ["--search"]: SearchChecks(temp, false); break;
                case ["--search", "--installed-media"]: SearchChecks(temp, true); break;
                case ["--trash"]: TrashChecks(temp); break;
                case ["--stage2-storage"]: Stage2StorageChecks(temp); break;
                case ["--intelligence"]: IntelligenceChecks().GetAwaiter().GetResult(); break;
                case ["--shared-intelligence"]: SharedIntelligenceChecks(temp).GetAwaiter().GetResult(); break;
                case ["--phase2-fixtures"]: Phase2Fixtures().GetAwaiter().GetResult(); break;
                case ["--phase2-pdf", var digital, var scanned]: Phase2PdfAsync(digital, scanned).GetAwaiter().GetResult(); break;
                case ["--phase2-screen", var output]: Phase2Screen(temp, output); break;
                case ["--phase2-screen-target"]: ShowScreenTarget(); break;
                case ["--phase2-busy-search", var driver]: Phase2BusySearch(temp, driver); break;
                case ["--live-intelligence", var broker, var runtime]: LiveIntelligenceChecks(temp, broker, runtime).GetAwaiter().GetResult(); break;
                case ["--live-mercury", var broker, var workspacePath]: LiveMercuryRelease(temp, broker, workspacePath).GetAwaiter().GetResult(); break;
                case ["--mercury-reconnect", var broker]: MercuryReconnect(broker).GetAwaiter().GetResult(); break;
                case ["--edition-ai-resources", var exe, var variant]:
                    EditionInferenceResources(temp, exe, variant == "baseline").GetAwaiter().GetResult();
                    break;
                case ["--installed-edition-ai"]: InstalledEditionInference(temp).GetAwaiter().GetResult(); break;
                case ["--mercury-glass", var shots]: MercuryGlassChecks(temp, Path.GetFullPath(shots)); break;
                case ["--mercury-recording", var audio, var worker, var shots]: MercuryRecordingChecks(temp, audio, worker, Path.GetFullPath(shots)); break;
                case ["--note-assistant", var shots]: NoteAssistantChecks(temp, Path.GetFullPath(shots)); break;
                case ["--note-assistant", var shots, var model]: NoteAssistantChecks(temp, Path.GetFullPath(shots), model); break;
                case ["--chrome"]: ChromeChecks(temp); break;
                case ["--audio-note", var shots]: AudioNoteChecks(temp, Path.GetFullPath(shots)); break;
                case ["--spatial-note", var shots]: SpatialNoteChecks(temp, Path.GetFullPath(shots)); break;
                case ["--ui", var shots]: UiChecks(temp, Path.GetFullPath(shots)); break;
                case ["--packaged", var exe]: PackagedChecks(temp, Path.GetFullPath(exe)); break;
                default: throw new ArgumentException("Use --trash, --stage2-storage, --chrome, --audio-note <screenshots folder>, --spatial-note <screenshots folder>, --ui <screenshots folder>, or --packaged <exe>.");
            }
            Console.WriteLine($"{count} checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            if (LocalFiles.IsWithin(Path.GetTempPath(), temp))
                CleanTestFolder(temp);
        }
    }

    private static void CleanTestFolder(string temp)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(temp, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
            {
                // Windows may briefly retain a bundled native module after an abrupt test exit.
                Thread.Sleep(150);
            }
        }
    }

    private static void StorageChecks(string temp)
    {
        var path = Path.Combine(temp, "vault");
        Guid projectId, folderId, sourceId, targetId, attachmentId, recordingId;
        using (var workspace = new Workspace(path))
        {
            var project = workspace.SaveProject(new Project(Guid.NewGuid(), "Research", "Field notes", "sage", false));
            projectId = project.Id;
            var folder = workspace.SaveFolder(new Folder(Guid.NewGuid(), projectId, null, "Interviews"));
            folderId = folder.Id;
            var child = workspace.SaveFolder(new Folder(Guid.NewGuid(), projectId, folder.Id, "Week one"));
            Check(workspace.InFolder(child.Id, folder.Id) && workspace.FolderLabel(child.Id) == "Interviews / Week one", "Nested folders");
            Throws<IOException>(() => workspace.SaveFolder(new Folder(Guid.NewGuid(), projectId, folder.Id, "week one")), "Duplicate folder protection");
            var target = workspace.CreateNote("Camera notes", "Observations with हिंदी text", null, null);
            targetId = target.Info.Id;
            var file = Path.Combine(temp, "measurement (A).txt");
            File.WriteAllText(file, "42 measured samples");
            attachmentId = workspace.Attach(file).Id;
            var markdown = $"# Interview\n\n- [ ] Check bias\n\n| A | B |\n| --- | --- |\n| 1 | 2 |\n\n[Camera notes](note:{targetId:N})\n\n[File](asset:{attachmentId:N})";
            var source = workspace.CreateNote("Interview", markdown, projectId, child.Id);
            sourceId = source.Info.Id;
            source = workspace.SaveNote(source with { Info = source.Info with { Tags = Knowledge.Tags(" Field, #field, research "), Favorite = true, Pinned = true } });
            Check(Knowledge.NoteLinks(source.Body).SetEquals([targetId]), "Stable cross-project link parsed");
            Check(Knowledge.Matches("INTERVIEW bias RESEARCH", source.Info.Title, source.Body, string.Join(" ", source.Info.Tags)), "Case-insensitive content and tag search");
            var duplicate = workspace.DuplicateNote(sourceId);
            Check(duplicate.Info.Id != sourceId && duplicate.Body == source.Body && !duplicate.Info.Pinned, "Independent duplicate");
            workspace.SaveNote(duplicate with { Info = duplicate.Info with { State = EntryState.Trash, PreviousState = EntryState.Active } });
            Check(File.Exists(workspace.NotePath(duplicate.Info.Id)), "Trash keeps Markdown");
            workspace.SaveNote(workspace.Notes[duplicate.Info.Id] with
                { Info = duplicate.Info with { State = EntryState.Active, FolderId = null, ProjectId = null } });
            Check(workspace.Notes[duplicate.Info.Id].Info.State == EntryState.Active && workspace.Notes[duplicate.Info.Id].Info.ProjectId is null,
                "Restore and move to Inbox");
            workspace.SaveNote(target with { Info = target.Info with { Title = "Renamed camera notes", ProjectId = projectId, FolderId = folderId } });
            Check(Knowledge.NoteLinks(source.Body).Contains(targetId), "Link survives rename and move");
            Throws<InvalidOperationException>(() => workspace.DeleteFolder(folderId), "Nonempty folder protection");
            workspace.SaveProject(project with { Archived = true });
            Check(workspace.ProjectIsArchived(projectId) && workspace.Notes.ContainsKey(sourceId), "Archive preserves project contents");
            workspace.SaveProject(project);
            Throws<IOException>(() => { using var second = new Workspace(path); }, "Exclusive workspace lease");
            File.AppendAllText(workspace.NotePath(duplicate.Info.Id), "\nExternal edit");
            Throws<IOException>(() => workspace.SaveNote(duplicate with { Body = "Would overwrite" }), "External note edit protected");

            var draft = workspace.BeginCapture("Recovery test", projectId, sourceId);
            recordingId = draft.Info.Id;
            using (var wave = workspace.OpenCapturePart(draft)) wave.Append(new byte[32_000], 32_000);
            using (var interrupted = new FileStream(workspace.PendingAudio(recordingId), FileMode.Open, FileAccess.Write))
            {
                interrupted.Position = 4;
                interrupted.Write(new byte[4]);
                interrupted.Position = 40;
                interrupted.Write(new byte[4]);
                interrupted.Position = interrupted.Length;
                interrupted.WriteByte(7);
            }
        }
        using (var workspace = new Workspace(path))
        {
            var source = workspace.Notes[sourceId];
            Check(source.Info.ProjectId == projectId && workspace.Folders[folderId].Name == "Interviews" &&
                  source.Info.Favorite && source.Info.Pinned && source.Info.Tags.Length == 2 &&
                  source.Body.Contains("| 1 | 2 |") && workspace.Notes[targetId].Body.Contains("हिंदी"), "Project, folder, tags, Markdown and Unicode survive reopen");
            Check(workspace.Recordings[recordingId].Recovered && workspace.Recordings[recordingId].Frames == 16_000 &&
                  workspace.Recordings[recordingId].NoteIds.Contains(sourceId), "Interrupted recording repaired and linked");
            using (var reader = new WaveFileReader(workspace.AudioPath(recordingId)))
                Check(reader.TotalTime == TimeSpan.FromSeconds(1) && reader.WaveFormat.SampleRate == PcmWave.SampleRate, "Recovered WAV is readable");
            Check(File.ReadAllText(workspace.AttachmentPath(attachmentId)!) == "42 measured samples", "Original attachment preserved");
            var archive = Path.Combine(temp, "backup.zip");
            workspace.Backup(archive);
            var restoredPath = Workspace.RestoreBackup(archive, temp);
            using (var restored = new Workspace(restoredPath))
                Check(restored.Info.Id == workspace.Info.Id && restored.Notes[sourceId].Body == source.Body &&
                    File.ReadAllBytes(restored.AudioPath(recordingId)).SequenceEqual(File.ReadAllBytes(workspace.AudioPath(recordingId))) &&
                    restored.AttachmentPath(attachmentId) is not null, "Backup restore includes original media and identifiers");
            Throws<IOException>(() => workspace.Backup(archive), "Backup cannot overwrite an existing ZIP");
            Throws<IOException>(() => workspace.Backup(Path.Combine(path, "backup.zip")), "Backup destination outside source");

            var exported = Knowledge.Export(workspace, workspace.Notes.Values, temp, "Export");
            var exportedNote = Directory.GetFiles(exported, $"*-{sourceId:N}.md").Single();
            var body = File.ReadAllText(exportedNote);
            Check(!body.StartsWith("---") && !body.Contains("note:") && !body.Contains("asset:") && body.Contains("files/"),
                "Portable Markdown export rewrites note links and copies attachments");
            using (var imported = new Workspace(Path.Combine(temp, "import")))
            {
                var importedNotes = Knowledge.Import(imported, Directory.GetFiles(exported, "*.md"), null, null);
                Check(importedNotes.Length == workspace.Notes.Count && imported.Notes.Values.Any(note =>
                    Knowledge.NoteLinks(note.Body).Any(imported.Notes.ContainsKey)), "Markdown import restores relative note links");
                Check(imported.Notes.Values.SelectMany(note => Knowledge.Links(note.Body))
                    .Select(link => Knowledge.LinkId(link.Url, "asset")).OfType<Guid>()
                    .Any(id => imported.AttachmentPath(id) is not null), "Markdown import brings in relative files");
            }

            var crafted = Path.Combine(temp, "bad.zip");
            using (var zip = ZipFile.Open(crafted, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(Path.Combine(path, Workspace.Marker), Workspace.Marker);
                using var writer = new StreamWriter(zip.CreateEntry("notes/../../escape.md").Open());
                writer.Write("must not extract");
            }
            Throws<InvalidDataException>(() => Workspace.RestoreBackup(crafted, temp), "Restore refuses path traversal");
            Check(!File.Exists(Path.Combine(temp, "escape.md")), "Unsafe backup creates no escaped files");
            var recording = workspace.Recordings[recordingId];
            workspace.SaveRecording(recording with { State = EntryState.Trash });
            Check(File.Exists(workspace.AudioPath(recordingId)), "Trash keeps original WAV");
            workspace.PurgeRecording(recordingId);
            Check(!File.Exists(workspace.AudioPath(recordingId)), "Explicit permanent deletion removes original WAV");
        }
    }

    private static void WikiLinkChecks(string temp)
    {
        var root = Path.Combine(temp, "wiki-links");
        Guid sourceId, destinationId;
        using (var workspace = new Workspace(root))
        {
            const string body = "First line\r\n\r\n[[Capture Setup#Device checklist|check the setup]] and [[Missing note]].\r\n\r\n" +
                "`[[Code only]]`\r\n\r\n```md\r\n[[Code only]]\r\n```";
            var source = workspace.CreateNote("Interview plan", body, null, null);
            sourceId = source.Info.Id;
            workspace.CreateNote("Code only", "", null, null);
            Check(workspace.LinkedNotes(source).Count == 0, "Missing wiki targets and wiki text inside code create no links");
            var target = workspace.CreateNote("Capture setup", "## Device checklist\n\nSet input gain.", null, null);
            destinationId = target.Info.Id;
            Check(workspace.LinkedNotes(source).SetEquals([destinationId]), "A typed wiki link resolves after its target is created");
            var project = workspace.SaveProject(new Project(Guid.NewGuid(), "Interview audio", "", "sage", false));
            workspace.CreateNote(target.Info.Title, "", project.Id, null);
            Check(workspace.ResolveWiki(source.Info, target.Info.Title) == destinationId,
                "A duplicate title prefers a note in the same location");
            var exported = Knowledge.Export(workspace, [source, target], temp, "Wiki export");
            var exportedSource = Directory.GetFiles(exported, "*.md").Single(path => path.Contains(sourceId.ToString("N")));
            var exportedBody = File.ReadAllText(exportedSource);
            Check(exportedBody.Contains("[check the setup](") && exportedBody.Contains(".md#device-checklist)") &&
                  exportedBody.Contains("[[Missing note]]") && exportedBody.Contains("`[[Code only]]`"),
                "Wiki export keeps aliases and heading links while preserving unresolved and code text");
            workspace.SaveNote(target with { Info = target.Info with { Title = "Renamed setup", ProjectId = project.Id } });
            Check(workspace.LinkedNotes(workspace.Notes[sourceId]).SetEquals([destinationId]),
                "A formerly unresolved wiki link survives target rename and move");
            var imported = Knowledge.Import(workspace, Directory.GetFiles(exported, "*.md"), project.Id, null);
            var importedSource = imported.Single(file => file.Body.Contains("check the setup"));
            Check(Knowledge.Links(importedSource.Body).Any(link => link.Url?.EndsWith("#device-checklist") == true &&
                  Knowledge.LinkId(link.Url, "note") is Guid id && imported.Any(file => file.Info.Id == id)),
                "Portable heading link reconnects to the imported note");
        }
        using var reopened = new Workspace(root);
        Check(reopened.LinkedNotes(reopened.Notes[sourceId]).SetEquals([destinationId]),
            "Wiki target binding survives reopening without editing the source");
    }

    private static void PlacementChecks()
    {
        var work = new WindowBounds(-1280, 40, 1280, 680);
        var fitted = WindowPlacementGeometry.Fit(new WindowBounds(-3100, -180, 1840, 920, true), work, 475, 450);
        Check(fitted == work with { Maximized = true }, "Window placement clamps oversized offscreen bounds on a secondary monitor");
        var compact = new WindowBounds(-1100, 80, 530, 590);
        Check(WindowPlacementGeometry.Fit(compact, work, 475, 450) == compact,
            "Window placement preserves a valid independently sized window");
        Check(WindowPlacementGeometry.Fit(new WindowBounds(-32000, -32000, 199, 34), work, 475, 450) ==
            WindowPlacementGeometry.Fit(null, work, 475, 450), "Minimized placeholder coordinates restore to a normal working window");
    }

    private static void WaitFor(Func<bool> condition, string name, int timeoutMs = 6500)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException(name);
            Thread.Sleep(30);
        }
    }

    private static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException($"FAIL {name}");
        count++;
        Console.WriteLine($"PASS {name}");
    }

    private static void Throws<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, name); return; }
        Check(false, name);
    }
}
