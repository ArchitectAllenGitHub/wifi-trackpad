using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

internal sealed class BluetoothReceiver(
    byte[] pairingCode, string credentialPath, PhonePairings phonePairings, ILogger logger) : IDisposable
{
    private static readonly Guid ServiceId = new("49cb58e0-f7a1-44ed-83b8-4a836bfed8b2");
    private static readonly Guid InputId = new("49cb58e1-f7a1-44ed-83b8-4a836bfed8b2");
    private static readonly Guid ChallengeId = new("49cb58e2-f7a1-44ed-83b8-4a836bfed8b2");
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ChallengeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan AdvertisingTimeout = TimeSpan.FromSeconds(5);
    private const byte InvalidValue = 0x13;
    private const byte NotAuthorized = 0x08;
    private const byte Busy = 0x80;
    private const int MaxCommandLength = 20;
    private const byte RememberDevice = 1;
    private const byte ResumeDevice = 2;
    private const byte ProvePhone = 3;
    private const int CredentialLength = 16;
    private const string PairPrefix = "pair ";
    private const string Heartbeat = "ping";

    private readonly Lock gate = new();
    private readonly TaskCompletionSource advertisingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly FixedWindowRateLimiter pairingLimiter = new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = 10,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0
    });
    private GattServiceProvider? provider;
    private GattLocalCharacteristic? characteristic;
    private GattLocalCharacteristic? challengeCharacteristic;
    private (string DeviceId, long IssuedAt, byte[] Nonce)? challenge;
    private GattSession? pairedSession;
    private DesktopInput? desktopInput;
    private Timer? expiryTimer;
    private long lastMessage;
    private bool canRemember;
    private volatile bool advertising;
    private bool disposed;

    public bool IsAdvertising => advertising;

    public async Task StartAsync()
    {
        try
        {
            if (await BluetoothAdapter.GetDefaultAsync() is not { IsPeripheralRoleSupported: true } adapter)
            {
                logger.LogWarning("蓝牙直连不可用：未找到支持 BLE 外围设备模式的蓝牙适配器。");
                return;
            }
            if (await adapter.GetRadioAsync() is { State: RadioState.Off or RadioState.Disabled })
            {
                logger.LogWarning("蓝牙直连不可用：请打开 Windows 蓝牙后重启接收程序。");
                return;
            }

            var service = await GattServiceProvider.CreateAsync(ServiceId);
            if (service.Error != BluetoothError.Success)
            {
                logger.LogWarning("无法创建蓝牙触摸板服务：{Error}", service.Error);
                return;
            }

            provider = service.ServiceProvider;
            var result = await provider.Service.CreateCharacteristicAsync(InputId, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse,
                WriteProtectionLevel = GattProtectionLevel.EncryptionRequired
            });
            if (result.Error != BluetoothError.Success)
            {
                logger.LogWarning("无法创建蓝牙触摸板输入通道：{Error}", result.Error);
                return;
            }

            characteristic = result.Characteristic;
            characteristic.WriteRequested += OnWriteRequested;
            var read = await provider.Service.CreateCharacteristicAsync(ChallengeId, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read,
                ReadProtectionLevel = GattProtectionLevel.EncryptionRequired
            });
            if (read.Error == BluetoothError.Success)
            {
                challengeCharacteristic = read.Characteristic;
                challengeCharacteristic.ReadRequested += OnChallengeRequested;
            }
            else
                logger.LogWarning("无法启动蓝牙手机证书验证：{Error}", read.Error);
            provider.AdvertisementStatusChanged += OnAdvertisementStatusChanged;
            expiryTimer = new Timer(CheckSessionTimeout, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters
            {
                IsConnectable = true,
                IsDiscoverable = true
            });
            await advertisingStarted.Task.WaitAsync(AdvertisingTimeout);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Windows 未启动蓝牙广播（状态：{Status}），Wi-Fi 仍可使用。", provider?.AdvertisementStatus);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "启动蓝牙触摸板失败，Wi-Fi 仍可使用。");
        }
    }

    private async void OnChallengeRequested(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
    {
        try
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            if (request is null)
                return;

            lock (gate)
            {
                var deviceId = args.Session.DeviceId.Id;
                if (disposed || pairedSession is not null && pairedSession.DeviceId.Id != deviceId)
                {
                    request.RespondWithProtocolError(Busy);
                    return;
                }
                if (request.Offset != 0)
                {
                    request.RespondWithProtocolError(InvalidValue);
                    return;
                }

                var nonce = RandomNumberGenerator.GetBytes(PhonePairings.NonceLength);
                challenge = (deviceId, Environment.TickCount64, nonce);
                using var writer = new DataWriter();
                writer.WriteBytes(nonce);
                request.RespondWithValue(writer.DetachBuffer());
            }
        }
        catch (Exception error)
        {
            logger.LogDebug(error, "蓝牙手机证书验证读取中断。");
        }
    }

    private void OnAdvertisementStatusChanged(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs args)
    {
        advertising = args.Status is GattServiceProviderAdvertisementStatus.Started or
            GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData;
        if (advertising)
        {
            advertisingStarted.TrySetResult();
            logger.LogInformation("蓝牙触摸板正在广播。");
        }
        else if (args.Status == GattServiceProviderAdvertisementStatus.Aborted &&
            (advertisingStarted.Task.IsCompleted || args.Error != BluetoothError.Success))
            logger.LogWarning("蓝牙广播已中止：{Error}", args.Error);
    }

    private async void OnWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        try
        {
            using var deferral = args.GetDeferral();
            var request = await args.GetRequestAsync();
            if (request is null)
                return;

            var withResponse = request.Option == GattWriteOption.WriteWithResponse;
            if (request.Offset != 0 || request.Value.Length is 0 or > MaxCommandLength)
            {
                if (withResponse)
                    request.RespondWithProtocolError(InvalidValue);
                return;
            }

            using var reader = DataReader.FromBuffer(request.Value);
            var bytes = new byte[request.Value.Length];
            reader.ReadBytes(bytes);
            if (!withResponse && !bytes.AsSpan().StartsWith("move "u8))
                return;

            byte error;
            lock (gate)
                error = disposed ? Busy : Apply(args.Session, bytes);

            if (withResponse)
            {
                if (error == 0)
                    request.Respond();
                else
                    request.RespondWithProtocolError(error);
            }
        }
        catch (Exception error)
        {
            logger.LogDebug(error, "蓝牙写入中断。");
        }
    }

    private byte Apply(GattSession session, byte[] bytes)
    {
        var knownSession = pairedSession?.DeviceId.Id == session.DeviceId.Id && desktopInput is not null;
        if (bytes[0] == ProvePhone)
        {
            if (bytes.Length != PhonePairings.ProofLength + 1)
                return InvalidValue;
            if (pairedSession is not null && !knownSession)
                return Busy;
            if (challenge is not { } pending || pending.DeviceId != session.DeviceId.Id)
                return NotAuthorized;

            challenge = null;
            if (Environment.TickCount64 - pending.IssuedAt >= ChallengeTimeout.TotalMilliseconds ||
                !phonePairings.CheckBluetoothProof(pending.Nonce, bytes.AsSpan(1)))
                return NotAuthorized;
            if (!BeginSession(session))
                return Busy;
            lastMessage = Environment.TickCount64;
            return 0;
        }
        if (bytes[0] is RememberDevice or ResumeDevice)
        {
            if (bytes.Length != CredentialLength + 1)
                return InvalidValue;

            var credential = bytes.AsSpan(1);
            if (bytes[0] == RememberDevice)
            {
                if (!knownSession || !canRemember)
                    return NotAuthorized;
                if (!SaveCredential(credential))
                    return Busy;
                canRemember = false;
            }
            else
            {
                if (pairedSession is not null && !knownSession)
                    return Busy;
                if (!MatchesCredential(credential))
                    return NotAuthorized;
                if (!BeginSession(session))
                    return Busy;
            }
            lastMessage = Environment.TickCount64;
            return 0;
        }

        var command = Encoding.ASCII.GetString(bytes);
        if (command.StartsWith(PairPrefix, StringComparison.Ordinal))
        {
            if (pairedSession is not null && pairedSession.DeviceId.Id != session.DeviceId.Id)
                return Busy;
            using var attempt = pairingLimiter.AttemptAcquire();
            if (!attempt.IsAcquired || !CryptographicOperations.FixedTimeEquals(bytes.AsSpan(PairPrefix.Length), pairingCode))
                return NotAuthorized;
            if (!BeginSession(session))
                return Busy;
            canRemember = true;
        }
        else
        {
            if (!knownSession || desktopInput is null)
                return NotAuthorized;
            if (command != Heartbeat && !desktopInput.TryApply(command))
                return InvalidValue;
        }

        lastMessage = Environment.TickCount64;
        return 0;
    }

    private bool BeginSession(GattSession session)
    {
        if (session.SessionStatus != GattSessionStatus.Active)
            return false;
        EndSession();
        pairedSession = session;
        desktopInput = new DesktopInput(logger);
        session.SessionStatusChanged += OnSessionChanged;
        return true;
    }

    private bool SaveCredential(ReadOnlySpan<byte> credential)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(credentialPath)!);
            File.WriteAllBytes(credentialPath + ".tmp", SHA256.HashData(credential));
            File.Move(credentialPath + ".tmp", credentialPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "无法保存蓝牙配对，仍可使用配对码连接。");
            return false;
        }
    }

    private bool MatchesCredential(ReadOnlySpan<byte> credential)
    {
        try
        {
            return File.Exists(credentialPath) &&
                CryptographicOperations.FixedTimeEquals(File.ReadAllBytes(credentialPath), SHA256.HashData(credential));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "无法读取蓝牙配对，请使用配对码重新连接。");
            return false;
        }
    }

    private void CheckSessionTimeout(object? state)
    {
        lock (gate)
        {
            if (pairedSession is not null && Environment.TickCount64 - lastMessage >= SessionTimeout.TotalMilliseconds)
                EndSession();
        }
    }

    private void OnSessionChanged(GattSession sender, GattSessionStatusChangedEventArgs args)
    {
        lock (gate)
        {
            if (pairedSession?.DeviceId.Id == sender.DeviceId.Id && args.Status == GattSessionStatus.Closed &&
                pairedSession.SessionStatus == GattSessionStatus.Closed)
                EndSession();
        }
    }

    private void EndSession()
    {
        if (pairedSession is not null)
            pairedSession.SessionStatusChanged -= OnSessionChanged;
        pairedSession = null;
        canRemember = false;
        desktopInput?.Dispose();
        desktopInput = null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            EndSession();
            pairingLimiter.Dispose();
        }
        expiryTimer?.Dispose();
        if (characteristic is not null)
            characteristic.WriteRequested -= OnWriteRequested;
        if (challengeCharacteristic is not null)
            challengeCharacteristic.ReadRequested -= OnChallengeRequested;
        if (provider is not null)
        {
            provider.AdvertisementStatusChanged -= OnAdvertisementStatusChanged;
            try { provider.StopAdvertising(); }
            catch (Exception error) { logger.LogDebug(error, "蓝牙广播已停止。"); }
        }
    }
}
