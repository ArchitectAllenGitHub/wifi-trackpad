using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

const string SessionCookie = "wifi-trackpad-session";
const string PairingPolicy = "pairing";
const int DefaultPort = 8787;

Console.OutputEncoding = new UTF8Encoding(false);
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("接收程序需要在 Windows 上运行。");
    return;
}

var builder = WebApplication.CreateBuilder(args);
var customUrls = builder.Configuration["urls"];
var addresses = NetworkInterface.GetAllNetworkInterfaces()
    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
        adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
    .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses
        .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item.Address))
        .Select(item => (item.Address, adapter.Name)))
    .ToArray();

string? profilePath = null;
X509Certificate2? serverCertificate = null;
if (string.IsNullOrWhiteSpace(customUrls))
{
    var directory = builder.Configuration["Trackpad:TlsDirectory"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WifiTrackpad");
    try
    {
        serverCertificate = LocalTls.CreateServerCertificate(directory, addresses.Select(item => item.Address),
            out profilePath);
    }
    catch (Exception error) when (error is CryptographicException or IOException or
        UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine($"无法配置 HTTPS：{error.Message}");
        Environment.ExitCode = 1;
        return;
    }
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Any,
        builder.Configuration.GetValue("Trackpad:Port", DefaultPort),
        endpoint => endpoint.UseHttps(serverCertificate)));
}
using var certificateLifetime = serverCertificate;

builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter(PairingPolicy, limiter =>
    {
        limiter.PermitLimit = 10;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    });
});

var app = builder.Build();
var pairingCode = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var pairingBytes = Encoding.ASCII.GetBytes(pairingCode);
var sessionBytes = Encoding.ASCII.GetBytes(session);

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next(context);
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(15),
    KeepAliveTimeout = TimeSpan.FromSeconds(10)
});

app.MapGet("/session", (HttpContext context) =>
    IsPaired(context) ? Results.NoContent() : Results.Unauthorized());

app.MapPost("/pair", async (HttpContext context) =>
{
    if (!HasSameOrigin(context))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (context.Request.ContentLength is long contentLength && contentLength != pairingBytes.Length)
        return Results.BadRequest();

    var enteredCode = new byte[pairingBytes.Length + 1];
    if (await context.Request.Body.ReadAtLeastAsync(enteredCode, enteredCode.Length, false,
        context.RequestAborted) != pairingBytes.Length)
        return Results.BadRequest();
    if (!CryptographicOperations.FixedTimeEquals(enteredCode.AsSpan(0, pairingBytes.Length), pairingBytes))
        return Results.Unauthorized();

    context.Response.Cookies.Append(SessionCookie, session, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = context.Request.IsHttps
    });
    return Results.NoContent();
}).RequireRateLimiting(PairingPolicy);

app.MapGet("/input", async (HttpContext context) =>
{
    if (!context.WebSockets.IsWebSocketRequest || !HasSameOrigin(context))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!IsPaired(context))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
        context.RequestAborted, app.Lifetime.ApplicationStopping);
    await ReceiveInputAsync(socket, cancellation.Token);
});

if (!string.IsNullOrWhiteSpace(customUrls))
{
    foreach (var url in customUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        app.Urls.Add(url);
}

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"配对码：{pairingCode}");
    if (profilePath is not null)
        Console.WriteLine($"iPhone 首次安装的证书描述文件：{profilePath}");
    foreach (var url in app.Urls.Select(address => new Uri(address)))
    {
        if (url.Host != "0.0.0.0")
        {
            Console.WriteLine($"打开：{url}");
            continue;
        }

        Console.WriteLine($"本机预览：{url.Scheme}://localhost:{url.Port}");
        foreach (var (address, name) in addresses)
            Console.WriteLine($"iPhone 打开：{url.Scheme}://{address}:{url.Port}（{name}）");
    }
    Console.WriteLine("请在可信的局域网使用。按 Ctrl+C 停止接收。");
});

await app.RunAsync();

bool IsPaired(HttpContext context) =>
    context.Request.Cookies.TryGetValue(SessionCookie, out var value) &&
    CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(value), sessionBytes);

static bool HasSameOrigin(HttpContext context) =>
    string.Equals(context.Request.Headers.Origin, $"{context.Request.Scheme}://{context.Request.Host}",
        StringComparison.OrdinalIgnoreCase);

static async Task ReceiveInputAsync(WebSocket socket, CancellationToken cancellationToken)
{
    using var input = new DesktopInput();
    var buffer = new byte[32];
    var length = 0;

    try
    {
        while (socket.State == WebSocketState.Open)
        {
            var message = await socket.ReceiveAsync(buffer.AsMemory(length), cancellationToken);
            if (message.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
                return;
            }

            length += message.Count;
            if (message.MessageType != WebSocketMessageType.Text || length == buffer.Length)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidPayloadData, null, cancellationToken);
                return;
            }

            if (message.EndOfMessage)
            {
                if (!input.TryApply(Encoding.ASCII.GetString(buffer, 0, length)))
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidPayloadData, null, cancellationToken);
                    return;
                }
                length = 0;
            }
        }
    }
    catch (Exception error) when (error is WebSocketException or OperationCanceledException)
    {
        // 手机休眠、切换网络或接收程序退出时，连接可能直接断开。
    }
}
