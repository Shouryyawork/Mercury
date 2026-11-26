using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using Foldwell.Search;
using Foldwell.Storage;
using Titanium.Intelligence;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void AssistantDesktop(string temp, string driver, string output, bool includeScreen = false)
    {
        Directory.CreateDirectory(output);
        Environment.SetEnvironmentVariable("TITANIUM_QA_SHOTS", output);
        Environment.SetEnvironmentVariable("TITANIUM_QA_BROKER", Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "assistant");
        using (var workspace = new Workspace(root))
        {
            workspace.CreateNote("Workshop date and place", "The Cedar workshop is scheduled for Thursday in the Union Studio.", null, null);
            workspace.CreateNote("Workshop agenda", "The Cedar workshop tests how participants discover the Search launcher and open an existing note.", null, null);
        }
        const string firstQuestion = "Where and when is the Cedar workshop, and what will participants test? Use my notes.";
        var suffix = TitaniumPaths.InstanceSuffix(root);
        var profile = new SearchProfile(TitaniumPaths.SearchSettings(root));
        profile.Update(options => options with { Shortcut = "Ctrl+Alt+F9" });
        var notes = Process.GetProcessesByName("Titanium").Select(process => process.Id).ToHashSet();
        var backdrop = new Window
        {
            Title = "Titanium visual check", WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized,
            Background = QaBackground(false), ShowInTaskbar = false, Topmost = true,
            Content = new System.Windows.Controls.Button
            {
                Content = "Titanium screen test control", Width = 190, Height = 38, Margin = new(30),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
            }
        };
        backdrop.Show();
        GetCursorPos(out var pointer);
        var background = new WindowInteropHelper(backdrop).Handle;
        using var search = Process.Start(new ProcessStartInfo(Path.GetFullPath(driver))
        { ArgumentList = { "--workspace", root, "--launcher", "--qa-screen" } }) ?? throw new IOException("Could not start Search.");
        nint Search() => WindowNamed(search.Id, "Mercury Search");
        nint Ask() => WindowNamed(search.Id, "Ask Mercury");
        AutomationElement Ui(nint hwnd) => AutomationElement.FromHandle(hwnd);
        AutomationElement? Find(string name) => Ask() is var hwnd && hwnd != 0 ? Ui(hwnd).FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, name)) : null;
        void Await(string name, int timeout = 10000) => WaitFor(() => Find(name) is not null, name, timeout);
        void Click(AutomationElement control)
        {
            Aim(control);
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
        }
        static void Aim(AutomationElement control)
        {
            var rect = control.Current.BoundingRectangle;
            if (rect.IsEmpty) throw new IOException("The control has no visible bounds.");
            SetCursorPos((int)(rect.Left + rect.Width / 2), (int)(rect.Top + rect.Height / 2));
        }
        void Button(string name) => Invoke(ByName(Ui(Ask()), name, ControlType.Button, search.Id));
        void Snapshot(nint hwnd, string name)
        {
            if (name is not "02-search-ask-hover") SetCursorPos(35, 96);
            FreezeLens(hwnd, true);
            Pump(140);
            try { OverlayShot(hwnd, name); }
            finally { FreezeLens(hwnd, false); }
        }
        static (string Model, int Worker, long Vram) QwenRunner()
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var payload = JsonDocument.Parse(http.GetStringAsync("http://127.0.0.1:11434/api/ps").GetAwaiter().GetResult());
            var models = payload.RootElement.GetProperty("models").EnumerateArray()
                .Where(model => model.GetProperty("name").GetString() == IntelligenceService.PrimaryModel).ToArray();
            var workers = Process.GetProcessesByName("llama-server");
            try
            {
                return models.Length == 1 && workers.Length == 1
                    ? (models[0].GetProperty("name").GetString()!, workers[0].Id, models[0].GetProperty("size_vram").GetInt64())
                    : ("", 0, 0);
            }
            finally { foreach (var worker in workers) worker.Dispose(); }
        }
        void Key(byte code, byte modifier = 0)
        {
            if (modifier != 0) keybd_event(modifier, 0, 0, 0);
            keybd_event(code, 0, 0, 0);
            keybd_event(code, 0, 2, 0);
            if (modifier != 0) keybd_event(modifier, 0, 2, 0);
        }
        try
        {
            WaitFor(() => WindowNamed(search.Id, "Titanium.Search.Activation.9CA530D3." + suffix, false) != 0, "Search listener is ready");
            SearchGlass.Focus(background);
            GetWindowRect(background, out var bounds);
            SetCursorPos(bounds.Left + 250, bounds.Top + 50);
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
            WaitFor(() => GetForegroundWindow() == background, "Test desktop has focus");
            Check(LauncherActivation.Forward(suffix, Activation.Search), "The resident Search activation channel accepts the request");
            WaitFor(() => Search() != 0, "Search opens on the real desktop");
            WaitFor(() => GetForegroundWindow() == Search(), "Search has foreground focus");
            backdrop.Topmost = false;
            var searchUi = Ui(Search());
            Check(ByName(searchUi, "Open Ask Mercury", ControlType.Button, search.Id) is not null, "The pill exposes its text assistant shortcut");
            var initialButtons = searchUi.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>()
                .Where(button => !button.Current.IsOffscreen).Select(button => button.Current.Name).ToArray();
            Check(new[] { "Applications", "Files", "Clipboard", "Ask Mercury" }.All(initialButtons.Contains) &&
                !initialButtons.Any(name => name is "Actions" or "Voice Mode"),
                "Search exposes only its four modes and launcher controls");
            Click(ByName(searchUi, "Close Mercury Search", ControlType.Button, search.Id));
            WaitFor(() => Search() == 0, "Clicking Close dismisses Search");
            Check(LauncherActivation.Forward(suffix, Activation.Search), "Search stays resident after Close");
            WaitFor(() => Search() != 0, "Search reopens after Close");
            WaitFor(() => GetForegroundWindow() == Search(), "The reopened Search takes focus");
            Key(0x73, 0x12); // Alt+F4
            WaitFor(() => Search() == 0, "Alt+F4 dismisses Search");
            Check(LauncherActivation.Forward(suffix, Activation.Search), "Windows Close keeps Search resident");
            WaitFor(() => Search() != 0, "Search reopens after Windows Close");
            searchUi = Ui(Search());
            var ask = ByName(searchUi, "Ask Mercury", ControlType.Button, search.Id);
            Snapshot(Search(), "01-search");
            Aim(ask);
            Pump(225);
            Snapshot(Search(), "02-search-ask-hover");
            Invoke(ask);
            WaitFor(() => Search() == 0 && Ask() != 0, "Ask Mercury opens its shared text conversation");
            Await("Message Mercury");
            Check(Find("Voice Mode") is null && Find("Start voice mode") is null, "Ask Mercury has no conversational voice controls");
            Snapshot(Ask(), "03-text-empty");
            Button("Model profile, Qwen Fast");
            Pump(175);
            Snapshot(Ask(), "03a-model-profiles");
            Invoke(ByName(Ui(Ask()), "Qwen Thinking. Extended reasoning for complex questions", ControlType.MenuItem, search.Id));
            Await("Model profile, Qwen Thinking");
            Button("Model profile, Qwen Thinking");
            var fastProfile = ByName(Ui(Ask()), "Qwen Fast. Quick replies and everyday analysis", ControlType.MenuItem, search.Id);
            Invoke(fastProfile);
            Check(Find("Model profile, Qwen Fast") is not null, "The shared composer exposes an accessible model menu");
            Button("Return to Mercury Search (Alt+Left)");
            WaitFor(() => Ask() == 0 && Search() != 0, "The assistant returns to Search");
            searchUi = Ui(Search());
            var input = ById(searchUi, "Input");
            ((ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern)).SetValue(firstQuestion);
            WaitFor(() => GetForegroundWindow() == Search(), "Search owns keyboard focus");
            Key(0x0d, 0x11);
            Await(firstQuestion);
            Await("Stop generating");
            Snapshot(Ask(), "03b-stop-during-response");
            Await("Copy reply", 60000);
            Snapshot(Ask(), "04-text-conversation");
            Check(Find("Regenerate reply") is not null, "Text reply offers regenerate");
            var warmRunner = QwenRunner();
            Check(warmRunner.Model == IntelligenceService.PrimaryModel && warmRunner.Vram > 0,
                "Search loads one Qwen GPU runner");
            Check(Process.GetProcessesByName("Titanium").All(process => notes.Contains(process.Id)), "Search and Text do not start Desktop");

            if (includeScreen)
            {
                Button("Screen context");
                var menu = Ui(Ask());
                Invoke(ByName(menu, "Use window, pointer and selected text", ControlType.MenuItem, search.Id));
                WaitFor(() => Ui(Ask()).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                    .Cast<AutomationElement>().Any(item => item.Current.Name.StartsWith("Switch to the target app", StringComparison.Ordinal)),
                    "Screen mode displays its capture countdown");
                var target = ByName(Ui(background), "Titanium screen test control", ControlType.Button, Environment.ProcessId);
                backdrop.Topmost = true;
                SearchGlass.Focus(background);
                Click(target);
                WaitFor(() => GetForegroundWindow() == background, "The fixture is the foreground screen target", 3500);
                backdrop.Topmost = false;
                WaitFor(() =>
                {
                    Pump(25);
                    return Find("Screen context attached") is not null;
                }, "Screen context attached", 9500);
                Snapshot(Ask(), "05-screen-context");
                var question = ByName(Ui(Ask()), "Message Mercury", ControlType.Edit, search.Id);
                ((ValuePattern)question.GetCurrentPattern(ValuePattern.Pattern)).SetValue("What control am I pointing at? Reply in one sentence.");
                Button("Send message");
                Await("This context was used for one reply.", 60000);
                Snapshot(Ask(), "06-screen-aware-reply");
                Check(true, "Ask Mercury accepts the explicitly selected screen context");
            }
            Click(ByName(Ui(Ask()), "Close assistant", ControlType.Button, search.Id));
            WaitFor(() => Ask() == 0, "Close dismisses the Search assistant");

            var desktopPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(driver))!, "Titanium.exe");
            using var desktop = Process.Start(new ProcessStartInfo(desktopPath)
            { UseShellExecute = false, ArgumentList = { "--workspace", root, "--qa-screen" } }) ?? throw new IOException("Could not start Desktop.");
            try
            {
                nint DesktopAssistant() => WindowNamed(desktop.Id, "Ask Mercury");
                var workspaceUi = FindWindow(desktop);
                Invoke(ById(workspaceUi, "CaptionAskMercury"));
                WaitFor(() => DesktopAssistant() != 0, "Desktop opens Ask Mercury within its own process");
                var desktopAsk = Ui(DesktopAssistant());
                WaitFor(() => desktopAsk.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.NameProperty, firstQuestion)) is not null,
                    "Desktop displays the Search conversation from the same workspace");
                var field = ByName(desktopAsk, "Message Mercury", ControlType.Edit, desktop.Id);
                var send = ByName(desktopAsk, "Send message", ControlType.Button, desktop.Id);
                var copyProperty = new PropertyCondition(AutomationElement.NameProperty, "Copy reply");
                var priorReplies = desktopAsk.FindAll(TreeScope.Descendants, copyProperty).Count;
                var watch = Stopwatch.StartNew();
                ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).SetValue("In one sentence, repeat the workshop location and the participant tasks from my previous question.");
                Invoke(send);
                WaitFor(() => desktopAsk.FindAll(TreeScope.Descendants, copyProperty).Count > priorReplies,
                    "Qwen completes the follow-up from Desktop", 60000);
                var reused = QwenRunner();
                Check(reused.Model == warmRunner.Model && reused.Worker == warmRunner.Worker,
                    "Desktop uses the same resident Qwen runner as Search");
                Console.WriteLine($"METRIC Desktop warm follow-up {watch.Elapsed.TotalMilliseconds:F0} ms · Ollama reports {reused.Vram / 1048576d:F1} MiB on GPU");
                Snapshot(DesktopAssistant(), "08-desktop-assistant");
                Invoke(ByName(desktopAsk, "Model profile, Qwen Fast", ControlType.Button, desktop.Id));
                Invoke(ByName(desktopAsk, "Qwen Thinking. Extended reasoning for complex questions", ControlType.MenuItem, desktop.Id));
                var repliesBeforeThinking = desktopAsk.FindAll(TreeScope.Descendants, copyProperty).Count;
                ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).SetValue(
                    "Which two details of the workshop are established in the notes? Give one short bullet for each.");
                Invoke(send);
                WaitFor(() => !desktopAsk.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Thinking…"))
                    .Cast<AutomationElement>().All(item => item.Current.IsOffscreen), "Thinking profile reports active reasoning", 20000);
                WaitFor(() => desktopAsk.FindAll(TreeScope.Descendants, copyProperty).Count > repliesBeforeThinking,
                    "Qwen Thinking completes the Desktop follow-up", 150000);
                Check(true, "Qwen Thinking reasons and replies through the shared composer");

                var repliesBeforeStop = desktopAsk.FindAll(TreeScope.Descendants, copyProperty).Count;
                ((ValuePattern)field.GetCurrentPattern(ValuePattern.Pattern)).SetValue(
                    "Compare all the plans for the Cedar workshop and write a long checklist.");
                Invoke(send);
                var stopProperty = new PropertyCondition(AutomationElement.NameProperty, "Stop generating");
                WaitFor(() => desktopAsk.FindFirst(TreeScope.Descendants, stopProperty) is not null, "Stop is available during generation");
                Click(ByName(desktopAsk, "Stop generating", ControlType.Button, desktop.Id));
                WaitFor(() => desktopAsk.FindFirst(TreeScope.Descendants, stopProperty) is null,
                    "Stop restores the composer after cancellation", 15000);
                Check(desktopAsk.FindAll(TreeScope.Descendants, copyProperty).Count == repliesBeforeStop,
                    "Clicking Stop cancels live Desktop generation without adding a reply");

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                IntelligenceChannel.SendAsync(new(IntelligenceOperation.ReleaseModel), timeout.Token, startIfMissing: false)
                    .GetAwaiter().GetResult();
                WaitFor(() => QwenRunner().Worker == 0, "Release AI memory unloads Qwen", 10000);
                Check(true, "Desktop continues Search history and explicit release unloads the model");
                Click(ByName(desktopAsk, "Close assistant", ControlType.Button, desktop.Id));
                WaitFor(() => DesktopAssistant() == 0, "Desktop assistant closes");
                Invoke(ByName(workspaceUi, "Settings", ControlType.Button, desktop.Id));
                Invoke(ByName(workspaceUi, "Mercury Core", ControlType.Button, desktop.Id));
                WaitFor(() => workspaceUi.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))
                    .Cast<AutomationElement>().Any(item => item.Current.Name.Contains("qwen3.5:4b", StringComparison.OrdinalIgnoreCase)),
                    "Mercury Core reports actual local model metadata");
                OverlayShot(WindowNamed(desktop.Id, "Mercury Desktop"), "07-mercury-core-settings");
                Check(true, "Mercury Core shows the real installed model identifier");
            }
            finally { if (!desktop.HasExited) { desktop.CloseMainWindow(); desktop.WaitForExit(5000); } }
        }
        finally
        {
            var diagnostic = Path.Combine(TitaniumPaths.SearchSettings(root), "titanium-diagnostics.jsonl");
            if (File.Exists(diagnostic)) File.Copy(diagnostic, Path.Combine(output, "desktop-diagnostics.jsonl"), true);
            if (!search.HasExited) { search.Kill(entireProcessTree: true); search.WaitForExit(); }
            backdrop.Close();
            SetCursorPos(pointer.X, pointer.Y);
        }

    }
}
