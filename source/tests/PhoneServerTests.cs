using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Lantoss.Networking.PhoneHttp;

internal static partial class Program
{
    // The Android phone page server, run here on loopback with the same kind of handler the phone page uses.
    private static async Task PhoneServerCasesAsync()
    {
        bool refuse = false;
        async Task Handle(HttpContext context)
        {
            string path = context.Request.Path.Value ?? "";
            if (path == "/throw")
                throw new InvalidOperationException("boom");
            if (path == "/redirect")
            {
                context.Response.Redirect("http://example.test/");
                return;
            }
            if (path == "/stream")
            {
                context.Response.ContentType = "text/plain";
                for (int index = 0; index < 3; index++)
                    await context.Response.Body.WriteAsync(Encoding.ASCII.GetBytes("part" + index), context.RequestAborted);
                return;
            }
            if (path == "/limit")
            {
                IHttpMaxRequestBodySizeFeature? limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false })
                    limit.MaxRequestBodySize = 10;
                try
                {
                    _ = await context.Request.Body.ReadAsync(new byte[64], context.RequestAborted);
                }
                catch (BadHttpRequestException) { context.Response.StatusCode = 400; }
                return;
            }
            long total = 0;
            byte[] buffer = new byte[65536];
            for (int read; (read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0;)
                total += read;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Cookies.Append("__Host-Test", "abc", new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = TimeSpan.FromHours(1) });
            await context.Response.WriteAsJsonAsync(new
            {
                Path = path,
                Method = context.Request.Method,
                Query = context.Request.Query["q"].ToString(),
                Cookie = context.Request.Cookies["c"],
                Host = context.Request.Host.Host,
                context.Request.Host.Port,
                context.Request.IsHttps,
                Remote = context.Connection.RemoteIpAddress?.ToString(),
                Agent = context.Request.Headers.UserAgent.ToString(),
                Total = total
            }, context.RequestAborted);
        }
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 created = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12, ""), "");
        PhoneHttpServer server = new(IPAddress.Loopback, 0, 0, certificate, async (remote, next) => { if (!refuse) await next(); }, Handle, 2L << 30);
        await server.StartAsync();
        string http = server.Addresses.Single(a => a.StartsWith("http:", StringComparison.Ordinal)), https = server.Addresses.Single(a => a.StartsWith("https:", StringComparison.Ordinal));
        Check(new Uri(http).Port > 0 && new Uri(https).Port > 0 && new Uri(http).Port != new Uri(https).Port, "Phone server reports both real listening ports");
        using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true });
        using HttpRequestMessage get = new(HttpMethod.Get, http + "/a%20b%2Fc?q=one+two%21");
        get.Headers.Add("Cookie", "x=1; c=hello%20there");
        get.Headers.UserAgent.ParseAdd("TestPhone/1.0");
        using HttpResponseMessage first = await client.SendAsync(get);
        JsonElement echo = JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement;
        Check(first.StatusCode == HttpStatusCode.OK && echo.GetProperty("path").GetString() == "/a b%2Fc" && echo.GetProperty("query").GetString() == "one two!", "Phone server decodes the path (keeping %2F) and the query like ASP.NET Core");
        Check(echo.GetProperty("cookie").GetString() == "hello there" && echo.GetProperty("host").GetString() == "127.0.0.1" && echo.GetProperty("port").GetInt32() == new Uri(http).Port && !echo.GetProperty("isHttps").GetBoolean() && echo.GetProperty("remote").GetString() == "127.0.0.1" && echo.GetProperty("agent").GetString() == "TestPhone/1.0", "Phone server reads cookies, host, port, scheme, user agent and remote address");
        string cookie = string.Join("|", first.Headers.GetValues("Set-Cookie"));
        Check(first.Content.Headers.ContentType?.ToString() == "application/json; charset=utf-8" && first.Content.Headers.ContentLength > 0 && first.Headers.CacheControl?.NoStore == true && cookie.StartsWith("__Host-Test=abc; expires=", StringComparison.Ordinal) && cookie.EndsWith("; max-age=3600; path=/; secure; samesite=strict; httponly", StringComparison.Ordinal), "Phone server sends JSON with its length, headers and an ASP.NET-style cookie");
        byte[] upload = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
        using HttpResponseMessage put = await client.PutAsync(http + "/upload", new ByteArrayContent(upload));
        Check(JsonDocument.Parse(await put.Content.ReadAsStringAsync()).RootElement.GetProperty("total").GetInt64() == upload.Length, "Phone server reads a whole 3 MB upload body");
        using HttpResponseMessage secure = await client.PutAsync(https + "/tls", new ByteArrayContent(upload));
        JsonElement secureEcho = JsonDocument.Parse(await secure.Content.ReadAsStringAsync()).RootElement;
        Check(secureEcho.GetProperty("isHttps").GetBoolean() && secureEcho.GetProperty("total").GetInt64() == upload.Length, "Phone server serves HTTPS with its certificate");
        using HttpResponseMessage stream = await client.GetAsync(http + "/stream");
        Check(await stream.Content.ReadAsStringAsync() == "part0part1part2" && stream.Headers.TransferEncodingChunked == true, "Phone server sends a response without a length as chunks");
        using HttpResponseMessage redirect = await client.GetAsync(http + "/redirect");
        using HttpResponseMessage failure = await client.GetAsync(http + "/throw");
        using HttpResponseMessage limited = await client.PostAsync(http + "/limit", new ByteArrayContent(new byte[100]));
        Check(redirect.StatusCode == HttpStatusCode.Found && redirect.Headers.Location?.ToString() == "http://example.test/" && failure.StatusCode == HttpStatusCode.InternalServerError && limited.StatusCode == HttpStatusCode.BadRequest, "Phone server redirects, turns a handler error into 500 and honours a lowered body limit");
        async Task<string> Raw(string request, bool readAll = true)
        {
            using TcpClient socket = new();
            await socket.ConnectAsync(IPAddress.Loopback, new Uri(http).Port);
            NetworkStream network = socket.GetStream();
            await network.WriteAsync(Encoding.Latin1.GetBytes(request));
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            using MemoryStream received = new();
            byte[] buffer = new byte[65536];
            try
            {
                for (int read; (read = await network.ReadAsync(buffer, timeout.Token)) > 0;)
                {
                    received.Write(buffer, 0, read);
                    if (!readAll)
                        break;
                }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
            return Encoding.Latin1.GetString(received.ToArray());
        }
        string both = await Raw("GET /one HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\nGET /two HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        Check(both.Split("HTTP/1.1 200 OK").Length == 3 && both.Contains("\"path\":\"/one\"") && both.Contains("\"path\":\"/two\"") && both.Contains("Connection: close"), "Phone server keeps the connection open for a second request, then closes when asked");
        string chunks = await Raw("POST /chunks HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n5;ext=1\r\nhello\r\n6\r\n world\r\n0\r\nX-Trailer: 1\r\n\r\nGET /after HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
        using HttpResponseMessage chunkedJson = await client.PostAsJsonAsync(http + "/json", new
        {
            name = "Priya"
        });
        Check(chunks.Contains("\"total\":11") && chunks.Contains("\"path\":\"/after\"") && JsonDocument.Parse(await chunkedJson.Content.ReadAsStringAsync()).RootElement.GetProperty("total").GetInt64() > 0, "Phone server reads chunked request bodies and keeps the connection for the next request");
        Check((await Raw("GARBAGE\r\n\r\n")).StartsWith("HTTP/1.1 400", StringComparison.Ordinal) && (await Raw("GET /a/../b HTTP/1.1\r\nHost: x\r\n\r\n")).StartsWith("HTTP/1.1 400", StringComparison.Ordinal) && (await Raw("GET / HTTP/1.1\r\n\r\n")).StartsWith("HTTP/1.1 400", StringComparison.Ordinal), "Phone server refuses a malformed request line, dot segments and a missing Host");
        Check((await Raw("POST / HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: gzip\r\n\r\n")).StartsWith("HTTP/1.1 501", StringComparison.Ordinal) && (await Raw("GET / HTTP/1.1\r\nHost: x\r\nX-Big: " + new string('a', 20000) + "\r\n\r\n")).StartsWith("HTTP/1.1 431", StringComparison.Ordinal) && (await Raw("GET /" + new string('a', 5000) + " HTTP/1.1\r\nHost: x\r\n\r\n")).StartsWith("HTTP/1.1 414", StringComparison.Ordinal), "Phone server refuses unknown body encodings, oversized headers and an overlong request line");
        refuse = true;
        Check(await Raw("GET / HTTP/1.1\r\nHost: x\r\n\r\n") == "", "Phone server drops a connection its admit check refuses");
        refuse = false;
        await server.StopAsync();
        bool closed;
        try
        {
            using TcpClient late = new();
            await late.ConnectAsync(IPAddress.Loopback, new Uri(http).Port);
            closed = false;
        }
        catch (SocketException) { closed = true; }
        Check(closed, "Phone server stops listening when stopped");
    }
}
