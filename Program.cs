using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Https;

const string SessionCookie = "wifi-trackpad-session";
const string SessionPurpose = "WifiTrackpad.PairedBrowser.v1";
const string PairedBrowser = "paired";
const string PairingPolicy = "pairing";
const string LocalPreview = "本机预览";
const int DefaultPort = 8787;

Console.OutputEncoding = new UTF8Encoding(false);
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("接收程序需要在 Windows 上运行。");
    return;
}

#if TRACKPAD_TRAY_APP
var trayMode = true;
#else
var trayMode = false;
#endif
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = trayMode ? AppContext.BaseDirectory : null
});
var customUrls = builder.Configuration["urls"];
var dataDirectory = builder.Configuration["Trackpad:TlsDirectory"] ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WifiTrackpad");
var enrollPhone = builder.Configuration.GetValue("Trackpad:EnrollPhone", false);
using var trayLock = trayMode && !enrollPhone ? OpenTrayLock() : null;
if (trayMode && !enrollPhone && trayLock is null)
    return;
var addresses = NetworkInterface.GetAllNetworkInterfaces()
    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
        adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
    .OrderByDescending(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
    .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses
        .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item.Address))
        .Select(item => (item.Address, adapter.Name)))
    .ToArray();

string? profilePath = null;
X509Certificate2? serverCertificate = null;
if (!enrollPhone && string.IsNullOrWhiteSpace(customUrls))
{
    try
    {
        serverCertificate = LocalTls.CreateServerCertificate(dataDirectory, addresses.Select(item => item.Address),
            out profilePath);
    }
    catch (Exception error) when (error is CryptographicException or IOException or
        UnauthorizedAccessException or InvalidOperationException)
    {
        ReportStartupError($"无法配置 HTTPS：{error.Message}");
        Environment.ExitCode = 1;
        return;
    }
    builder.WebHost.ConfigureKestrel(options =>
    {
        var phones = options.ApplicationServices.GetRequiredService<PhonePairings>();
        options.Listen(IPAddress.Any, builder.Configuration.GetValue("Trackpad:Port", DefaultPort),
            endpoint => endpoint.UseHttps(https =>
            {
                https.ServerCertificate = serverCertificate;
                if (phones.HasPhones)
                {
                    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    https.ClientCertificateValidation = (certificate, _, _) => phones.IsRegistered(certificate);
                }
            }));
    });
}
using var certificateLifetime = serverCertificate;

builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddDataProtection()
    .SetApplicationName("WifiTrackpad")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "pairing-keys")))
    .ProtectKeysWithDpapi();
builder.Services.AddSingleton(services => new PhonePairings(dataDirectory,
    services.GetRequiredService<IDataProtectionProvider>(), services.GetRequiredService<ILogger<PhonePairings>>()));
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

await using var app = builder.Build();
var phonePairings = app.Services.GetRequiredService<PhonePairings>();
if (enrollPhone)
{
    try
    {
        var profile = LocalTls.EnrollPhone(dataDirectory, phonePairings);
        Console.WriteLine($"手机身份描述文件：{profile.Path}");
        Console.WriteLine($"安装密码：{profile.Password}");
        Console.WriteLine("请将描述文件私下传到该手机，安装后重新启动 Windows 接收程序。");
    }
    catch (Exception error) when (error is CryptographicException or IOException or
        UnauthorizedAccessException or InvalidOperationException)
    {
        Console.Error.WriteLine($"无法注册手机证书：{error.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

var sessionLifetime = TimeSpan.FromDays(365);
var sessions = app.Services.GetRequiredService<IDataProtectionProvider>()
    .CreateProtector(SessionPurpose)
    .ToTimeLimitedDataProtector();
var pairingCode = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
var pairingBytes = Encoding.ASCII.GetBytes(pairingCode);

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

app.MapGet("/ble", async (HttpContext context) =>
{
    var page = await File.ReadAllTextAsync(Path.Combine(app.Environment.WebRootPath, "index.html"),
        context.RequestAborted);
    var sections = page.Split("<!-- standalone metadata -->", StringSplitOptions.None);
    if (sections.Length != 3)
        throw new InvalidOperationException("触摸板网页缺少独立启动设置的分隔标记。");

    return Results.Content(sections[0] + sections[2], "text/html", Encoding.UTF8);
});

app.MapGet("/session", (HttpContext context) =>
{
    if (IsPairedPhone(context))
        return Results.NoContent();
    if (!IsPaired(context))
        return Results.Unauthorized();

    SetSessionCookie(context);
    return Results.NoContent();
});

app.MapPost("/ble-credential", (HttpContext context) =>
{
    if (!HasSameOrigin(context))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    var secret = context.Request.IsHttps
        ? phonePairings.GetBluetoothSecret(context.Connection.ClientCertificate)
        : null;
    return secret is null ? Results.Unauthorized() : Results.Text(secret);
});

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

    SetSessionCookie(context);
    return Results.NoContent();
}).RequireRateLimiting(PairingPolicy);

app.MapGet("/input", async (HttpContext context) =>
{
    if (!context.WebSockets.IsWebSocketRequest || !HasSameOrigin(context))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!IsPairedPhone(context) && !IsPaired(context))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
        context.RequestAborted, app.Lifetime.ApplicationStopping);
    await ReceiveInputAsync(socket, app.Logger, cancellation.Token);
});

if (!string.IsNullOrWhiteSpace(customUrls))
{
    foreach (var url in customUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        app.Urls.Add(url);
}

try
{
    await app.StartAsync();
}
catch (Exception error) when (trayMode)
{
    ReportStartupError($"无法启动触摸板接收程序：{error.Message}");
    Environment.ExitCode = 1;
    return;
}

var endpoints = app.Urls.SelectMany(url => GetReceiverAddresses(new Uri(url))).ToArray();
if (!trayMode)
{
    Console.WriteLine($"配对码：{pairingCode}");
    if (profilePath is not null)
        Console.WriteLine($"iPhone 首次安装的证书描述文件：{profilePath}");
    foreach (var endpoint in endpoints)
        Console.WriteLine(endpoint.Adapter switch
        {
            LocalPreview => $"本机预览：{endpoint.Url}",
            "" => $"打开：{endpoint.Url}",
            _ => $"iPhone 打开：{endpoint.Url}（{endpoint.Adapter}）"
        });
    Console.WriteLine("请在可信的局域网使用。按 Ctrl+C 停止接收。");
}

using var bluetooth = new BluetoothReceiver(pairingBytes, Path.Combine(dataDirectory, "bluetooth-client.sha256"),
    phonePairings, app.Logger);
var bluetoothEnabled = builder.Configuration.GetValue("Trackpad:Bluetooth", true);
if (bluetoothEnabled)
    await bluetooth.StartAsync();

if (trayMode)
{
    try
    {
        await ReceiverTray.RunAsync(endpoints, pairingCode, dataDirectory, GetBluetoothStatus, app.Lifetime);
    }
    catch (Exception error)
    {
        app.Lifetime.StopApplication();
        ReportStartupError($"无法显示触摸板托盘：{error.Message}");
        Environment.ExitCode = 1;
    }
}
await app.WaitForShutdownAsync();

FileStream? OpenTrayLock()
{
    try
    {
        Directory.CreateDirectory(dataDirectory);
        return File.Open(Path.Combine(dataDirectory, "tray.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    catch (IOException error) when ((error.HResult & 0xFFFF) is 32 or 33)
    {
        ReceiverTray.ShowMessage("触摸板已在运行。请在任务栏右下角查看托盘图标。");
        return null;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        ReportStartupError($"无法打开触摸板数据目录：{error.Message}");
        Environment.ExitCode = 1;
        return null;
    }
}

void ReportStartupError(string message)
{
    if (trayMode)
        ReceiverTray.ShowMessage(message, System.Windows.Forms.MessageBoxIcon.Error);
    else
        Console.Error.WriteLine(message);
}

IEnumerable<ReceiverAddress> GetReceiverAddresses(Uri url)
{
    if (url.Host != "0.0.0.0")
    {
        yield return new ReceiverAddress(url, "");
        yield break;
    }

    foreach (var (address, name) in addresses)
        yield return new ReceiverAddress(new UriBuilder(url) { Host = address.ToString() }.Uri, name);
    yield return new ReceiverAddress(new UriBuilder(url) { Host = "localhost" }.Uri, LocalPreview);
}

string GetBluetoothStatus() => !bluetoothEnabled ? "蓝牙已关闭"
    : bluetooth.IsAdvertising ? "蓝牙正在广播" : "蓝牙未在广播";

void SetSessionCookie(HttpContext context) =>
    context.Response.Cookies.Append(SessionCookie, sessions.Protect(PairedBrowser, sessionLifetime), new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = context.Request.IsHttps,
        MaxAge = sessionLifetime,
        Path = "/"
    });

bool IsPaired(HttpContext context)
{
    if (!context.Request.Cookies.TryGetValue(SessionCookie, out var value))
        return false;

    try { return sessions.Unprotect(value) == PairedBrowser; }
    catch (CryptographicException) { return false; }
}

bool IsPairedPhone(HttpContext context) =>
    context.Request.IsHttps && phonePairings.IsRegistered(context.Connection.ClientCertificate);

static bool HasSameOrigin(HttpContext context) =>
    string.Equals(context.Request.Headers.Origin, $"{context.Request.Scheme}://{context.Request.Host}",
        StringComparison.OrdinalIgnoreCase);

static async Task ReceiveInputAsync(WebSocket socket, ILogger logger, CancellationToken cancellationToken)
{
    using var input = new DesktopInput(logger);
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
