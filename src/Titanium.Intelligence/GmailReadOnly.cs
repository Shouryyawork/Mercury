using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Titanium.Intelligence;

internal sealed record GmailAttachment(string MessageId, string? Id, string? InlineData, string Name, int Size)
{
    public override string ToString() => Name;
}

internal sealed record GmailMessage(string Id, string ThreadId, string Subject, string From, string Date, string Body, GmailAttachment[] Attachments)
{
    public override string ToString() => $"{Subject} · {From} · {Date}";
}

internal sealed class GmailReadOnly : IDisposable
{
    private const string ReadOnly = "https://www.googleapis.com/auth/gmail.readonly";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string Api = "https://gmail.googleapis.com/gmail/v1/users/me/";
    private readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 40 * 1024 * 1024 };
    private readonly SemaphoreSlim tokenRefresh = new(1, 1);
    private string? clientId, clientSecret, access, refresh;
    private DateTimeOffset expires;

    internal bool Connected => access is not null;

    internal async Task ConnectAsync(string file, CancellationToken token)
    {
        using var config = JsonDocument.Parse(await File.ReadAllBytesAsync(DocumentInput.Validate(file, 64 * 1024), token));
        if (!config.RootElement.TryGetProperty("installed", out var desktop) ||
            Member(desktop, "client_id") is not { Length: > 0 and < 512 } id ||
            !id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) ||
            Member(desktop, "client_secret") is not { Length: > 0 and < 512 } secret)
            throw new IOException("Select the OAuth JSON for a Google Cloud Desktop app client.");
        var verifier = Encode(RandomNumberGenerator.GetBytes(48));
        var challenge = Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Encode(RandomNumberGenerator.GetBytes(32));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/oauth2/callback";
        var authorization = "https://accounts.google.com/o/oauth2/v2/auth?" + Query(new()
        {
            ["client_id"] = id, ["redirect_uri"] = redirect, ["response_type"] = "code", ["scope"] = ReadOnly,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["state"] = state,
            ["access_type"] = "offline", ["prompt"] = "select_account consent"
        });
        using var browser = Process.Start(new ProcessStartInfo(authorization) { UseShellExecute = true });
        string code;
        try { code = await CallbackAsync(listener, redirect, state, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("Google authorization timed out. Start a new connection."); }
        var response = await TokenAsync(new()
        {
            ["client_id"] = id, ["client_secret"] = secret, ["redirect_uri"] = redirect, ["code"] = code,
            ["code_verifier"] = verifier, ["grant_type"] = "authorization_code"
        }, token);
        SetToken(response);
        clientId = id;
        clientSecret = secret;
    }

    private static async Task<string> CallbackAsync(TcpListener listener, string redirect, string state, CancellationToken token)
    {
        var endpoint = new Uri(redirect);
        while (true)
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            using var connection = socket.GetStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var buffer = new byte[16 * 1024];
                var used = 0;
                var received = "";
                while (used < buffer.Length)
                {
                    var size = await connection.ReadAsync(buffer.AsMemory(used), timeout.Token);
                    if (size == 0) break;
                    used += size;
                    received = Encoding.ASCII.GetString(buffer, 0, used);
                    if (received.Contains("\r\n\r\n", StringComparison.Ordinal)) break;
                }
                var line = received.Split("\r\n", 2)[0].Split(' ');
                var parameters = line is ["GET", var path, "HTTP/1.1" or "HTTP/1.0"] &&
                    path.StartsWith("/oauth2/callback?", StringComparison.Ordinal) &&
                    received.Contains($"\r\nHost: {endpoint.Authority}\r\n", StringComparison.OrdinalIgnoreCase)
                    ? ParseQuery(path[(path.IndexOf('?') + 1)..]) : [];
                var returnedState = parameters.GetValueOrDefault("state");
                var valid = returnedState is not null && CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(returnedState), Encoding.ASCII.GetBytes(state));
                var code = parameters.GetValueOrDefault("code");
                var accepted = valid && code is { Length: > 0 and < 4096 } && !parameters.ContainsKey("error");
                var message = accepted ? "Google authorization received. Return to Mercury to finish connecting."
                    : "This authorization request could not be accepted.";
                var response = $"HTTP/1.1 {(valid ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                    $"Content-Length: {message.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n{message}";
                await connection.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
                if (accepted) return code!;
                if (valid) throw new UnauthorizedAccessException("Google authorization was cancelled or denied.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (IOException) when (!token.IsCancellationRequested) { }
        }
    }

    internal async Task<GmailMessage[]> SearchAsync(string query, CancellationToken token)
    {
        if (query.Length > 512) throw new ArgumentException("Use a Gmail query of up to 512 characters.");
        var filter = string.IsNullOrWhiteSpace(query) ? "in:inbox" : query;
        var list = await GetAsync("messages?" + Query(new() { ["q"] = filter, ["maxResults"] = "20" }), token).ConfigureAwait(false);
        var ids = Array(list, "messages").Select(message => Member(message, "id")).OfType<string>().ToArray();
        var messages = new List<GmailMessage>();
        foreach (var batch in ids.Chunk(4))
        {
            var results = await Task.WhenAll(batch.Select(id => GetAsync("messages/" + Segment(id) + "?format=metadata", token))).ConfigureAwait(false);
            messages.AddRange(results.Select(ParseMessage));
        }
        return messages.ToArray();
    }

    internal async Task<GmailMessage[]> ThreadAsync(string id, CancellationToken token)
    {
        var value = await GetAsync("threads/" + Segment(id) + "?format=full", token).ConfigureAwait(false);
        return Array(value, "messages").Select(ParseMessage).ToArray();
    }

    internal async Task<byte[]> AttachmentAsync(GmailAttachment attachment, CancellationToken token)
    {
        const int limit = 25 * 1024 * 1024;
        if (attachment.Size is < 0 or > limit) throw new IOException("This attachment exceeds Mercury’s 25 MiB limit.");
        var data = attachment.InlineData;
        if (attachment.Id is { } id)
        {
            var response = await GetAsync($"messages/{Segment(attachment.MessageId)}/attachments/{Segment(id)}", token).ConfigureAwait(false);
            data = Member(response, "data");
        }
        if (data is null) throw new IOException("Gmail did not return attachment data.");
        var bytes = Decode(data);
        if (bytes.Length > limit || bytes.Length != attachment.Size) throw new IOException("Gmail returned an unexpected attachment size.");
        return bytes;
    }

    private async Task<JsonElement> GetAsync(string path, CancellationToken token)
    {
        string bearer;
        await tokenRefresh.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (access is null) throw new IOException("Connect Gmail first.");
            if (expires <= DateTimeOffset.UtcNow.AddMinutes(1))
            {
                if (refresh is null) throw new UnauthorizedAccessException("This Gmail connection has expired. Reopen the Gmail window to reconnect.");
                SetToken(await TokenAsync(new()
                {
                    ["client_id"] = clientId!, ["client_secret"] = clientSecret!, ["refresh_token"] = refresh, ["grant_type"] = "refresh_token"
                }, token).ConfigureAwait(false));
            }
            bearer = access;
        }
        finally { tokenRefresh.Release(); }
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new IOException($"Gmail could not read the requested data (HTTP {(int)response.StatusCode}).");
        return await ReadJsonAsync(response, token).ConfigureAwait(false);
    }

    private async Task<JsonElement> TokenAsync(Dictionary<string, string> values, CancellationToken token)
    {
        using var data = new FormUrlEncodedContent(values);
        using var response = await http.PostAsync(TokenUrl, data, token);
        if (!response.IsSuccessStatusCode) throw new IOException($"Google could not authorize Gmail (HTTP {(int)response.StatusCode}). Check the desktop client and consent configuration.");
        return await ReadJsonAsync(response, token);
    }

    private void SetToken(JsonElement token)
    {
        if (Member(token, "access_token") is not { Length: > 0 } bearer ||
            !string.Equals(Member(token, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase) ||
            Int(token, "expires_in") is not (>= 1 and <= 86_400) ||
            (Member(token, "scope") is { } scope && !scope.Equals(ReadOnly, StringComparison.Ordinal)))
            throw new IOException("Google returned an unexpected token or permission scope.");
        access = bearer;
        refresh = Member(token, "refresh_token") ?? refresh;
        expires = DateTimeOffset.UtcNow.AddSeconds(Int(token, "expires_in"));
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token);
        return json.RootElement.Clone();
    }

    internal static GmailMessage ParseMessage(JsonElement value)
    {
        var id = Member(value, "id") ?? throw new IOException("Gmail returned a message without an ID.");
        var thread = Member(value, "threadId") ?? throw new IOException("Gmail returned a message without a thread ID.");
        var payload = Property(value, "payload");
        var headers = Array(payload, "headers");
        string Header(string name) => headers.Where(header => string.Equals(Member(header, "name"), name, StringComparison.OrdinalIgnoreCase))
            .Select(header => Member(header, "value")).FirstOrDefault() ?? "";
        var parts = Parts(payload).ToArray();
        var plain = parts.Where(part => Member(part, "mimeType") == "text/plain" && string.IsNullOrEmpty(Member(part, "filename")))
            .Select(BodyText).OfType<string>().ToArray();
        var html = parts.Where(part => Member(part, "mimeType") == "text/html" && string.IsNullOrEmpty(Member(part, "filename")))
            .Select(BodyText).OfType<string>().Select(text => WebUtility.HtmlDecode(Regex.Replace(text, "<[^<>]{0,4096}>", " ")));
        var body = string.Join("\n", plain.Length > 0 ? plain : html);
        var attachments = parts.Where(part => !string.IsNullOrEmpty(Member(part, "filename"))).Select(part =>
        {
            var content = Property(part, "body");
            return new GmailAttachment(id, Member(content, "attachmentId"), Member(content, "data"), Member(part, "filename")!, Int(content, "size"));
        }).ToArray();
        var subject = Header("Subject");
        return new(id, thread, subject.Length == 0 ? "(No subject)" : subject, Header("From"), Header("Date"),
            body.Length == 0 ? Member(value, "snippet") ?? "" : body, attachments);
    }

    private static IEnumerable<JsonElement> Parts(JsonElement payload)
    {
        yield return payload;
        foreach (var part in Array(payload, "parts"))
            foreach (var item in Parts(part)) yield return item;
    }

    private static string? BodyText(JsonElement part) => Member(Property(part, "body"), "data") is { } text
        ? Encoding.UTF8.GetString(Decode(text)) : null;
    private static string Segment(string value) => value.Length is > 0 and < 2048 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        ? value : throw new ArgumentException("Invalid Gmail ID.");
    private static JsonElement Property(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) ? value : default;
    private static string? Member(JsonElement item, string field) => Property(item, field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static int Int(JsonElement item, string field) => Property(item, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : -1;
    private static JsonElement[] Array(JsonElement item, string field) =>
        Property(item, field) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray().ToArray() : [];
    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Decode(string text) => Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/').PadRight((text.Length + 3) / 4 * 4, '='));
    private static string Query(Dictionary<string, string> fields) =>
        string.Join("&", fields.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&'))
        {
            var entry = pair.Split('=', 2);
            if (entry.Length != 2 || !result.TryAdd(WebUtility.UrlDecode(entry[0]), WebUtility.UrlDecode(entry[1]))) return [];
        }
        return result;
    }

    public void Dispose()
    {
        access = refresh = clientSecret = clientId = null;
        tokenRefresh.Dispose();
        http.Dispose();
    }
}
