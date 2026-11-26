using System.Diagnostics;
using System.IO;
using Foldwell.Search;
using Foldwell.Storage;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void IndexedDocumentCheck(string temp)
    {
        var marker = "titaniumqacheck" + Guid.NewGuid().ToString("N");
        var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), marker)).FullName;
        var file = Path.Combine(folder, "Seminar sample.txt");
        File.WriteAllText(file, "Notebook entry about " + marker + "word.");
        try
        {
            var timeout = Stopwatch.StartNew();
            SearchItem? found = null;
            while (found is null && timeout.Elapsed < TimeSpan.FromSeconds(65))
            {
                var matches = WindowsCatalog.IndexedFiles(marker + "word", CancellationToken.None);
                found = matches.Items.FirstOrDefault(item => item.Action is OpenPath result &&
                    string.Equals(result.Path, file, StringComparison.OrdinalIgnoreCase));
                if (found is null) Thread.Sleep(1000);
            }
            Check(found is not null && found.Content.Length > 0, "Windows index finds a controlled document by body text absent from its filename");
            var tools = new Tools(_ => Task.FromResult(new ToolResult(false)), _ => Task.FromResult(new ToolResult(false)), () => temp, () => [], new SearchProfile(Path.Combine(temp,"profile")));
            Check(tools.Execute(found!.Action).GetAwaiter().GetResult().Success, "Default file handler accepted the indexed test document");
            Check(tools.Execute(new OpenPath(folder, true)).GetAwaiter().GetResult().Success, "Windows Shell accepted the test folder");
            Thread.Sleep(1000);
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(folder);
        }
    }

    private static void SearchChecks(string temp, bool installedMedia)
    {
        Check(!AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "Titanium.Intelligence"),
            "Ordinary Search starts without loading the intelligence assembly");
        var folder = Path.Combine(temp, "profile");
        var profile = new SearchProfile(folder);
        var items = new[] { "RABCD", "Report", "Research", "Roblox", "Physics" }.Select(title =>
            new SearchItem(title, title, "Test", SearchKind.Note, new OpenEntry(SearchKind.Note, Guid.NewGuid()))).ToArray();
        Check(SearchRanker.Rank(items, "r", profile)[0].Title != "Roblox", "Fresh profile has no Roblox preference");
        for (var i = 0; i < 6; i++) profile.Record(" R ", "Roblox");
        var saved = new SearchProfile(folder);
        Check(SearchRanker.Rank(items, "r", saved)[0].Title == "Roblox", "Repeated selections survive a fresh profile and promote the chosen result");
        Check(SearchRanker.Rank(items, "report", saved)[0].Title == "Report", "Exact title wins over global popularity");
        Check(SearchRanker.Rank(items, "reserach", saved)[0].Title == "Research", "Adjacent transposition matches");
        saved.Update(o => o with { Personalization = false });
        Check(SearchRanker.Rank(items, "r", saved)[0].Title != "Roblox", "Disabling personalization removes the ranking boost");
        var existing = saved.Inspect();
        saved.Record("physics", "Physics");
        Check(saved.Inspect() == existing, "Disabled history is not recorded");
        saved.Reset();
        Check(new SearchProfile(folder).Inspect().QueryMappings == 0, "Reset clears persisted mappings");

        var powerShell = new SearchItem("app:shell", "Windows PowerShell", "Desktop application", SearchKind.Application,
            new OpenApplication(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"));
        var code = new SearchItem("app:code", "Visual Studio Code", "Desktop application", SearchKind.Application, new OpenApplication("Code.exe"));
        var prefixFile = new SearchItem("file:policy", "Policy notes", "Document", SearchKind.File, new OpenPath(@"C:\Policy notes.txt", false));
        var exactFile = new SearchItem("file:po", "po", "Document", SearchKind.File, new OpenPath(@"C:\po", false));
        var candidates = new[] { powerShell, code, prefixFile };
        var appProfilePath = Path.Combine(temp, "app-profile");
        var appProfile = new SearchProfile(appProfilePath);
        foreach (var alias in new[] { "po", "ps", "powershell", "pwershell" })
            Check(SearchRanker.Rank(candidates, alias, appProfile)[0].Item.Id == powerShell.Id, $"PowerShell is retrieved and ranked for {alias}");
        Check(SearchRanker.Rank(candidates, "vsc", appProfile)[0].Item.Id == code.Id, "Application initialisms match title words");
        var baselinePowerShell = SearchRanker.Rank(candidates, "po", appProfile)[0].Score;
        for (var index = 0; index < 5; index++) appProfile.Record("powershell", powerShell.Id, prefixFile.Id);
        var recovered = new SearchProfile(appProfilePath);
        Check(SearchRanker.Rank(candidates, "po", recovered)[0] is { PrefixAffinity: > 0 } learned && learned.Score > baselinePowerShell,
            "Successful longer selections improve shorter query ranking across launches");
        Check(SearchRanker.Rank(candidates.Append(exactFile), "po", recovered)[0].Item.Id == exactFile.Id,
            "A strong exact file match remains above a learned application prefix");

        var vault = Path.Combine(temp, "vault");
        using var ws = new Workspace(vault);
        var note = ws.CreateNote("Lab log", "robotics measurements", null, null);
        var repo = new SearchCatalog();
        var real = repo.Build(vault, profile.Options, CancellationToken.None);
        Console.WriteLine($"METRIC catalog cold {SearchDiagnostics.Metrics.BuildMs:F2} ms · apps {SearchDiagnostics.Metrics.Apps} · local file/folder entries {SearchDiagnostics.Metrics.LocalFiles}");
        Check(real.Any(i => i.Id == $"Note:{note.Info.Id:N}" && i.Content.Contains("robotics")), "Read-only catalog finds note contents while workspace is leased");
        ws.SaveNote(note with { Body = "replacement body" });
        real = repo.Build(vault, profile.Options, CancellationToken.None);
        Console.WriteLine($"METRIC catalog warm {SearchDiagnostics.Metrics.BuildMs:F2} ms");
        Check(real.Any(i => i.Content.Contains("replacement body")), "Catalog refresh updates changed Markdown");
        Check(real.Any(i => i.Kind == SearchKind.Application), "Shell applications discovered");
        Check(real.Any(i => i.Action is OpenApplication app && app.AppId.Contains('!')), "Packaged applications discovered");
        Check(real.Any(i => i.Action is OpenPath { Folder: true } && i.Title == "Downloads"), "Known Downloads location discovered");
        var downloads = real.First(i => i.Action is OpenPath { Folder: true } && i.Title == "Downloads");
        var chrome = real.FirstOrDefault(i => i.Kind == SearchKind.Application && i.Title == "Google Chrome");
        Check(WindowsCatalog.Icon(downloads) is System.Windows.Media.Imaging.BitmapSource { PixelWidth: >= 32, IsFrozen: true },
            "Native folder icon retains shell resolution and can cross to the UI thread");
        if (chrome is not null)
            Check(WindowsCatalog.Icon(chrome) is System.Windows.Media.Imaging.BitmapSource { PixelWidth: >= 32, IsFrozen: true },
                "Chrome uses the original high-resolution shell icon");
        Check(real.Count(i => i.Title == "Gmail" && i.Aliases?.Contains("mail") == true) == 1, "Gmail service discovered once");
        var services = SearchServices.Merge([
            new("app:browser.gmail", "Gmail", "Browser PWA", SearchKind.Application, new OpenApplication("browser.gmail")),
            new("app:browser.gmail2", "Google Mail", "Browser PWA", SearchKind.Application, new OpenApplication("browser.gmail2")),
            new("app:outlook", "Mail", "Windows", SearchKind.Application, new OpenApplication("outlook"))
        ], new SearchOptions(Services: [new("Gmail", "https://mail.google.com/mail/u/1/", "work inbox")]));
        var gmail = services.Single(i => i.Title == "Gmail");
        Check(gmail.Action is OpenApplication && services.All(i => i.Title != "Google Mail"), "Installed Gmail PWA replaces both the website and a duplicate PWA");
        Check(SearchRanker.Rank(services, "google mail", profile)[0].Item.Id == gmail.Id, "Multi-word Gmail alias ranks first");
        for (var i = 0; i < 7; i++) profile.Record("mail", gmail.Id);
        Check(SearchRanker.Rank(services, "mail", profile)[0].Item.Id == gmail.Id, "Repeated mail selections can promote Gmail above an exact-title Mail app");
        Check(SearchServices.Merge([], new SearchOptions()).Single(i => i.Title == "Gmail") is { Action: OpenService } web &&
            web.Id == gmail.Id, "Gmail keeps the same adaptive history ID when using its website");
        var latency = new List<double>();
        for (var i = 0; i < 151; i++)
        {
            var watch = Stopwatch.StartNew();
            SearchRanker.Rank(real, i % 2 == 0 ? "music" : "mail", profile);
            if (i > 0) latency.Add(watch.Elapsed.TotalMilliseconds);
        }
        latency.Sort();
        Console.WriteLine($"METRIC local rank n=150 catalog={real.Length} p50={latency[74]:F3} ms p95={latency[142]:F3} ms");
        var indexProbe = WindowsCatalog.IndexedFiles("pdf", CancellationToken.None);
        Console.WriteLine($"METRIC SYSTEMINDEX {indexProbe.Status} results={indexProbe.Items.Length} {indexProbe.Milliseconds:F2} ms");
        Check(indexProbe.Status == "Available", "Filename query executes against Windows Search");
        var times = new List<double>();
        foreach (var term in new[] { "physics", "music", "robotics", "pdf", "mail", "physics", "report", "music" })
        {
            var sample = WindowsCatalog.IndexedFiles(term, CancellationToken.None);
            Check(sample.Status == "Available", "Windows indexed search available");
            times.Add(sample.Milliseconds);
        }
        times.Sort();
        Console.WriteLine($"METRIC SYSTEMINDEX n=8 median={(times[3]+times[4])/2:F1} ms max={times[^1]:F1} ms");
        Check(Tools.Parse("Create a folder called Robotics on my desktop")?.Action is CreatePath { Name: "Robotics", Folder: true }, "Natural-language folder command recognized");
        Check(Tools.Parse("create project Uranium")?.Action is CreateEntry { Title: "Uranium", Kind: SearchKind.Project }, "Project command has typed parameters");
        Check(Tools.Parse("find physics.pdf")?.Action is FindItems { Query: "physics.pdf" }, "Find command has a file filter");
        Check(Tools.Parse("format C:") is null && Tools.Parse("play my Focus playlist") is null, "Unsupported commands do not execute");
        var tools = new Tools(_ => Task.FromResult(new ToolResult(false)), _ => Task.FromResult(new ToolResult(false)), () => vault, () => real, profile);
        ToolResult Run(ToolRequest request) => tools.Execute(request).GetAwaiter().GetResult();
        var outDir = Path.Combine(temp,"Robotics");
        Check(Run(new CreatePath(temp, "Robotics", true)).Success && Directory.Exists(outDir), "Folder creation commits a new directory");
        Check(!Run(new CreatePath(temp, "Robotics", true)).Success, "Folder collision reported");
        Check(Run(new CreatePath(outDir,"draft.txt",false)).Success, "Create new file");
        Check(!Run(new CreatePath(outDir,"draft.txt",false)).Success && !Run(new CreatePath(vault,"unsafe.txt",false)).Success,
            "Creation refuses overwrites and managed workspace writes");
        var from = Path.Combine(outDir, "draft.txt");
        var to = Path.Combine(outDir, "moved.txt");
        var preview = Run(new MoveFile(from, to));
        Check(preview.FollowUp is MoveFile { Confirmed: true } && File.Exists(from) && !File.Exists(to), "First move selection is a preview");
        Check(Run(preview.FollowUp!).Success && File.Exists(to) && !File.Exists(from), "Confirmed move commits once");
        Check(!Run(new OpenService("file:///C:/Windows")).Success, "Service permission rejects non-HTTPS targets");
        Check(!Run(new OpenApplication("unknown identifier")).Success, "App launch requires a discovered identifier");
        if (installedMedia)
        {
            var music = real.Single(item => item.Action is OpenApplication app && WindowsCatalog.IsAppleMusic(app.AppId));
            Check(Run(music.Action).Success, "Shell accepted installed Apple Music launch");
            var until = Stopwatch.StartNew();
            while (Process.GetProcessesByName("AppleMusic").Length == 0 && until.ElapsedMilliseconds < 8000) Thread.Sleep(100);
            Check(Process.GetProcessesByName("AppleMusic").Length > 0, "Apple Music process running after launch");
            var status = Run(new MusicControl(MediaAction.NowPlaying));
            Console.WriteLine("MEDIA now playing " + (status.Success ? "track metadata returned" : status.Message));
        }
    }
}
