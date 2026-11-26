using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Foldwell.Storage;

internal sealed record WebPreviewInfo(string Title, string? Description, string Host, bool IsYouTube, BitmapSource? Thumbnail);

internal sealed partial class Workspace
{
    internal const string WebPreviewArea = "web-previews";
    private const int MaxPreviewFileBytes = 224 * 1024;
    private readonly ConcurrentDictionary<string, WebPreviewInfo> webPreviews = new(StringComparer.Ordinal);

    internal static bool IsWebPreviewUrl(string? url) => WebPreviewFetcher.TryUrl(url, out _, out _);

    internal WebPreviewInfo ReadWebPreview(string url)
    {
        if (!WebPreviewFetcher.TryUrl(url, out var original, out _))
            return new WebPreviewInfo(url, null, "", false, null);
        return ReadCachedPreview(original) ?? WebPreviewFetcher.Info(original, null);
    }

    internal async Task<WebPreviewInfo> FetchWebPreviewAsync(string url, CancellationToken cancellationToken, bool refresh = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!WebPreviewFetcher.TryUrl(url, out var original, out var request))
            return new WebPreviewInfo(url, null, "", false, null);
        if (!refresh && ReadCachedPreview(original) is { } cached)
            return cached;

        var snapshot = await WebPreviewFetcher.FetchAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot is null)
            return ReadCachedPreview(original) ?? WebPreviewFetcher.Info(original, null);

        var result = WebPreviewFetcher.Info(original, snapshot);
        try
        {
            var path = PreviewPath(original);
            LocalFiles.RequirePlainPath(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
                LocalFiles.RequirePlainPath(path);
            LocalFiles.AtomicWrite(path, replace: true, stream => JsonSerializer.Serialize(stream, snapshot, LocalFiles.CompactJson));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A cache write failure should still leave the preview available in this session.
        }
        RememberPreview(original, result);
        return result;
    }

    private WebPreviewInfo? ReadCachedPreview(Uri original)
    {
        if (webPreviews.TryGetValue(original.AbsoluteUri, out var cached))
            return cached;
        try
        {
            var path = PreviewPath(original);
            if (!File.Exists(path))
                return null;
            LocalFiles.RequirePlainPath(Path.GetDirectoryName(path)!);
            LocalFiles.RequirePlainPath(path);
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxPreviewFileBytes ||
                JsonSerializer.Deserialize<WebPreviewSnapshot>(stream, LocalFiles.CompactJson) is not { } snapshot)
                return null;
            var info = WebPreviewFetcher.Info(original, snapshot);
            if (info.Thumbnail is null && info.Description is null && string.IsNullOrWhiteSpace(snapshot.Title))
                return null;
            RememberPreview(original, info);
            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void RememberPreview(Uri original, WebPreviewInfo info)
    {
        if (webPreviews.Count >= 64)
            webPreviews.Clear();
        webPreviews[original.AbsoluteUri] = info;
    }

    private string PreviewPath(Uri original) => Path.Combine(Area(WebPreviewArea),
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original.AbsoluteUri))) + ".json");
}

internal sealed record WebPreviewSnapshot(string? Title, string? Description, byte[]? Thumbnail);

internal static class WebPreviewFetcher
{
    private const int MaxHtmlBytes = 256 * 1024;
    private const int MaxImageBytes = 1024 * 1024;
    private const int MaxCachedImageBytes = 160 * 1024;
    private const int MaxThumbnailSide = 192;
    private const int MaxRedirects = 3;
    private static readonly SemaphoreSlim Requests = new(2);
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        ConnectCallback = ConnectAsync,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        MaxResponseHeadersLength = 32,
        MaxResponseDrainSize = 0,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        // Keep normal TLS trust checks while preventing certificate-provided URLs from being fetched.
        SslOptions = new SslClientAuthenticationOptions
        {
            CertificateChainPolicy = new X509ChainPolicy
            {
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck
            }
        }
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly HashSet<string> PrivateSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt", "arpa", "corp", "example", "home", "internal", "intranet", "invalid", "lan", "local", "localdomain",
        "localhost", "onion", "test"
    };

    private static readonly Regex HtmlTag = new(
        """<!--.*?(?:-->|\z)|<(?<closing>/)?(?<name>[a-z][a-z0-9:-]*)\b(?<attributes>(?:"[^"]*"|'[^']*'|[^'"<>])*)>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromMilliseconds(150));
    private static readonly Regex HtmlAttribute = new(
        """(?<name>[^\s=/>]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s>]+)))?""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));

    internal static bool TryUrl(string? url, out Uri original, out Uri request)
    {
        original = request = null!;
        if (url is not { Length: > 0 and <= 4096 } || url.Contains('\\') || url.Any(char.IsControl) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || !parsed.IsWellFormedOriginalString() ||
            parsed.Scheme is not ("http" or "https") || !parsed.IsDefaultPort || parsed.UserInfo.Length != 0)
            return false;
        try
        {
            if (!PublicHost(Host(parsed)))
                return false;
        }
        catch (UriFormatException)
        {
            return false;
        }

        var query = parsed.Query;
        if (query.Length > 1)
        {
            var parameters = query[1..];
            if (parameters.Split('&', ';').Any(value => PrivateParameter(ParameterName(value))))
                return false;
            query = string.Join('&', parameters.Split('&').Where(value => !TrackingParameter(ParameterName(value))));
        }
        original = parsed;
        request = new UriBuilder(parsed) { Fragment = "", Query = query }.Uri;
        return true;
    }

    private static string Host(Uri uri) => uri.IdnHost.TrimEnd('.').Trim('[', ']').ToLowerInvariant();

    private static bool PublicHost(string host)
    {
        if (IPAddress.TryParse(host, out var address))
            return IsPublicAddress(address);
        var lastDot = host.LastIndexOf('.');
        return lastDot > 0 && host.Length <= 253 && !PrivateSuffixes.Contains(host[(lastDot + 1)..]) &&
            host.Split('.').All(label => label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
                label.All(value => char.IsAsciiLetterOrDigit(value) || value == '-'));
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        // IANA's special-purpose ranges and the IPv4 multicast and reserved ranges.
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var (a, b, c) = (bytes[0], bytes[1], bytes[2]);
            return a is not (0 or 10 or 127 or >= 224) &&
                !(a == 100 && b is >= 64 and <= 127) && !(a == 169 && b == 254) &&
                !(a == 172 && b is >= 16 and <= 31) &&
                !(a == 192 && (b == 168 || b == 0 && c is 0 or 2 || b == 88 && c == 99)) &&
                !(a == 198 && (b is 18 or 19 || b == 51 && c == 100)) && !(a == 203 && b == 0 && c == 113);
        }
        // Require global unicast and exclude transition and documentation networks.
        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
            (bytes[0] & 0xe0) == 0x20 && !(bytes[0] == 0x20 && bytes[1] == 0x02) &&
            !(bytes[0] == 0x20 && bytes[1] == 0x01 && (bytes[2] < 2 || bytes[2] == 0x0d && bytes[3] == 0xb8)) &&
            !(bytes[0] == 0x3f && bytes[1] == 0xff && bytes[2] < 0x10);
    }

    private static string ParameterName(string value) =>
        Uri.UnescapeDataString(value.Split('=', 2)[0]).Trim().ToLowerInvariant();

    private static bool PrivateParameter(string name) => name.StartsWith("x-amz-", StringComparison.Ordinal) ||
        name.StartsWith("x-goog-", StringComparison.Ordinal) || name is "access_token" or "api_key" or "apikey" or
        "auth" or "authorization" or "client_secret" or "code" or "credential" or "id_token" or "invite" or
        "invite_token" or "jwt" or "oauth_token" or "password" or "passwd" or "refresh_token" or "secret" or
        "session" or "sessionid" or "sig" or "signature" or "sso" or "token";

    private static bool TrackingParameter(string name) => name.StartsWith("utm_", StringComparison.Ordinal) ||
        name is "dclid" or "fbclid" or "gclid" or "igshid" or "mc_cid" or "mc_eid" or "msclkid" or "si" or "ttclid";

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        var host = endpoint.Host.Trim('[', ']');
        if (endpoint.Port is not (80 or 443) || !PublicHost(host.TrimEnd('.')))
            throw new HttpRequestException("The link does not name a public web endpoint.");
        var addresses = IPAddress.TryParse(host, out var literal)
            ? new[] { literal } : await Dns.GetHostAddressesAsync(host.TrimEnd('.') + ".", token).ConfigureAwait(false);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("The link does not resolve exclusively to public addresses.");

        // Connect to the exact checked address. Connecting by hostname here would resolve DNS again.
        SocketException? failure = null;
        foreach (var address in addresses.Take(8))
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
                continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                failure = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("The public link could not be reached.", failure);
    }

    private static string? YouTubeId(Uri url)
    {
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var host = Host(url);
        string? id = null;
        if (host is "youtu.be" or "www.youtu.be" && parts.Length == 1)
            id = parts[0];
        else if (host is "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" or
            "youtube-nocookie.com" or "www.youtube-nocookie.com")
        {
            if (parts is ["watch"])
                id = url.Query.TrimStart('?').Split('&').FirstOrDefault(part => part.StartsWith("v=", StringComparison.Ordinal))?[2..];
            else if (parts is ["embed" or "live" or "shorts" or "v", var video])
                id = video;
        }
        return id is { Length: 11 } && id.All(value => char.IsAsciiLetterOrDigit(value) || value is '-' or '_') ? id : null;
    }

    internal static WebPreviewInfo Info(Uri original, WebPreviewSnapshot? snapshot)
    {
        var host = Host(original);
        var video = YouTubeId(original);
        var path = original.AbsolutePath.TrimEnd('/');
        var fallback = video is null ? host + path : "YouTube video";
        var title = CleanText(snapshot?.Title, 160) ?? CleanText(fallback, 160) ?? host;
        var description = CleanText(snapshot?.Description, 300);
        var thumbnail = snapshot?.Thumbnail is { Length: > 0 and <= MaxCachedImageBytes } image
            ? DecodeImage(image, cached: true) : null;
        return new WebPreviewInfo(title, description, host, video is not null, thumbnail);
    }

    internal static async Task<WebPreviewSnapshot?> FetchAsync(Uri url, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        var token = deadline.Token;
        try
        {
            await Requests.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var video = YouTubeId(url);
                var data = video is null ? await ReadPageAsync(url, token).ConfigureAwait(false) :
                    await ReadYouTubeAsync(video, token).ConfigureAwait(false);
                if (data is null)
                    return null;
                var (title, description, image, origin) = data.Value;
                byte[]? thumbnail = null;
                if (image is not null)
                {
                    try
                    {
                        thumbnail = await ReadImageAsync(origin, image, video is not null, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (Unavailable(ex) || UnsupportedImage(ex))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                return title is not null || description is not null || thumbnail is not null
                    ? new WebPreviewSnapshot(title, description, thumbnail) : null;
            }
            finally
            {
                Requests.Release();
            }
        }
        catch (Exception ex) when (Unavailable(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static bool Unavailable(Exception ex) => ex is HttpRequestException or IOException or JsonException or
        OperationCanceledException or RegexMatchTimeoutException;

    private static async Task<HttpResponseMessage?> GetAsync(Uri first, string accept, Func<Uri, bool>? allowed, CancellationToken token)
    {
        var url = first;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (allowed?.Invoke(url) == false)
                return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, url) { VersionPolicy = HttpVersionPolicy.RequestVersionExact };
            request.Headers.UserAgent.ParseAdd("Titanium-Link-Preview/1.0");
            request.Headers.TryAddWithoutValidation("Accept", accept);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && response.Content.Headers.ContentEncoding.All(value =>
                value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location ||
                    !Uri.TryCreate(url, location, out var redirect) || !TryUrl(redirect.AbsoluteUri, out _, out var next) ||
                    url.Scheme == "https" && next.Scheme != "https")
                    return null;
                url = next;
            }
        }
        return null;
    }

    private static async Task<byte[]?> ReadBodyAsync(HttpContent content, int maxBytes, bool allowPrefix, CancellationToken token)
    {
        if (!allowPrefix && content.Headers.ContentLength > maxBytes)
            return null;
        using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[maxBytes + (allowPrefix ? 0 : 1)];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        return length <= maxBytes ? bytes[..length] : null;
    }

    private static async Task<(string? Title, string? Description, string? Image, Uri Origin)?> ReadYouTubeAsync(string id, CancellationToken token)
    {
        var watchUrl = Uri.EscapeDataString($"https://www.youtube.com/watch?v={id}");
        var endpoint = new Uri($"https://www.youtube.com/oembed?url={watchUrl}&format=json");
        using var response = await GetAsync(endpoint, "application/json", url => url.Scheme == "https" &&
            Host(url) == "www.youtube.com", token).ConfigureAwait(false);
        if (response?.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not "application/json" ||
            await ReadBodyAsync(response.Content, 32 * 1024, false, token).ConfigureAwait(false) is not { } bytes)
            return null;
        using var json = JsonDocument.Parse(bytes);
        if (json.RootElement.ValueKind != JsonValueKind.Object || Property("type") != "video")
            return null;
        return (CleanText(Property("title"), 160), CleanText(Property("author_name"), 300), Property("thumbnail_url"), endpoint);

        string? Property(string key) => json.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    }

    private static async Task<(string? Title, string? Description, string? Image, Uri Origin)?> ReadPageAsync(Uri url, CancellationToken token)
    {
        using var response = await GetAsync(url, "text/html, application/xhtml+xml", null, token).ConfigureAwait(false);
        if (response?.Content.Headers.ContentType is not { } type ||
            type.MediaType?.ToLowerInvariant() is not ("text/html" or "application/xhtml+xml") ||
            await ReadBodyAsync(response.Content, MaxHtmlBytes, true, token).ConfigureAwait(false) is not { } bytes)
            return null;
        var encoding = Encoding.UTF8;
        if (type.CharSet?.Trim('"') is { Length: > 0 } charset)
        {
            try { encoding = Encoding.GetEncoding(charset); }
            catch (ArgumentException) { encoding = CodePagesEncodingProvider.Instance.GetEncoding(charset) ?? Encoding.UTF8; }
        }
        using var reader = new StreamReader(new MemoryStream(bytes), encoding, detectEncodingFromByteOrderMarks: true);
        var (title, description, image) = ReadPageMetadata(reader.ReadToEnd());
        return (title, description, image, response.RequestMessage?.RequestUri ?? url);
    }

    internal static (string? Title, string? Description, string? Image) ReadPageMetadata(string html)
    {
        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? title = null;
        for (var match = HtmlTag.Match(html); match.Success; match = match.NextMatch())
        {
            var name = match.Groups["name"].Value.ToLowerInvariant();
            var closing = match.Groups["closing"].Success;
            if ((name == "head" && closing) || (name == "body" && !closing))
                break;
            if (!closing && name is "title" or "script" or "style" or "noscript" or "template")
            {
                var start = match.Index + match.Length;
                var end = html.IndexOf("</" + name, start, StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                    break;
                if (name == "title")
                    title ??= WebUtility.HtmlDecode(html[start..end]);
                match = HtmlTag.Match(html, end);
                if (!match.Success)
                    break;
            }
            else if (!closing && name == "meta")
            {
                var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match item in HtmlAttribute.Matches(match.Groups["attributes"].Value))
                    attributes.TryAdd(item.Groups["name"].Value, WebUtility.HtmlDecode(item.Groups["value"].Value));
                if ((attributes.GetValueOrDefault("property") ?? attributes.GetValueOrDefault("name")) is { } key &&
                    attributes.GetValueOrDefault("content") is { Length: > 0 } content)
                    metadata.TryAdd(key.Trim(), content);
            }
        }
        return (CleanText(First("og:title", "twitter:title") ?? title, 160),
            CleanText(First("og:description", "twitter:description", "description"), 300),
            First("og:image:secure_url", "og:image", "og:image:url", "twitter:image", "twitter:image:src"));

        string? First(params string[] keys) => keys.Select(key => metadata.GetValueOrDefault(key))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static async Task<byte[]?> ReadImageAsync(Uri origin, string image, bool youtube, CancellationToken token)
    {
        bool Allowed(Uri url) => youtube ? url.Scheme == "https" && Host(url) is "i.ytimg.com" or "img.youtube.com" :
            Host(url) == Host(origin) && (url.Scheme == "https" || origin.Scheme == "http");
        if (image.Length > 4096 || !Uri.TryCreate(origin, image.Trim(), out var resolved) ||
            !TryUrl(resolved.AbsoluteUri, out _, out var request))
            return null;
        using var response = await GetAsync(request, "image/png, image/jpeg", Allowed, token).ConfigureAwait(false);
        if (response?.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is not ("image/png" or "image/jpeg") ||
            await ReadBodyAsync(response.Content, MaxImageBytes, false, token).ConfigureAwait(false) is not { } bytes ||
            DecodeImage(bytes, cached: false) is not { } bitmap)
            return null;
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0)));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.Length <= MaxCachedImageBytes ? output.ToArray() : null;
    }

    private static BitmapSource? DecodeImage(byte[] bytes, bool cached)
    {
        var png = bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        if (!png && (cached || !bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 })))
            return null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            const BitmapCreateOptions options = BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile;
            var frame = BitmapDecoder.Create(stream, options, BitmapCacheOption.OnDemand).Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            var maxSide = cached ? MaxThumbnailSide : 4096;
            if (width < 1 || height < 1 || width > maxSide || height > maxSide || (long)width * height > 8_000_000 ||
                !cached && (width < 32 || height < 24))
                return null;

            using var input = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (width >= height)
                bitmap.DecodePixelWidth = Math.Min(width, MaxThumbnailSide);
            else
                bitmap.DecodePixelHeight = Math.Min(height, MaxThumbnailSide);
            bitmap.StreamSource = input;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (UnsupportedImage(ex))
        {
            return null;
        }
    }

    private static bool UnsupportedImage(Exception ex) => ex is IOException or NotSupportedException or FormatException or
        ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException;

    private static string? CleanText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var text = new StringBuilder(Math.Min(value.Length, maxLength));
        var space = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                space = text.Length > 0;
                continue;
            }
            if (Rune.IsControl(rune) || rune.Value is 0x061c or 0x200e or 0x200f or >= 0x202a and <= 0x202e or >= 0x2066 and <= 0x2069)
                continue;
            if (text.Length + rune.Utf16SequenceLength + (space ? 1 : 0) > maxLength)
                break;
            if (space)
                text.Append(' ');
            text.Append(rune);
            space = false;
        }
        return text.Length > 0 ? text.ToString() : null;
    }
}
