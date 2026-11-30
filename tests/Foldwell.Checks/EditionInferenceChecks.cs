using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Foldwell.Storage;
using Titanium.Intelligence;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static async Task InstalledEditionInference(string temp)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        using var workspace = new Workspace(Path.Combine(temp, "installed-edition"));
        workspace.CreateNote("Mercury installation fixture", "The sample project code is Cedar.", null, null);
        var before = await IntelligenceChannel.SendAsync(new(IntelligenceOperation.RuntimeStatus), deadline.Token, false);
        var clock = Stopwatch.StartNew();
        try
        {
            var reply = await IntelligenceChannel.StreamReplyAsync(new(IntelligenceOperation.Ask, workspace.Root,
                Question: "Using the note, give the project's code in one word.", ResidencySeconds: 30), _ => { }, deadline.Token);
            Check(reply.Generation?.Text.Contains("Cedar", StringComparison.OrdinalIgnoreCase) == true &&
                reply.Sources is { Length: > 0 }, "The installed broker answers a synthetic workspace question with a source");
            var current = (await IntelligenceChannel.SendAsync(new(IntelligenceOperation.RuntimeStatus), deadline.Token, false)).Runtime;
            Check(current is { Loaded: true, GpuBytes: > 0 }, "The installed broker uses GPU offload");
            Console.WriteLine($"METRIC installed Qwen {current!.GpuBytes / 1048576d:F1} MiB VRAM · reply and status check {clock.Elapsed.TotalMilliseconds:F1} ms");
        }
        finally
        {
            if (before.Runtime is { Loaded: false })
                await IntelligenceChannel.SendAsync(new(IntelligenceOperation.ReleaseModel), deadline.Token, false);
        }
    }

    private static async Task EditionInferenceResources(string temp, string executable, bool baseline)
    {
        var port = Environment.GetEnvironmentVariable("TITANIUM_OLLAMA_PORT")
            ?? throw new InvalidOperationException("Use a reserved test port in TITANIUM_OLLAMA_PORT.");
        if (!int.TryParse(port, out var testPort) || testPort is <= 11434 or > 65535)
            throw new InvalidOperationException("Use a test port above 11434 to keep the ordinary Ollama server separate.");
        Environment.SetEnvironmentVariable("TITANIUM_QA_BROKER", Guid.NewGuid().ToString("N"));
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{testPort}/"), Timeout = TimeSpan.FromSeconds(2) };
        var clock = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var fixture = new Workspace(Path.Combine(temp, "edition-ai"));
        fixture.CreateNote("Field test facts", "Juniper is the project's code name. The field test starts on Tuesday.", null, null);
        using var broker = Process.Start(new ProcessStartInfo(Path.GetFullPath(executable))
        { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { IntelligenceChannel.BrokerArgument } })
            ?? throw new IOException("Could not launch the edition benchmark broker.");
        try
        {
            var state = await IntelligenceChannel.SendAsync(new(IntelligenceOperation.Reconnect), deadline.Token, false);
            Check(state.Runtime is { Installed: true, Loaded: false }, "Isolated Ollama connects with no model resident");
            Console.WriteLine($"METRIC runtime connect {clock.Elapsed.TotalMilliseconds:F1} ms · {state.Runtime!.RuntimeVersion}");
            Snapshot("connected with no GPU model");
            using var sampling = new CancellationTokenSource();
            var sampler = SampleWhileRunning(sampling.Token);
            clock.Restart();
            IntelligenceReply reply;
            try
            {
                reply = await IntelligenceChannel.StreamReplyAsync(new(IntelligenceOperation.Ask, fixture.Root,
                    Question: "Using the workspace notes, what is the field test project code name? Give a one-word answer.",
                    ResidencySeconds: baseline ? 90 : 30), _ => { }, deadline.Token);
            }
            finally { await sampling.CancelAsync(); await sampler; }
            Check(reply.Generation?.Text.Contains("Juniper", StringComparison.OrdinalIgnoreCase) == true &&
                reply.Sources is { Length: > 0 }, "Full answers from a synthetic workspace and cites the source");
            Console.WriteLine($"METRIC inference elapsed {clock.Elapsed.TotalMilliseconds:F1} ms · first text after load {reply.Generation!.Metrics?.FirstTextMs:F1} ms");
            var resident = (await IntelligenceChannel.SendAsync(new(IntelligenceOperation.RuntimeStatus), deadline.Token, false)).Runtime;
            Check(resident is { GpuBytes: > 0, Loaded: true }, "Qwen reports GPU-resident memory");
            Console.WriteLine($"METRIC model GPU {resident!.GpuBytes / 1048576d:F2} MiB · model resident {resident.ResidentBytes / 1048576d:F2} MiB");
            await Task.WhenAny(broker.WaitForExitAsync(deadline.Token), Task.Delay(55000, deadline.Token));
            Console.WriteLine($"METRIC broker alive after idle observation {(!broker.HasExited)}");
            using var endpoint = await ReadModels();
            var modelCount = endpoint?.RootElement.GetProperty("models").GetArrayLength();
            Console.WriteLine($"METRIC endpoint models after idle {modelCount?.ToString() ?? "endpoint closed"}");
            Snapshot("after inactivity");
            if (!baseline)
                Check(broker.HasExited && endpoint is null,
                    "Managed broker, Ollama server and runner release all memory after inactivity");
        }
        finally
        {
            // The old broker leaves its isolated Ollama server running. Stop only new
            // Ollama processes from the dedicated benchmark, never the user's server.
            if (!broker.HasExited) { broker.Kill(entireProcessTree: true); await broker.WaitForExitAsync(); }
            foreach (var runtime in OllamaProcesses())
                using (runtime)
                    if (!runtime.HasExited) runtime.Kill(entireProcessTree: true);
        }

        async Task<JsonDocument?> ReadModels()
        {
            try { return await http.GetFromJsonAsync<JsonDocument>("api/ps", deadline.Token); }
            catch (HttpRequestException) { return null; }
        }

        async Task SampleWhileRunning(CancellationToken token)
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));
                while (await timer.WaitForNextTickAsync(token)) Snapshot("inference sample");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        void Snapshot(string phase)
        {
            if (!broker.HasExited)
                Console.WriteLine($"METRIC {phase} broker PID {broker.Id} · {ProcessResources.Memory(broker)} · CPU {broker.TotalProcessorTime.TotalMilliseconds:F1} ms");
            foreach (var process in OllamaProcesses())
                using (process)
                    if (!process.HasExited)
                        Console.WriteLine($"METRIC {phase} Ollama PID {process.Id} · {ProcessResources.Memory(process)} · CPU {process.TotalProcessorTime.TotalMilliseconds:F1} ms");
        }

        IEnumerable<Process> OllamaProcesses()
        {
            var processes = Process.GetProcessesByName("ollama");
            var origins = processes.Select(process => (Process: process, Parent: ProcessResources.ParentId(process))).ToArray();
            var servers = origins.Where(item => item.Parent == broker.Id).Select(item => item.Process.Id).ToHashSet();
            foreach (var item in origins)
                if (servers.Contains(item.Process.Id) || item.Parent is int parent && servers.Contains(parent))
                    yield return item.Process;
                else item.Process.Dispose();
        }
    }
}
