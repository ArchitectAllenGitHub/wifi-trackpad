using System.Globalization;
using System.Runtime.InteropServices;

internal sealed partial class PrecisionTouchpad(nint device) : IDisposable
{
    private const uint Touchpad = 5;
    private const uint FeedbackNone = 3;
    private const uint PhysicalSize = 1;
    private const uint GestureOnly = 2;
    private const uint InRange = 0x0002;
    private const uint InContact = 0x0004;
    private const uint Confidence = 0x4000;
    private const uint ContactCount = 2;
    private const int Width = 10000;
    private const int Height = 6000;
    private const int CoordinateDigits = 4;
    private const int ProcedureNotFound = 127;

    private ContactFrame lastFrame;
    private long startedAt;
    private uint time;
    private nint handle = device;

    internal readonly record struct ContactFrame(int FirstX, int FirstY, int SecondX, int SecondY)
    {
        public int CenterY => (FirstY + SecondY) / 2;
    }

    public static bool TryParseFrame(ReadOnlySpan<char> value, out ContactFrame frame)
    {
        frame = default;
        if (value.Length != 4 * CoordinateDigits ||
            !ReadCoordinate(value[..4], Width, out var firstX) ||
            !ReadCoordinate(value[4..8], Height, out var firstY) ||
            !ReadCoordinate(value[8..12], Width, out var secondX) ||
            !ReadCoordinate(value[12..], Height, out var secondY))
            return false;

        frame = new(firstX, firstY, secondX, secondY);
        return true;
    }

    private static bool ReadCoordinate(ReadOnlySpan<char> value, int maximum, out int coordinate) =>
        int.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out coordinate) &&
        coordinate <= maximum;

    public static PrecisionTouchpad? TryCreate(out int error)
    {
        try
        {
            var parameters = new DeviceParameters
            {
                PointerType = Touchpad,
                MaxCount = ContactCount,
                FeedbackMode = FeedbackNone,
                Width = Width,
                Height = Height,
                Options = PhysicalSize | GestureOnly
            };
            var device = CreateSyntheticPointerDevice2(in parameters);
            error = device == 0 ? Marshal.GetLastPInvokeError() : 0;
            return device == 0 ? null : new PrecisionTouchpad(device);
        }
        catch (EntryPointNotFoundException)
        {
            error = ProcedureNotFound;
            return null;
        }
    }

    public bool Start(ContactFrame frame)
    {
        startedAt = Environment.TickCount64;
        time = 0;
        return Move(frame);
    }

    public bool Move(ContactFrame frame)
    {
        lastFrame = frame;
        return Inject(frame, Confidence | InRange | InContact);
    }

    public bool Release() => Inject(lastFrame, Confidence);

    private unsafe bool Inject(ContactFrame frame, uint flags)
    {
        // 每帧提交同一时刻的两个触点，时间戳在本次手势内严格递增。
        time = Math.Max(time + 1, (uint)(Environment.TickCount64 - startedAt));
        var points = stackalloc PointerTypeInfo[(int)ContactCount]
        {
            CreateContact(0, frame.FirstX, frame.FirstY, flags, time),
            CreateContact(1, frame.SecondX, frame.SecondY, flags, time)
        };
        return InjectSyntheticPointerInput(handle, points, ContactCount) != 0;
    }

    public void Dispose()
    {
        if (handle == 0)
            return;

        DestroySyntheticPointerDevice(handle);
        handle = 0;
    }

    private static PointerTypeInfo CreateContact(uint id, int x, int y, uint flags, uint time) =>
        new()
        {
            Type = Touchpad,
            Touch = new TouchInfo
            {
                Pointer = new PointerInfo
                {
                    Type = Touchpad,
                    Id = id,
                    Flags = flags,
                    Himetric = new Point(x, y),
                    Time = time
                }
            }
        };

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint CreateSyntheticPointerDevice2(in DeviceParameters parameters);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial int InjectSyntheticPointerInput(nint device, PointerTypeInfo* points, uint count);

    [LibraryImport("user32.dll")]
    private static partial void DestroySyntheticPointerDevice(nint device);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceParameters
    {
        public uint PointerType, MaxCount, FeedbackMode;
        public nint Monitor;
        public uint Width, Height, Options;
    }

    // POINTER_TOUCH_INFO 是 POINTER_TYPE_INFO 联合体中较大的成员。
    [StructLayout(LayoutKind.Sequential)]
    private struct PointerTypeInfo
    {
        public uint Type;
        public TouchInfo Touch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TouchInfo
    {
        public PointerInfo Pointer;
        public uint Flags, Mask;
        public Rect Contact, ContactRaw;
        public uint Orientation, Pressure;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint Type, Id, FrameId, Flags;
        public nint SourceDevice, TargetWindow;
        public Point Pixel, Himetric, PixelRaw, HimetricRaw;
        public uint Time, HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public uint ButtonChange;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }
}
