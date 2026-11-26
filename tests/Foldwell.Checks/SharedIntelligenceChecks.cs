using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using Foldwell.Storage;
using Titanium.Intelligence;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static async Task SharedIntelligenceChecks(string temp)
    {
        using var workspace = new Workspace(Path.Combine(temp, "knowledge-fixture"));
        var project = workspace.SaveProject(new Project(Guid.NewGuid(), "Fieldwork", "", "sage", false));
        var note = workspace.CreateNote("Spectrometer calibration", "Mira will calibrate the spectrometer on Monday.", project.Id, null);
        var path = workspace.NotePath(note.Info.Id);
        var before = File.ReadAllBytes(path);
        var store = new KnowledgeStore(workspace.Root);
        Check(store.Status() is { Pending: 1, Indexed: 0 }, "New note is pending before explicit analysis");
        var inference = new FixtureInference();
        using var service = new IntelligenceService(inference);
        var update = new IntelligenceRequest(IntelligenceOperation.UpdateDatabase, workspace.Root);
        var result = await service.ExecuteAsync(update, CancellationToken.None);
        Check(result.Database is { Pending: 0, Indexed: 1, Findings: 1 }, "Update stores only findings backed by exact source evidence");
        Check(File.ReadAllBytes(path).SequenceEqual(before), "Intelligence leaves the original note bytes intact");
        await service.ExecuteAsync(update, CancellationToken.None);
        Check(inference.Analyses == 1, "An unchanged incremental update skips analytical inference");
        var response = await service.ExecuteAsync(new(IntelligenceOperation.Ask, workspace.Root, Question: "Who calibrates the spectrometer?"),
            CancellationToken.None);
        Check(response.Sources?.Single() is { Project: "Fieldwork", Entry: var id } && id == note.Info.Id,
            "A query returns stable workspace source and project context");
        Check(new KnowledgeStore(workspace.Root).Read().Conversation.Length == 1, "Shared conversation persists between clients");
        using (var retrieval = new CancellationTokenSource())
        {
            try
            {
                await service.ExecuteAsync(new(IntelligenceOperation.Ask, workspace.Root, Question: "Read my calibration notes"),
                    retrieval.Token, progress: stage =>
                    {
                        if (stage == IntelligenceStage.Retrieving) retrieval.Cancel();
                        return Task.CompletedTask;
                    });
                Check(false, "Retrieval can be cancelled");
            }
            catch (OperationCanceledException)
            {
                Check(store.Read().Conversation.Length == 1, "Stop during retrieval prevents the request from writing a conversation turn");
            }
        }
        note = workspace.SaveNote(note with { Body = "The spectrometer owner will be confirmed Tuesday." });
        Check(store.Status() is { Pending: 1, Indexed: 0 }, "Editing marks the source pending without a model call");
        var afterEdit = await service.ExecuteAsync(new(IntelligenceOperation.Ask, workspace.Root, Question: "Who calibrates the spectrometer?"),
            CancellationToken.None);
        Check(afterEdit.Sources?.Single().Entry == note.Info.Id, "A pending revision is available through live lexical retrieval");
        await service.ExecuteAsync(update, CancellationToken.None);
        Check(inference.Analyses == 2 && store.Status() is { Pending: 0 }, "Changed source is reprocessed on request");
        workspace.SaveNote(note with { Info = note.Info with { State = EntryState.Trash } });
        await service.ExecuteAsync(update, CancellationToken.None);
        Check(store.Read().Sources.Length == 0 && File.Exists(path), "Trashed source disappears from the derived database and retains its file");

        var name = $"Titanium.Check.{Guid.NewGuid():N}";
        using var listener = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var listen = IntelligenceChannel.ListenAsync(name, service, TimeSpan.FromSeconds(2), listener.Token);
        await using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await pipe.ConnectAsync(listener.Token);
            var request = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new IntelligenceRequest(IntelligenceOperation.Generate,
                Generation: new(IntelligenceService.PrimaryModel, "Wait", "Fixture", true)), KnowledgeStore.Json);
            await pipe.WriteAsync(BitConverter.GetBytes(request.Length), listener.Token);
            await pipe.WriteAsync(request, listener.Token);
            await inference.InFlight.Task.WaitAsync(listener.Token);
        }
        await inference.Cancelled.Task.WaitAsync(listener.Token);
        Check(true, "Disconnect cancels an in-flight named-pipe inference job");
        await listen;

        var globalInference = new FixtureInference();
        using var globalService = new IntelligenceService(globalInference);
        var wait = new IntelligenceRequest(IntelligenceOperation.Generate,
            Generation: new(IntelligenceService.PrimaryModel, "Wait", "Fixture", true));
        var first = globalService.ExecuteAsync(wait, default);
        await globalInference.InFlight.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = globalService.ExecuteAsync(wait, default);
        await globalService.ExecuteAsync(new(IntelligenceOperation.StopAll), default);
        foreach (var operation in new[] { first, second })
        {
            try { await operation.WaitAsync(TimeSpan.FromSeconds(3)); Check(false, "Global cancellation"); }
            catch (OperationCanceledException) { Check(true, "Global Stop cancels active and queued inference"); }
        }
        Check((await globalService.ExecuteAsync(wait with { Generation = wait.Generation! with { Instructions = "Answer" } }, default)).Generation is not null,
            "Global Stop allows a subsequent request");
    }

    private static async Task LiveIntelligenceChecks(string temp, string exe, string runtime)
    {
        using var workspace = new Workspace(Path.Combine(temp, "live-knowledge"));
        var note = workspace.CreateNote("Project Moonstone calibration", "Mira will calibrate Project Moonstone's spectrometer on Monday. " +
            "Calibration uses the blue reference lamp. The team still needs to verify temperature drift.", null, null);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        using var broker = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe))
        { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { IntelligenceChannel.BrokerArgument } })
            ?? throw new IOException("Could not launch the isolated live broker.");
        try
        {
            var models = await Send(new(IntelligenceOperation.Models));
            Check(models.Models?.Any(model => model.Contains("Qwen3.5", StringComparison.OrdinalIgnoreCase)) == true,
                "Live broker discovers Qwen3.5-4B");
            var update = await Send(new(IntelligenceOperation.UpdateDatabase, workspace.Root, Quiet: false));
            Console.WriteLine($"INDEX {System.Text.Json.JsonSerializer.Serialize(update.Database)} · embedding {update.EmbeddingModel}");
            Check(update.Database is { Indexed: 1, Pending: 0, Findings: > 0 } && update.EmbeddingModel is not null,
                "Real analysis and embeddings build a source-linked intelligence database");
            var chunks = 0;
            var answer = await IntelligenceChannel.StreamReplyAsync(new(IntelligenceOperation.Ask, workspace.Root,
                Question: "Who will calibrate the Project Moonstone spectrometer, and when?", Quiet: false), _ => chunks++, deadline.Token);
            Check(chunks > 1 && answer.Generation?.Metrics?.FirstTextMs is > 0,
                "The broker streams multiple Qwen text chunks before its final reply");
            Check(answer.Generation is { Metrics: { OutputTokens: > 0 } metrics } generation && metrics.Runtime == runtime &&
                  generation.Text.Contains("Mira", StringComparison.OrdinalIgnoreCase) &&
                  generation.Text.Contains("Monday", StringComparison.OrdinalIgnoreCase) &&
                  answer.Sources?.Single().Entry == note.Info.Id && answer.EmbeddingModel is not null,
                "Real inference answers from the indexed note with semantic retrieval and measured token counts");
            Console.WriteLine($"INFERENCE {System.Text.Json.JsonSerializer.Serialize(answer.Generation?.Metrics)}");
            var history = await Send(new(IntelligenceOperation.History, workspace.Root));
            Check(history.Conversation?.Single().Sources.Single().Entry == note.Info.Id,
                "A fresh pipe client can read the same model conversation");
            if (runtime == "Ollama")
            {
                var tool = await Send(new(IntelligenceOperation.Ask, workspace.Root,
                    Question: "Can you check the current local time on this computer?", Quiet: false, UseTools: true));
                Check(tool.UsedTools?.Contains("get_local_time") == true, "Qwen uses the result of the allowlisted Windows time tool");
                var second = workspace.CreateNote("Temperature and reference lamp", "At higher room temperatures the blue reference lamp changes intensity. " +
                    "The team has not measured spectrometer calibration error across room temperatures.", null, null);
                await Send(new(IntelligenceOperation.UpdateDatabase, workspace.Root, Quiet: false));
                var discovery = await Send(new(IntelligenceOperation.ResearchLeads, workspace.Root, Quiet: false));
                Check(discovery.Sources is { Length: 2 } sources && sources.Any(source => source.Entry == second.Info.Id) &&
                    discovery.Generation is { Text.Length: > 40 } leads && leads.Text.Contains("temperature", StringComparison.OrdinalIgnoreCase),
                    "Qwen generates research questions from two distinct indexed notes");
            }
            if (Environment.GetEnvironmentVariable("TITANIUM_QA_DOCUMENT") is { } document)
            {
                var parsed = await Send(new(IntelligenceOperation.AnalyzeDocument, Question: "Which team approved the permit?",
                    Attachment: document, Quiet: false));
                Check(parsed.Generation?.Text.Contains("Cedar", StringComparison.OrdinalIgnoreCase) == true,
                    "Qwen answers from a real local attachment");
            }
            if (Environment.GetEnvironmentVariable("TITANIUM_QA_SCREENSHOT") is { } screenshot)
            {
                var vision = await Send(new(IntelligenceOperation.AnalyzeScreenshot, Question: "What is the access code displayed?",
                    Attachment: screenshot, Quiet: false));
                Check(vision.Generation?.Text.Contains("4837", StringComparison.OrdinalIgnoreCase) == true,
                    "Local visual inference reads the code on a user-selected screenshot fixture");
                Console.WriteLine($"VISION {System.Text.Json.JsonSerializer.Serialize(vision.Generation?.Metrics)}");
            }
            Check(workspace.Notes[note.Info.Id] == note, "The live pipeline preserves the original note");
        }
        finally
        {
            if (!broker.HasExited) { broker.Kill(entireProcessTree: true); await broker.WaitForExitAsync(); }
        }
        Task<IntelligenceReply> Send(IntelligenceRequest request) => IntelligenceChannel.SendAsync(request, deadline.Token, startIfMissing: false);
    }

    private sealed class FixtureInference : IInferenceProvider
    {
        internal int Analyses { get; private set; }
        internal TaskCompletionSource InFlight { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string[]> ListModelsAsync(CancellationToken cancellation) => Task.FromResult(new[] { IntelligenceService.PrimaryModel });
        public async Task<TextGenerationResult> GenerateAsync(TextGenerationRequest request, CancellationToken cancellation)
        {
            if (request.Instructions == "Wait")
            {
                InFlight.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, cancellation); }
                finally { if (cancellation.IsCancellationRequested) Cancelled.TrySetResult(); }
            }
            if (!request.Structured) return new("Mira will calibrate the spectrometer.", false);
            Analyses++;
            return new("""
                {"findings":[{"kind":"knowledge","topic":["Lab","Calibration"],"text":"A scheduled calibration","evidence":"calibrate the spectrometer"},
                {"kind":"hypothesis","topic":["Lab"],"text":"Unsupported claim","evidence":"This never appeared in the note"}]}
                """, false);
        }
        public void Dispose() { }
    }
}
