using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;

namespace Titanium.Intelligence;

[SupportedOSPlatform("windows")]
internal static class IntelligenceChannel
{
    internal const string BrokerArgument = "--intelligence-broker";
    private const int MaxPacket = 1024 * 1024;

    private static string Name()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var name = $"Titanium.Intelligence.v3.{identity.User!.Value}.{process.SessionId}";
        return Guid.TryParseExact(Environment.GetEnvironmentVariable("TITANIUM_QA_BROKER"), "N", out var isolated)
            ? $"{name}.{isolated:N}" : name;
    }

    private static string StopMarker() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Foldwell", Name() + ".stop");

    internal static IDisposable ObserveStopAll(CancellationTokenSource work)
    {
        var marker = StopMarker();
        var started = ReadMarker(marker);
        var directory = Path.GetDirectoryName(marker)!;
        Directory.CreateDirectory(directory);
        var watcher = new FileSystemWatcher(directory, Path.GetFileName(marker))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
        };
        watcher.Changed += (_, _) => Check();
        watcher.Created += (_, _) => Check();
        watcher.Renamed += (_, _) => Check();
        watcher.Error += (_, _) => Check();
        watcher.EnableRaisingEvents = true;
        Check();
        return watcher;

        void Check()
        {
            if (ReadMarker(marker) == started) return;
            try { _ = work.CancelAsync(); }
            catch (ObjectDisposedException) { }
        }
    }

    private static string? ReadMarker(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task StopAllAsync(CancellationToken token)
    {
        var path = StopMarker();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var value = Guid.NewGuid().ToString("N");
        var temporary = path + "." + value + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, value, token).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        await SendAsync(new(IntelligenceOperation.StopAll), token).ConfigureAwait(false);
    }

    internal static async Task<IntelligenceReply> SendAsync(IntelligenceRequest request, CancellationToken token, bool startIfMissing = true)
    {
        await using var pipe = await ConnectAsync(token, startIfMissing).ConfigureAwait(false);
        await WriteAsync(pipe, request, token).ConfigureAwait(false);
        var response = await ReadAsync<IntelligenceReply>(pipe, token).ConfigureAwait(false);
        if (response.Error is { } errorMessage) throw new IOException(errorMessage);
        if (response.Stopped) throw new OperationCanceledException("Mercury AI activity was stopped.");
        return response;
    }

    internal static async Task<IntelligenceReply> StreamReplyAsync(IntelligenceRequest request, Action<string> partial,
        CancellationToken token, Action<IntelligenceStage>? progress = null)
    {
        await using var pipe = await ConnectAsync(token, startIfMissing: true).ConfigureAwait(false);
        await WriteAsync(pipe, request with { Stream = true }, token).ConfigureAwait(false);
        while (true)
        {
            var response = await ReadAsync<IntelligenceReply>(pipe, token).ConfigureAwait(false);
            if (response.Error is { } error) throw new IOException(error);
            if (response.Stopped) throw new OperationCanceledException("Mercury AI activity was stopped.");
            if (response.Stage is { } stage) { progress?.Invoke(stage); continue; }
            if (response.Delta is not { } delta) return response;
            partial(delta);
        }
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken token, bool startIfMissing)
    {
        var name = Name();
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            try { await pipe.ConnectAsync(startIfMissing ? 150 : 4500, token).ConfigureAwait(false); }
            catch (TimeoutException) when (startIfMissing)
            {
                var exe = Environment.ProcessPath ?? throw new IOException("The Mercury application path is unavailable.");
                var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add(BrokerArgument);
                using var process = Process.Start(start) ?? throw new IOException("Mercury Core could not start.");
                await pipe.ConnectAsync(4500, token).ConfigureAwait(false);
            }
            return pipe;
        }
        catch (Exception error)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            if (error is TimeoutException or Win32Exception) throw new IOException("Mercury Core did not respond.", error);
            throw;
        }
    }

    internal static int RunBroker()
    {
        var name = Name();
        using var instance = new Mutex(true, @"Local\" + name, out var first);
        if (!first) return 0;
        var port = 11434;
        if (int.TryParse(Environment.GetEnvironmentVariable("TITANIUM_OLLAMA_PORT"), out var configured) &&
            configured is > 0 and <= 65535) port = configured;
        var provider = new OllamaTextProvider(port);
        using var service = new IntelligenceService(provider);
        ListenAsync(name, service, provider.BrokerIdle, idlePolicy: () => provider.BrokerIdle).GetAwaiter().GetResult();
        return 0;
    }

    internal static async Task ListenAsync(string name, IntelligenceService service, TimeSpan idle, CancellationToken token = default,
        Func<TimeSpan>? idlePolicy = null)
    {
        var active = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                active.RemoveAll(work => work.IsCompleted);
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
                var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    var connection = pipe.WaitForConnectionAsync(waiting.Token);
                    while (active.Count > 0 && await Task.WhenAny(active.Append(connection)).ConfigureAwait(false) != connection)
                    {
                        active.RemoveAll(work => work.IsCompleted);
                    }
                    if (active.Count == 0 && !connection.IsCompleted) waiting.CancelAfter(idlePolicy?.Invoke() ?? idle);
                    await connection.ConfigureAwait(false);
                    active.Add(HandleAsync(pipe, service, token));
                }
                catch (OperationCanceledException) when (waiting.IsCancellationRequested)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    if (active.All(work => work.IsCompleted)) break;
                }
                catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
            }
        }
        finally { await Task.WhenAll(active).ConfigureAwait(false); }
    }

    private static async Task HandleAsync(NamedPipeServerStream pipe, IntelligenceService service, CancellationToken shutdown)
    {
        await using (pipe.ConfigureAwait(false))
        using (var work = CancellationTokenSource.CreateLinkedTokenSource(shutdown))
        {
            try
            {
                work.CancelAfter(TimeSpan.FromSeconds(5));
                var request = await ReadAsync<IntelligenceRequest>(pipe, work.Token).ConfigureAwait(false);
                work.CancelAfter(Timeout.InfiniteTimeSpan);
                using var watch = new CancellationTokenSource();
                var disconnect = CancelOnDisconnectAsync(pipe, work, watch.Token);
                try
                {
                    IntelligenceReply response;
                    try
                    {
                        response = await service.ExecuteAsync(request, work.Token, request.Stream
                            ? delta => WriteAsync(pipe, new IntelligenceReply(Delta: delta), work.Token) : null, request.Stream
                            ? stage => WriteAsync(pipe, new IntelligenceReply(Stage: stage), work.Token) : null).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!work.IsCancellationRequested) { response = new(Stopped: true); }
                    catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or
                        HttpRequestException or InvalidOperationException or JsonException or Win32Exception or KeyNotFoundException or FormatException)
                    {
                        response = new(Error: error.Message);
                    }
                    await WriteAsync(pipe, response, work.Token).ConfigureAwait(false);
                }
                finally { await watch.CancelAsync().ConfigureAwait(false); await disconnect.ConfigureAwait(false); }
            }
            catch (Exception error) when (error is IOException or JsonException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private static async Task CancelOnDisconnectAsync(Stream pipe, CancellationTokenSource work, CancellationToken stop)
    {
        try { await pipe.ReadAsync(new byte[1], stop).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (IOException) { }
        await work.CancelAsync().ConfigureAwait(false);
    }

    private static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var size = BitConverter.ToInt32(header);
        if (size is < 1 or > MaxPacket) throw new InvalidDataException("Invalid intelligence message size.");
        var content = new byte[size];
        await stream.ReadExactlyAsync(content, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(content, KnowledgeStore.Json) ?? throw new InvalidDataException("Invalid intelligence message.");
    }

    private static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(value, KnowledgeStore.Json);
        if (content.Length > MaxPacket) throw new IOException("The intelligence message is too large.");
        await stream.WriteAsync(BitConverter.GetBytes(content.Length), token).ConfigureAwait(false);
        await stream.WriteAsync(content, token).ConfigureAwait(false);
    }
}
