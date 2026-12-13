using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

// The phone page server for Android, where ASP.NET Core does not run. It offers only the request and response members the phone page uses,
// under ASP.NET Core's names, so BrowserPortal.cs is the same code on every platform. Limits match the PC's Kestrel setup.
namespace Lantoss.Networking.PhoneHttp;

public readonly struct StringValues(string? value)
{
    private readonly string? value = value;
    public static implicit operator StringValues(string? value) => new(value);
    public override string ToString() => value ?? "";
}

public sealed class HeaderDictionary
{
    internal readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
    public StringValues this[string name]
    {
        get => Values.TryGetValue(name, out string? value) ? value : default;
        set
        {
            string text = value.ToString();
            if (text.Length == 0)
                Values.Remove(name);
            else
                Values[name] = text;
        }
    }
    public StringValues UserAgent
    {
        get => this["User-Agent"]; set => this["User-Agent"] = value;
    }
    public StringValues Origin
    {
        get => this["Origin"]; set => this["Origin"] = value;
    }
    public StringValues CacheControl
    {
        get => this["Cache-Control"]; set => this["Cache-Control"] = value;
    }
    public StringValues ContentSecurityPolicy
    {
        get => this["Content-Security-Policy"]; set => this["Content-Security-Policy"] = value;
    }
    public StringValues ContentDisposition
    {
        get => this["Content-Disposition"]; set => this["Content-Disposition"] = value;
    }
}

public sealed class QueryCollection(Dictionary<string, string> values)
{
    public StringValues this[string name] => values.TryGetValue(name, out string? value) ? value : default;
}

public sealed class RequestCookies(Dictionary<string, string> values)
{
    public string? this[string name] => values.TryGetValue(name, out string? value) ? value : null;
}

public enum SameSiteMode
{
    Unspecified = -1, None, Lax, Strict
}

public sealed class CookieOptions
{
    public string? Path { get; set; } = "/";
    public bool HttpOnly
    {
        get; set;
    }
    public bool Secure
    {
        get; set;
    }
    public SameSiteMode SameSite { get; set; } = SameSiteMode.Unspecified;
    public TimeSpan? MaxAge
    {
        get; set;
    }
    public bool IsEssential
    {
        get; set;
    }
}

public sealed class ResponseCookies
{
    internal readonly List<string> Lines = [];
    public void Append(string key, string value, CookieOptions options)
    {
        StringBuilder line = new(Uri.EscapeDataString(key) + "=" + Uri.EscapeDataString(value));
        if (options.MaxAge is TimeSpan age)
            line.Append("; expires=").Append(DateTime.UtcNow.Add(age).ToString("r", CultureInfo.InvariantCulture)).Append("; max-age=").Append((long)age.TotalSeconds);
        if (options.Path != null)
            line.Append("; path=").Append(options.Path);
        if (options.Secure)
            line.Append("; secure");
        if (options.SameSite != SameSiteMode.Unspecified)
            line.Append("; samesite=").Append(options.SameSite.ToString().ToLowerInvariant());
        if (options.HttpOnly)
            line.Append("; httponly");
        Lines.Add(line.ToString());
    }
}

public readonly struct PathString(string? value)
{
    public string? Value { get; } = value;
}

public readonly struct HostString(string host, int? port)
{
    public string Host { get; } = host;
    public int? Port { get; } = port;
}

public sealed class ConnectionInfo(IPAddress? remote)
{
    public IPAddress? RemoteIpAddress { get; } = remote;
}

/// <summary>Thrown for a malformed or oversized request; like ASP.NET Core's, it is an <see cref="IOException"/>.</summary>
public sealed class BadHttpRequestException(string message, int statusCode = 400) : IOException(message)
{
    public int StatusCode { get; } = statusCode;
}

public interface IHttpMaxRequestBodySizeFeature
{
    bool IsReadOnly
    {
        get;
    }
    long? MaxRequestBodySize
    {
        get; set;
    }
}

public sealed class FeatureCollection(IHttpMaxRequestBodySizeFeature body)
{
    public T? Get<T>() => body is T value ? value : default;
}

public static class HttpMethods
{
    public static bool IsGet(string method) => string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
    public static bool IsPost(string method) => string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase);
    public static bool IsPut(string method) => string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase);
    public static bool IsHead(string method) => string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
}

public sealed class HttpRequest
{
    public string Method { get; init; } = "GET";
    public PathString Path
    {
        get; init;
    }
    public QueryCollection Query { get; init; } = new([]);
    public HeaderDictionary Headers { get; } = new();
    public RequestCookies Cookies { get; init; } = new([]);
    public long? ContentLength
    {
        get; init;
    }
    public bool IsHttps
    {
        get; init;
    }
    public string Scheme => IsHttps ? "https" : "http";
    public HostString Host
    {
        get; init;
    }
    public Stream Body { get; internal set; } = Stream.Null;
}

public sealed class HttpResponse
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    public int StatusCode { get; set; } = 200;
    public HeaderDictionary Headers { get; } = new();
    public string? ContentType
    {
        get; set;
    }
    public long? ContentLength
    {
        get; set;
    }
    public ResponseCookies Cookies { get; } = new();
    public Stream Body { get; internal set; } = Stream.Null;
    public bool HasStarted
    {
        get; internal set;
    }
    public void Redirect(string location)
    {
        StatusCode = 302;
        Headers["Location"] = location;
    }
    public async Task WriteAsJsonAsync(object? value, CancellationToken token = default)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, value?.GetType() ?? typeof(object), Web);
        ContentType = "application/json; charset=utf-8";
        if (!HasStarted)
            ContentLength = json.Length;
        await Body.WriteAsync(json, token).ConfigureAwait(false);
    }
}

public sealed class HttpContext
{
    private readonly CancellationTokenSource aborted;
    private readonly Action abort;
    internal HttpContext(HttpRequest request, IPAddress? remote, IHttpMaxRequestBodySizeFeature limit, CancellationTokenSource aborted, Action abort)
    {
        Request = request;
        Connection = new(remote);
        Features = new(limit);
        this.aborted = aborted;
        this.abort = abort;
    }
    public HttpRequest Request
    {
        get;
    }
    public HttpResponse Response { get; } = new();
    public ConnectionInfo Connection
    {
        get;
    }
    public FeatureCollection Features
    {
        get;
    }
    public CancellationToken RequestAborted => aborted.Token;
    public void Abort() => abort();
}

/// <summary>A small HTTP/1.1 server: keep-alive, Content-Length request bodies, chunked responses and optional TLS. One handler serves every request.</summary>
public sealed class PhoneHttpServer : IAsyncDisposable
{
    public const int MaxConnections = 64, MaxHeaderBytes = 16384, MaxRequestLine = 4096;
    public static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(30), BodyIdleTimeout = TimeSpan.FromSeconds(60);
    private readonly (TcpListener Listener, bool Secure)[] listeners;
    private readonly X509Certificate2? certificate;
    private readonly Func<IPEndPoint, Func<Task>, Task> admit;
    private readonly Func<HttpContext, Task> handler;
    private readonly long maxBody;
    private readonly CancellationTokenSource stopping = new();
    private readonly ConcurrentDictionary<int, Socket> open = new();
    private readonly SemaphoreSlim slots = new(MaxConnections);
    private Task[] loops = [];
    private int nextId;
    /// <param name="admit">Runs first for every connection; it calls the given callback to serve it, or returns without calling it to drop it.</param>
    public PhoneHttpServer(IPAddress address, int port, int? httpsPort, X509Certificate2? certificate, Func<IPEndPoint, Func<Task>, Task> admit, Func<HttpContext, Task> handler, long maxBody)
    {
        listeners = httpsPort is int secure ? [(new(address, port), false), (new(address, secure), true)] : [(new(address, port), false)];
        this.certificate = certificate;
        this.admit = admit;
        this.handler = handler;
        this.maxBody = maxBody;
    }
    /// <summary>The listening addresses, such as http://192.168.1.5:48586, with the real port when 0 was asked for.</summary>
    public string[] Addresses { get; private set; } = [];
    public Task StartAsync(CancellationToken token = default)
    {
        try
        {
            foreach ((TcpListener listener, _) in listeners)
                listener.Start(128);
        }
        catch
        {
            foreach ((TcpListener listener, _) in listeners)
                listener.Stop();
            throw;
        }
        Addresses = listeners.Select(l => (l.Secure ? "https://" : "http://") + l.Listener.LocalEndpoint).ToArray();
        loops = listeners.Select(l => Task.Run(() => AcceptAsync(l.Listener, l.Secure))).ToArray();
        return Task.CompletedTask;
    }
    public async Task StopAsync(CancellationToken token = default)
    {
        if (!stopping.IsCancellationRequested)
            stopping.Cancel();
        foreach ((TcpListener listener, _) in listeners)
            listener.Stop();
        foreach (Socket socket in open.Values)
            socket.Dispose();
        await Task.WhenAll(loops).WaitAsync(token).ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(3));
            await StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
    }
    private async Task AcceptAsync(TcpListener listener, bool secure)
    {
        while (!stopping.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(stopping.Token).ConfigureAwait(false);
            }
            catch (Exception) when (stopping.IsCancellationRequested) { return; }
            catch (Exception error) when (error is SocketException or IOException) { continue; }
            if (!slots.Wait(0))
            {
                socket.Dispose();
                continue;
            }
            _ = Task.Run(() => ServeAsync(socket, secure));
        }
    }
    private async Task ServeAsync(Socket socket, bool secure)
    {
        int id = Interlocked.Increment(ref nextId);
        open[id] = socket;
        try
        {
            if (stopping.IsCancellationRequested || socket.RemoteEndPoint is not IPEndPoint remote)
                return;
            socket.NoDelay = true;
            await admit(remote, () => ConnectionAsync(socket, remote, secure)).ConfigureAwait(false);
        }
        catch (Exception) { }
        finally
        {
            open.TryRemove(id, out _);
            socket.Dispose();
            slots.Release();
        }
    }
    private async Task ConnectionAsync(Socket socket, IPEndPoint remote, bool secure)
    {
        Stream stream = new NetworkStream(socket, true);
        if (secure)
        {
            SslStream tls = new(stream, false);
            using CancellationTokenSource handshake = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            handshake.CancelAfter(HeadersTimeout);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, ClientCertificateRequired = false }, handshake.Token).ConfigureAwait(false);
            stream = tls;
        }
        await using (stream.ConfigureAwait(false))
        {
            Reader reader = new(stream);
            for (bool first = true; !stopping.IsCancellationRequested; first = false)
            {
                string[]? lines;
                try
                {
                    lines = await reader.ReadHeadAsync(first ? HeadersTimeout : KeepAliveTimeout, stopping.Token).ConfigureAwait(false);
                }
                catch (BadHttpRequestException error)
                {
                    await RefuseAsync(stream, error.StatusCode).ConfigureAwait(false);
                    return;
                }
                if (lines == null || !await RequestAsync(reader, stream, lines, remote, secure).ConfigureAwait(false))
                    return;
            }
        }
    }
    private static async Task RefuseAsync(Stream stream, int status)
    {
        byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {Reason(status)}\r\nContent-Length: 0\r\nConnection: close\r\nDate: {DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture)}\r\n\r\n");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        await stream.WriteAsync(head, timeout.Token).ConfigureAwait(false);
    }
    /// <summary>Parses one request, runs the handler and finishes the response. Returns whether the connection can take another request.</summary>
    private async Task<bool> RequestAsync(Reader reader, Stream stream, string[] lines, IPEndPoint remote, bool secure)
    {
        if (lines[0].Length > MaxRequestLine)
        {
            await RefuseAsync(stream, 414).ConfigureAwait(false);
            return false;
        }
        string[] parts = lines[0].Split(' ');
        HeaderDictionary headers = new();
        bool valid = parts.Length == 3 && parts[0].Length > 0 && parts[0].All(c => c is >= 'A' and <= 'Z') && parts[2] is "HTTP/1.1" or "HTTP/1.0";
        for (int index = 1; valid && index < lines.Length; index++)
        {
            int colon = lines[index].IndexOf(':');
            string name = colon > 0 ? lines[index][..colon] : "";
            if (name.Length == 0 || name.Any(c => c <= ' ' || c >= 127 || c is '(' or ')' or ',' or '/' or ';' or '<' or '=' or '>' or '?' or '@' or '[' or '\\' or ']' or '{' or '}' or '"'))
            {
                valid = false;
                break;
            }
            string value = lines[index][(colon + 1)..].Trim(' ', '\t');
            headers.Values[name] = headers.Values.TryGetValue(name, out string? earlier) ? earlier + (name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ") + value : value;
        }
        string target = valid ? parts[1] : "", query = "";
        int mark = target.IndexOf('?');
        if (mark >= 0)
            (target, query) = (target[..mark], target[(mark + 1)..]);
        string? path = valid ? DecodePath(target) : null;
        string host = headers["Host"].ToString();
        long? length = null;
        if (headers.Values.TryGetValue("Content-Length", out string? declared))
            length = long.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ? parsed : -1;
        string encoding = headers["Transfer-Encoding"].ToString();
        bool chunked = encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase);
        if (path == null || host.Length == 0 || length < 0 || (chunked && length != null) || (encoding.Length > 0 && !chunked) || !TryHost(host, out HostString hostString))
        {
            await RefuseAsync(stream, encoding.Length > 0 && !chunked && path != null ? 501 : 400).ConfigureAwait(false);
            return false;
        }
        HttpRequest request = new()
        {
            Method = parts[0],
            Path = new(path),
            Query = new(Pairs(query, '&', true)),
            Cookies = new(Pairs(headers["Cookie"].ToString(), ';', false)),
            ContentLength = length,
            IsHttps = secure,
            Host = hostString
        };
        foreach ((string name, string value) in headers.Values)
            request.Headers.Values[name] = value;
        bool keepAlive = parts[2] == "HTTP/1.1" && !headers["Connection"].ToString().Contains("close", StringComparison.OrdinalIgnoreCase);
        using CancellationTokenSource aborted = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        bool abortedByHandler = false;
        RequestBody body = new(reader, stream, chunked ? null : length ?? 0, maxBody, headers["Expect"].ToString().Equals("100-continue", StringComparison.OrdinalIgnoreCase), aborted.Token);
        HttpContext context = new(request, remote.Address, body, aborted, () =>
        {
            abortedByHandler = true;
            aborted.Cancel();
            stream.Dispose();
        });
        ResponseBody response = new(context.Response, stream, HttpMethods.IsHead(parts[0]), () => keepAlive);
        body.Response = response;
        request.Body = body;
        context.Response.Body = response;
        try
        {
            await handler(context).ConfigureAwait(false);
        }
        catch (Exception) when (!abortedByHandler && !context.Response.HasStarted)
        {
            context.Response.StatusCode = 500;
            context.Response.ContentLength = 0;
            keepAlive = false;
        }
        catch (Exception)
        {
            return false;
        }
        if (abortedByHandler)
            return false;
        try
        {
            // Like Kestrel, an unread request body is read off and dropped, so the browser gets the response instead of a reset, and the connection can be reused.
            bool reuse = await response.CompleteAsync(aborted.Token).ConfigureAwait(false);
            return await body.DrainAsync().ConfigureAwait(false) && reuse;
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { return false; }
    }
    /// <summary>Like ASP.NET Core, percent-escapes in the path are decoded except %2F; dot segments and anything but an absolute path are refused.</summary>
    internal static string? DecodePath(string raw)
    {
        if (raw.Length == 0 || raw[0] != '/')
            return null;
        List<byte> bytes = new(raw.Length);
        for (int index = 0; index < raw.Length; index++)
        {
            char c = raw[index];
            if (c <= ' ' || c >= 127)
                return null;
            if (c == '%' && index + 2 < raw.Length && byte.TryParse(raw.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte value) && value != (byte)'/')
            {
                bytes.Add(value);
                index += 2;
            }
            else
                bytes.Add((byte)c);
        }
        string path;
        try
        {
            path = new UTF8Encoding(false, true).GetString(bytes.ToArray());
        }
        catch (DecoderFallbackException) { return null; }
        return path.Split('/').Any(segment => segment is "." or "..") || path.Contains('\0') ? null : path;
    }
    private static bool TryHost(string value, out HostString host)
    {
        host = default;
        int colon = value.StartsWith('[') ? value.IndexOf("]:", StringComparison.Ordinal) + 1 : value.LastIndexOf(':');
        if (value.StartsWith('[') && !value.Contains(']'))
            return false;
        string name = colon > 0 ? value[..colon] : value;
        int? port = null;
        if (colon > 0)
        {
            if (!int.TryParse(value.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number > 65535)
                return false;
            port = number;
        }
        if (name.Length == 0 || name.Any(c => c <= ' ' || c >= 127 || c is '/' or '\\' or '@' or '?' or '#'))
            return false;
        host = new(name, port);
        return true;
    }
    private static Dictionary<string, string> Pairs(string text, char separator, bool query)
    {
        Dictionary<string, string> values = new(query ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string piece in text.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int equals = piece.IndexOf('=');
            string name = Unescape(equals < 0 ? piece : piece[..equals], query), value = equals < 0 ? "" : Unescape(piece[(equals + 1)..], query);
            if (name.Length == 0)
                continue;
            if (!values.TryAdd(name, value) && query)
                values[name] += "," + value;
        }
        return values;
    }
    private static string Unescape(string text, bool plus)
    {
        try
        {
            return Uri.UnescapeDataString(plus ? text.Replace('+', ' ') : text);
        }
        catch (UriFormatException) { return text; }
    }
    internal static string Reason(int status) => status switch
    {
        100 => "Continue",
        200 => "OK",
        204 => "No Content",
        206 => "Partial Content",
        302 => "Found",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        409 => "Conflict",
        410 => "Gone",
        413 => "Payload Too Large",
        414 => "URI Too Long",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        _ => "Status"
    };

    /// <summary>Buffers the connection's reads: request heads are cut from it, and the bytes after a head are the start of its body.</summary>
    private sealed class Reader(Stream stream)
    {
        private readonly byte[] buffer = new byte[MaxHeaderBytes + 8192];
        private int start, end;
        /// <summary>Returns the head's lines, or null when the browser closed the connection (or stayed silent) between requests.</summary>
        public async Task<string[]?> ReadHeadAsync(TimeSpan idle, CancellationToken stop)
        {
            using CancellationTokenSource timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timer.CancelAfter(end > start ? HeadersTimeout : idle);
            bool begun = end > start;
            int scanned = start;
            while (true)
            {
                int found = buffer.AsSpan(scanned, end - scanned).IndexOf("\r\n\r\n"u8);
                if (found >= 0 && found + scanned - start > MaxHeaderBytes)
                    throw new BadHttpRequestException("The request headers are too large.", 431);
                if (found >= 0)
                {
                    found += scanned;
                    string text = Encoding.Latin1.GetString(buffer, start, found - start);
                    start = found + 4;
                    return text.Split("\r\n");
                }
                if (end - start >= MaxHeaderBytes)
                    throw new BadHttpRequestException("The request headers are too large.", 431);
                scanned = Math.Max(start, end - 3);
                if (start > 0)
                {
                    Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
                    (scanned, end, start) = (scanned - start, end - start, 0);
                }
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(end), timer.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { return null; }
                if (read == 0)
                    return null;
                if (!begun)
                {
                    begun = true;
                    timer.CancelAfter(HeadersTimeout);
                }
                end += read;
            }
        }
        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
        {
            if (end > start)
            {
                int count = Math.Min(destination.Length, end - start);
                buffer.AsSpan(start, count).CopyTo(destination.Span);
                start += count;
                return count;
            }
            return await stream.ReadAsync(destination, token).ConfigureAwait(false);
        }
        /// <summary>Reads one CRLF-ended line of a chunked body (a size line or a trailer), up to 1 KB.</summary>
        public async Task<string> ReadLineAsync(CancellationToken token)
        {
            StringBuilder line = new();
            byte[] one = new byte[1];
            while (true)
            {
                if (await ReadAsync(one, token).ConfigureAwait(false) == 0)
                    throw new BadHttpRequestException("The browser disconnected before the request finished.");
                if (one[0] == '\n')
                    return line.Length > 0 && line[^1] == '\r' ? line.ToString(0, line.Length - 1) : line.ToString();
                if (line.Length >= 1024)
                    throw new BadHttpRequestException("A chunk line is too long.");
                line.Append((char)one[0]);
            }
        }
    }

    /// <summary>The request body: exactly Content-Length bytes, or chunks when the length is null, within the size limit, which the handler can lower before the first read.</summary>
    private sealed class RequestBody(Reader reader, Stream stream, long? length, long maximum, bool expectContinue, CancellationToken aborted) : Stream, IHttpMaxRequestBodySizeFeature
    {
        private readonly bool chunked = length == null;
        private bool started, lineEnd;
        private long left = length ?? 0, total;
        /// <summary>Whether the whole body has been read, so the connection can take the next request.</summary>
        /// <summary>Reads and drops what the handler left unread: up to 16 MB within 10 seconds. Returns whether the whole body was read.</summary>
        public async Task<bool> DrainAsync()
        {
            if (Complete)
                return true;
            if ((!started && expectContinue) || (!chunked && left > 16 << 20))
                return false;
            started = true;
            maximum = long.MaxValue;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            byte[] scrap = new byte[16384];
            long drained = 0;
            try
            {
                for (int read; drained <= 16 << 20 && (read = await ReadAsync(scrap, timeout.Token).ConfigureAwait(false)) > 0;)
                    drained += read;
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { return false; }
            return Complete;
        }
        public bool Complete { get; private set; } = length == 0;
        public ResponseBody? Response
        {
            get; set;
        }
        public bool IsReadOnly => started;
        public long? MaxRequestBodySize
        {
            get => maximum;
            set
            {
                if (started)
                    throw new InvalidOperationException("The request body is already being read.");
                maximum = value ?? long.MaxValue;
            }
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
        {
            if (!started)
            {
                started = true;
                if (left > maximum)
                    throw new BadHttpRequestException("The request body is too large.", 413);
                if (expectContinue && !Complete && Response is { Started: false })
                    await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
            }
            if (Complete || destination.Length == 0)
                return 0;
            using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(token, aborted);
            idle.CancelAfter(BodyIdleTimeout);
            if (chunked && left == 0)
            {
                if (lineEnd && (await reader.ReadLineAsync(idle.Token).ConfigureAwait(false)).Length > 0)
                    throw new BadHttpRequestException("A chunk is longer than its size.");
                string size = (await reader.ReadLineAsync(idle.Token).ConfigureAwait(false)).Split(';')[0].Trim();
                if (size.Length is 0 or > 15 || !long.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out left))
                    throw new BadHttpRequestException("A chunk size is not valid.");
                if (left == 0)
                {
                    for (int trailers = 0; (await reader.ReadLineAsync(idle.Token).ConfigureAwait(false)).Length > 0; trailers++)
                        if (trailers >= 32)
                            throw new BadHttpRequestException("The request has too many trailers.");
                    Complete = true;
                    return 0;
                }
                lineEnd = true;
            }
            int read = await reader.ReadAsync(destination[..(int)Math.Min(destination.Length, left)], idle.Token).ConfigureAwait(false);
            if (read == 0)
                throw new BadHttpRequestException("The browser disconnected before the request finished.");
            left -= read;
            total += read;
            if (chunked && total > maximum)
                throw new BadHttpRequestException("The request body is too large.", 413);
            Complete = !chunked && left == 0;
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }
        public override void Flush()
        {
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>The response body: the head goes out with the first write, then Content-Length bytes or chunks.</summary>
    private sealed class ResponseBody(HttpResponse response, Stream stream, bool head, Func<bool> keepAlive) : Stream
    {
        private bool chunked, close;
        private long written;
        public bool Started => response.HasStarted;
        private async Task StartAsync(CancellationToken token)
        {
            if (response.HasStarted)
                return;
            int status = response.StatusCode;
            bool bodyless = status is 204 or 304 || status < 200;
            chunked = response.ContentLength == null && !bodyless && !head;
            close = !keepAlive();
            StringBuilder text = new($"HTTP/1.1 {status} {Reason(status)}\r\nDate: {DateTime.UtcNow.ToString("r", CultureInfo.InvariantCulture)}\r\n");
            if (response.ContentType != null)
                text.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
            if (response.ContentLength is long length && !bodyless)
                text.Append("Content-Length: ").Append(length).Append("\r\n");
            else if (chunked)
                text.Append("Transfer-Encoding: chunked\r\n");
            if (close)
                text.Append("Connection: close\r\n");
            foreach ((string name, string value) in response.Headers.Values)
                text.Append(name).Append(": ").Append(value).Append("\r\n");
            foreach (string cookie in response.Cookies.Lines)
                text.Append("Set-Cookie: ").Append(cookie).Append("\r\n");
            string all = text.Append("\r\n").ToString();
            if (all.Any(c => c >= 127) || all.Replace("\r\n", "", StringComparison.Ordinal).Any(c => c is '\r' or '\n'))
                throw new InvalidOperationException("Response headers must be plain ASCII on one line each.");
            response.HasStarted = true;
            await stream.WriteAsync(Encoding.ASCII.GetBytes(all), token).ConfigureAwait(false);
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken token = default)
        {
            await StartAsync(token).ConfigureAwait(false);
            if (source.Length == 0 || head || response.StatusCode is 204 or 304)
                return;
            if (response.ContentLength is long length && written + source.Length > length)
                throw new InvalidOperationException("The response is longer than its Content-Length.");
            written += source.Length;
            if (chunked)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes(source.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n"), token).ConfigureAwait(false);
                await stream.WriteAsync(source, token).ConfigureAwait(false);
                await stream.WriteAsync("\r\n"u8.ToArray(), token).ConfigureAwait(false);
            }
            else
                await stream.WriteAsync(source, token).ConfigureAwait(false);
        }
        /// <summary>Sends whatever the handler left unsent. Returns false when the connection must close.</summary>
        public async Task<bool> CompleteAsync(CancellationToken token)
        {
            if (!response.HasStarted && response.ContentLength == null && !head)
                response.ContentLength = 0;
            await StartAsync(token).ConfigureAwait(false);
            if (chunked)
                await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
            return !close && (head || response.ContentLength is not long length || written == length || response.StatusCode is 204 or 304);
        }
        public override async Task FlushAsync(CancellationToken token)
        {
            await StartAsync(token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException(); set => throw new NotSupportedException();
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
