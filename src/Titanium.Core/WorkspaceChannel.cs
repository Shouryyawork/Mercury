using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Foldwell.Storage;

namespace Foldwell.Search;

internal enum WorkspaceOperation { Activate, Open, Create, Inspect, SaveAssistantNote }
internal sealed record WorkspaceRequest(WorkspaceOperation Operation, SearchKind Kind = default, Guid Id = default,
    string? Title = null, string? Body = null, string? Workspace = null);
internal sealed record WorkspaceReply(bool Success, string? Message = null);

internal static class WorkspaceChannel
{
    // The original Desktop listened even when launched from an obsolete shortcut.
    // Keep that listener from receiving activation or write requests from Mercury Search.
    internal const string Family = "Mercury.Workspace.v2";
    private static string Name(string suffix) => $"{Family}.{SessionId()}.{suffix}";

    internal static async Task Listen(string suffix, Func<WorkspaceRequest, Task<WorkspaceReply>> execute,
        Action<string> log, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(Name(suffix), PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var receive = CancellationTokenSource.CreateLinkedTokenSource(token);
                receive.CancelAfter(TimeSpan.FromSeconds(2));
                var request = await Read<WorkspaceRequest>(server, receive.Token).ConfigureAwait(false);
                log($"Received {request.Operation}");
                var reply = await execute(request).ConfigureAwait(false);
                await Write(server, reply, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or UnauthorizedAccessException)
            {
                log(error.GetType().Name);
                await Task.Delay(30).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<WorkspaceReply> Send(string suffix, string? isolatedPath, WorkspaceRequest request,
        bool startIfMissing, Action<string> log)
    {
        await using var client = new NamedPipeClientStream(".", Name(suffix), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            try { await client.ConnectAsync(100).ConfigureAwait(false); }
            catch (TimeoutException) when (startIfMissing)
            {
                using var process = Start("Titanium.exe", isolatedPath, "--receive-search");
                if (process is null) return new(false, "Mercury Desktop is unavailable.");
                AllowSetForegroundWindow((uint)process.Id);
                await client.ConnectAsync(8000).ConfigureAwait(false);
            }
            if (GetNamedPipeServerProcessId(client.SafePipeHandle, out var pid)) AllowSetForegroundWindow(pid);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Write(client, request, deadline.Token).ConfigureAwait(false);
            var reply = await Read<WorkspaceReply>(client, deadline.Token).ConfigureAwait(false);
            log($"{request.Operation} · {(reply.Success ? "completed" : "unavailable")}");
            return reply;
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or
            UnauthorizedAccessException or Win32Exception or InvalidOperationException or JsonException)
        {
            log($"{request.Operation} · {error.GetType().Name}");
            return new(false, "Mercury Desktop did not respond. Check Workspace before retrying.");
        }
    }

    internal static Process? Start(string executable, string? isolatedPath, string argument)
    {
        var file = Path.Combine(AppContext.BaseDirectory, executable);
        if (!File.Exists(file)) return null;
        var info = new ProcessStartInfo(file) { UseShellExecute = false };
        if (isolatedPath is not null) { info.ArgumentList.Add("--workspace"); info.ArgumentList.Add(isolatedPath); }
        if (argument.Length > 0) info.ArgumentList.Add(argument);
        var process = Process.Start(info);
        if (process is not null) AllowSetForegroundWindow((uint)process.Id);
        return process;
    }

    // A bounded, length-prefixed payload prevents a partial client from blocking the receiver indefinitely.
    private static async Task<T> Read<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BitConverter.ToInt32(header);
        if (length is < 1 or > 262144) throw new InvalidDataException("Invalid Workspace message length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, LocalFiles.CompactJson)
            ?? throw new InvalidDataException("Invalid Workspace message.");
    }

    private static async Task Write<T>(Stream stream, T value, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, LocalFiles.CompactJson);
        await stream.WriteAsync(BitConverter.GetBytes(payload.Length), token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }

    private static int SessionId()
    {
        ProcessIdToSessionId((uint)Environment.ProcessId, out var session);
        return (int)session;
    }

    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint process);
}
