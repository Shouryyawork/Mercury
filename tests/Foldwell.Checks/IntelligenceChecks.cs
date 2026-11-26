using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Foldwell.AI;
using Foldwell.Search;
using Foldwell.Storage;
using Foldwell.Views;
using Titanium.Intelligence;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static async Task IntelligenceChecks()
    {
        var jobs = new IntelligenceJobs();
        using (var indexing = jobs.TryStart(AiFeature.Concepts)!)
        {
            Check(jobs.TryStart(AiFeature.NoteAssistant) is null, "An active concepts job blocks generation");
            jobs.Cancel(AiFeature.KnowledgeDatabase);
            Check(indexing.CanReport && !indexing.Token.IsCancellationRequested, "Feature cancellation leaves unrelated jobs active");
            jobs.Cancel();
            Check(indexing.Token.IsCancellationRequested && !indexing.CanReport, "Cancelled jobs stop reporting");
            Check(jobs.IsBusy, "Cancellation holds the slot until the job exits");
        }
        using (var next = jobs.TryStart(AiFeature.NoteAssistant)!)
            Check(next.CanReport && !next.Token.IsCancellationRequested, "The next job starts with a fresh token");
        Check(!jobs.IsBusy, "Jobs release the slot on exit");
        Check(typeof(SearchKind).Assembly.GetReferencedAssemblies().All(name => name.Name != "Titanium.Intelligence"),
            "Shared non-AI Core has no intelligence dependency");

        const string note = "The team will meet on Thursday. Mira will bring the draft.";
        var input = NoteAssistant.CreateRequest("fixture:latest", NoteAssistantTask.AnswerQuestion, "Meeting", note,
            "Who will bring the draft?", quiet: true);
        Check(input.Input.Contains(note) && input.Input.Contains("Who will bring the draft?") &&
              input.Instructions.Contains("source data"), "Questions include bounded note text as source data");
        Throws<ArgumentException>(() => NoteAssistant.CreateRequest("fixture", NoteAssistantTask.Summarize,
            "Long note", new string('आ', 2100), "", true), "Multibyte source above the limit is rejected");
        Throws<ArgumentException>(() => NoteAssistant.CreateRequest("fixture", NoteAssistantTask.AnswerQuestion,
            "Meeting", note, " ", true), "Question mode requires a question");

        const string localOnly = """{"cloud":{"disabled":true}}""";
        var paths = new List<string>();
        using var provider = new OllamaTextProvider(new IntelligenceHttp(async (request, token) =>
        {
            var uri = request.RequestUri!;
            Check(uri.Host == "127.0.0.1" && uri.Port == 11434, "Provider targets the loopback Ollama endpoint");
            paths.Add(uri.AbsolutePath);
            if (uri.AbsolutePath == "/api/status") return IntelligenceJson(localOnly);
            if (uri.AbsolutePath == "/api/tags")
                return IntelligenceJson("""
                    {"models":[{"name":"fixture:latest","size":123},
                    {"name":"cloud-alias:latest","size":123,"remote_host":"https://ollama.com"},
                    {"name":"other:cloud","size":123},
                    {"name":"embedding:latest","size":123,"capabilities":["embedding"]}]}
                    """);
            if (uri.AbsolutePath == "/api/show") return IntelligenceJson("""{"capabilities":["completion"]}""");
            if (uri.AbsolutePath == "/api/ps") return IntelligenceJson("""{"models":[{"name":"fixture:latest"}]}""");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var json = body.RootElement;
            Check(request.Method == HttpMethod.Post && json.GetProperty("model").GetString() == input.Model &&
                  json.GetProperty("messages")[1].GetProperty("content").GetString() == input.Input &&
                  json.GetProperty("stream").GetBoolean() && json.GetProperty("keep_alive").GetString() == "90s" &&
                  json.GetProperty("options").GetProperty("num_thread").GetInt32() is >= 4 and <= 8 &&
                  !json.TryGetProperty("tools", out _), "Generation sends one bounded, tool-free request and keeps one model warm for follow-ups");
            return IntelligenceJson("""{"message":{"role":"assistant","content":"Mira."},"done":true,"done_reason":"length"}""");
        }));
        Check((await provider.ListModelsAsync(default)).SequenceEqual(["fixture:latest"]), "Model listing filters cloud and embedding models");
        var result = await provider.GenerateAsync(input, default);
        Check(result is { Text: "Mira.", ReachedOutputLimit: true } &&
              paths.SequenceEqual(["/api/status", "/api/tags", "/api/status", "/api/show", "/api/ps", "/api/chat"]),
            "Generation verifies local mode and model capability before sending note text");

        using var cloudEnabled = new OllamaTextProvider(new IntelligenceHttp((request, _) =>
        {
            Check(request.RequestUri!.AbsolutePath == "/api/status" && request.Content is null, "Cloud check carries no note text");
            return Task.FromResult(IntelligenceJson("""{"cloud":{"disabled":false}}"""));
        }));
        try { await cloudEnabled.GenerateAsync(input, default); Check(false, "Cloud-enabled server rejected"); }
        catch (IOException ex) { Check(ex.Message.Contains("OLLAMA_NO_CLOUD"), "Cloud-enabled server rejected before sending note text"); }

        using var remoteAlias = new OllamaTextProvider(new IntelligenceHttp((request, _) =>
        {
            var response = request.RequestUri!.AbsolutePath switch
            {
                "/api/status" => localOnly,
                "/api/show" => """{"capabilities":["completion"],"remote_model":"remote"}""",
                _ => throw new InvalidOperationException("Sent note text for a remote alias.")
            };
            return Task.FromResult(IntelligenceJson(response));
        }));
        try { await remoteAlias.GenerateAsync(input, default); Check(false, "Remote alias rejected"); }
        catch (IOException ex) { Check(ex.Message.Contains("local text generation"), "Remote alias rejected before sending note text"); }

        using var abort = new CancellationTokenSource();
        using var slow = new OllamaTextProvider(new IntelligenceHttp(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/status") return IntelligenceJson(localOnly);
            if (request.RequestUri.AbsolutePath == "/api/show") return IntelligenceJson("""{"capabilities":["completion"]}""");
            if (request.RequestUri.AbsolutePath == "/api/ps") return IntelligenceJson("""{"models":[{"name":"fixture:latest"}]}""");
            abort.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Cancelled generation continued.");
        }));
        try { await slow.GenerateAsync(input, abort.Token); Check(false, "Generation cancellation"); }
        catch (OperationCanceledException) { Check(true, "Cancellation reaches the in-flight request"); }

        var reasoningStages = new List<IntelligenceStage>();
        var visibleText = new List<string>();
        var chatRequests = 0;
        using var capped = new OllamaTextProvider(new IntelligenceHttp(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/status") return IntelligenceJson(localOnly);
            if (request.RequestUri.AbsolutePath == "/api/show") return IntelligenceJson("""{"capabilities":["completion","thinking"]}""");
            if (request.RequestUri.AbsolutePath == "/api/ps")
                return IntelligenceJson($$"""{"models":[{"name":"{{IntelligenceService.PrimaryModel}}"}]}""");
            using var chat = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Check(chat.RootElement.GetProperty("think").GetBoolean() == (++chatRequests == 1),
                "A capped Thinking reply changes reasoning at the inference API for the finishing pass");
            return chatRequests == 1
                ? IntelligenceJson("""
                    {"message":{"role":"assistant","content":"","thinking":"An assessment based on the note."},"done":false}
                    {"message":{"role":"assistant","content":""},"done":true,"done_reason":"length"}
                    """)
                : IntelligenceJson("""{"message":{"role":"assistant","content":"Mira will bring the draft."},"done":true}""");
        }));
        var finished = await capped.GenerateAsync(input with { Model = IntelligenceService.PrimaryModel, Profile = QwenProfile.Thinking },
            default, chunk => { visibleText.Add(chunk); return Task.CompletedTask; },
            stage => { reasoningStages.Add(stage); return Task.CompletedTask; });
        Check(reasoningStages.Contains(IntelligenceStage.Thinking) && reasoningStages.Contains(IntelligenceStage.Finalizing) &&
            finished.Text == "Mira will bring the draft." && visibleText.SequenceEqual([finished.Text]),
            "Only the finished answer is returned after a capped reasoning pass");
    }

    private static HttpResponseMessage IntelligenceJson(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class IntelligenceHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private static void NoteAssistantChecks(string temp, string shots, string? liveModel = null)
    {
        var app = CreateTestApplication();
        var workspace = new Workspace(Path.Combine(temp, "assistant"));
        var note = workspace.CreateNote("Launch checklist", "Mira will bring the blue folder on Thursday. Dev will book the room.", null, null);
        var requests = 0;
        OllamaTextProvider Fixture() => new(new IntelligenceHttp((request, _) =>
        {
            Interlocked.Increment(ref requests);
            var json = request.RequestUri!.AbsolutePath switch
            {
                "/api/status" => """{"cloud":{"disabled":true}}""",
                "/api/tags" => """{"models":[{"name":"fixture:latest","size":123}]}""",
                "/api/show" => """{"capabilities":["completion"]}""",
                "/api/ps" => """{"models":[{"name":"fixture:latest"}]}""",
                "/api/chat" => """{"message":{"role":"assistant","content":"Mira will bring the blue folder."},"done":true}""",
                _ => throw new InvalidOperationException("Unexpected model request.")
            };
            return Task.FromResult(IntelligenceJson(json));
        }));
        var window = new MainWindow(workspace, new Preferences(), isolated: true,
            createTextProvider: liveModel is null ? Fixture : null)
        {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        var previousContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(window.Dispatcher));
        try
        {
            window.Show();
            Pump();
            var host = Get<ContentControl>(window, "NoteAssistantHost");
            Check(host.Content is null, "Notes starts without constructing the assistant");
            Button AssistantButton() => Buttons(window).Single(button => AutomationProperties.GetAutomationId(button) == "OpenNoteAssistant");
            Check(window.ExecuteSearchRequest(new(WorkspaceOperation.Open, SearchKind.Note, note.Info.Id)).Success, "Open a fixture note");
            OpenWorkspaceMenuItem(window, "Note intelligence");
            var pane = host.Content is Grid backdrop && backdrop.Children[0] is NoteAssistantPane assistant
                ? assistant : throw new InvalidOperationException("Missing Notes AI pane.");
            Check(pane.SourceTitle.Text == note.Info.Title && pane.Generate.IsEnabled && requests == 0 &&
                pane.Feedback.Text == "Choose a task for this note.", "Opening AI identifies the source and waits for an explicit generation");
            Check(!Get<FrameworkElement>(window, "WorkspaceLayout").IsEnabled, "The AI panel protects the open note while reviewing a draft");

            pane.Tasks.SelectedIndex = 2;
            Check(pane.QuestionControls.IsVisible && pane.Question.MaxLength == NoteAssistant.MaxQuestionLength &&
                !pane.Generate.IsEnabled, "Question mode reveals the input and requires a question");
            pane.Question.Text = "Who will bring the blue folder?";
            Check(pane.Generate.IsEnabled, "Entering a question enables generation");
            window.Width = 400;
            window.Height = 590;
            Pump();
            Click(pane.Generate);
            WaitForAssistant(pane, TimeSpan.FromSeconds(190));
            Check(pane.Result.IsVisible && pane.Reply.Text.Contains("Mira", StringComparison.OrdinalIgnoreCase) &&
                (liveModel is not null || requests == 3), $"Notes renders the reply from the configured provider. {pane.Feedback.Text}");
            Directory.CreateDirectory(shots);
            Shot(window, shots, "notes-ai-400", 400, 590);
            Shot(window, shots, "notes-ai-800", 800, 650);
            Shot(window, shots, "notes-ai-1200", 1200, 800);
            Click(pane.ClosePane);
            Check(host.Content is null && Get<FrameworkElement>(window, "WorkspaceLayout").IsEnabled,
                "Closing AI restores the workspace and clears the session UI");
            Click(AssistantButton());
            Check(host.Content is not null &&
                window.ExecuteSearchRequest(new(WorkspaceOperation.Open, SearchKind.Note, note.Info.Id)).Success && host.Content is null,
                "Ordinary Search can still open a note while the AI panel is displayed");
            Check(workspace.Notes[note.Info.Id] == note, "Opening and using AI preserves the original note");
        }
        finally
        {
            window.Close();
            app.Shutdown();
            SynchronizationContext.SetSynchronizationContext(previousContext);
        }
    }

    private static void WaitForAssistant(NoteAssistantPane pane, TimeSpan limit)
    {
        var timer = Stopwatch.StartNew();
        while (pane.Cancel.Visibility == Visibility.Visible)
        {
            if (timer.Elapsed > limit) throw new TimeoutException(pane.Feedback.Text);
            Pump(25);
        }
    }
}
