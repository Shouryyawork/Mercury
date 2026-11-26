using System.Diagnostics;
using System.IO;
using Foldwell.Storage;
using Titanium.Intelligence;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static async Task MercuryReconnect(string executable)
    {
        using var broker = Process.Start(new ProcessStartInfo(Path.GetFullPath(executable))
        { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { IntelligenceChannel.BrokerArgument } })
            ?? throw new IOException("Could not launch the Mercury broker.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var clock = Stopwatch.StartNew();
            var status = await IntelligenceChannel.SendAsync(new(IntelligenceOperation.Reconnect), deadline.Token, false);
            Check(status.Runtime is { Installed: true, ThinkingSupported: true }, "Mercury reconnect starts the installed local-only runtime");
            Console.WriteLine($"METRIC cold runtime reconnect {clock.Elapsed.TotalSeconds:F2}s, Qwen loaded={status.Runtime!.Loaded}");
        }
        finally { if (!broker.HasExited) { broker.Kill(); await broker.WaitForExitAsync(); } }
    }

    private static async Task LiveMercuryRelease(string temp, string executable, string sourceWorkspace)
    {
        var copy = Path.Combine(temp, "private");
        Directory.CreateDirectory(copy);
        File.Copy(Path.Combine(sourceWorkspace, ".foldwell.json"), Path.Combine(copy, ".foldwell.json"));
        foreach (var (folder, pattern) in new[] { ("notes", "*.md"), ("projects", "*.json"), ("recordings", "*.json"), ("transcripts", "*.json") })
        {
            var original = Path.Combine(sourceWorkspace, folder);
            if (!Directory.Exists(original)) continue;
            var destination = Path.Combine(copy, folder);
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(original, pattern))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        var fixturePath = Path.Combine(temp, "fixture");
        using var fixture = new Workspace(fixturePath);
        var projectA = fixture.SaveProject(new(Guid.NewGuid(), "Northstar", "Release a local accessibility tool.", "sage", false));
        var projectB = fixture.SaveProject(new(Guid.NewGuid(), "Brookline", "Prototype a mapping tool.", "sage", false));
        fixture.CreateNote("Northstar release criteria", "Northstar passed eight acceptance scenarios. One pilot customer is waiting. The signed build is ready.", projectA.Id, null);
        fixture.CreateNote("Brookline prototype risks", "Brookline has no user feedback and the map data agreement is unresolved. There is no release build.", projectB.Id, null);
        fixture.CreateNote("Development projects decision", "Continue the project with validated demand and a lower release risk. The team can only advance one development project this month.", null, null);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(9));
        using var broker = Process.Start(new ProcessStartInfo(Path.GetFullPath(executable))
        { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { IntelligenceChannel.BrokerArgument } })
            ?? throw new IOException("Could not launch the isolated Mercury broker.");
        try
        {
            var state = (await Send(new(IntelligenceOperation.Reconnect))).Runtime;
            Check(state is { Installed: true, ThinkingSupported: true, InstalledBytes: > 0 }, "Live runtime supports both Qwen profiles");
            Console.WriteLine($"RUNTIME {state!.Model}, {state.Parameters}, {state.Quantization}, Ollama {state.RuntimeVersion}");
            const string question = "Which of my development projects should I continue working on based on my notes? Give a brief recommendation and cite the evidence.";
            var thread = Guid.NewGuid();
            var fast = await Ask(fixture.Root, question, QwenProfile.Fast, thread);
            Console.WriteLine($"FIXTURE Fast sources {fast.Reply.Sources?.Length}, Northstar={fast.Reply.Generation?.Text.Contains("Northstar", StringComparison.OrdinalIgnoreCase)}");
            Check(fast.Stages.Contains(IntelligenceStage.Generating) && !fast.Stages.Contains(IntelligenceStage.Thinking) &&
                fast.Chunks > 1 && fast.Reply.Sources is { Length: >= 2 } &&
                fast.Reply.Generation?.Text.Contains("Northstar", StringComparison.OrdinalIgnoreCase) == true,
                "Qwen Fast streams and supports a project recommendation from several unindexed sources");
            var thinking = await Ask(fixture.Root,
                "Compare both options again. Which Brookline risk would change your previous recommendation if resolved? Cite your evidence.",
                QwenProfile.Thinking, thread);
            Check(thinking.Stages.Contains(IntelligenceStage.Thinking) && thinking.Stages.Contains(IntelligenceStage.Generating) &&
                thinking.Reply.Generation?.Text.Contains("Brookline", StringComparison.OrdinalIgnoreCase) == true,
                "Qwen Thinking emits reasoning activity and completes a follow-up in the same thread");
            Check((await Send(new(IntelligenceOperation.History, fixture.Root))).Conversation?.Count(turn => turn.Thread == thread) == 2,
                "A second pipe client reads both profile replies in the same conversation");
            var actual = await Ask(copy, question, QwenProfile.Fast, Guid.NewGuid());
            Check(actual.Reply.Sources is { Length: >= 2 } && actual.Reply.Generation is { Text.Length: > 32 },
                "The real workspace copy answers the development-project question from multiple local sources");
            Console.WriteLine($"WORKSPACE citations {actual.Reply.Sources!.Length}, tool-free, content omitted");

            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            try
            {
                await IntelligenceChannel.StreamReplyAsync(new(IntelligenceOperation.Ask, fixture.Root,
                    Question: question, Profile: QwenProfile.Fast), _ => cancel.Cancel(), cancel.Token);
                Check(false, "Live Stop interrupts the active response");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            { Check(true, "Live Stop interrupts the active response after text starts"); }
            var loaded = (await Send(new(IntelligenceOperation.RuntimeStatus))).Runtime;
            Check(loaded is { Loaded: true }, "Stopping keeps Qwen loaded for follow-ups");
            Console.WriteLine($"RESIDENCY model {loaded!.ResidentBytes / 1048576d:F1} MiB, GPU {loaded.GpuBytes / 1048576d:F1} MiB");
            await Send(new(IntelligenceOperation.ReleaseModel));
            Check((await Send(new(IntelligenceOperation.RuntimeStatus))).Runtime is { Loaded: false },
                "Release AI memory explicitly unloads the active model");
        }
        finally
        {
            if (!broker.HasExited) { broker.Kill(); await broker.WaitForExitAsync(); }
        }

        Task<IntelligenceReply> Send(IntelligenceRequest request) => IntelligenceChannel.SendAsync(request, deadline.Token, false);

        async Task<(IntelligenceReply Reply, IntelligenceStage[] Stages, int Chunks)> Ask(string root, string question, QwenProfile profile, Guid thread)
        {
            var chunks = 0;
            var stages = new List<IntelligenceStage>();
            var clock = Stopwatch.StartNew();
            var reply = await IntelligenceChannel.StreamReplyAsync(new(IntelligenceOperation.Ask, root,
                Question: question, Profile: profile, Thread: thread), _ => chunks++, deadline.Token, stages.Add);
            Console.WriteLine($"{profile} elapsed {clock.Elapsed.TotalSeconds:F2}s, first text {reply.Generation?.Metrics?.FirstTextMs:F0}ms after load, {chunks} chunks");
            return (reply, stages.ToArray(), chunks);
        }
    }
}
