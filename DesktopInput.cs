using System.Globalization;
using System.Runtime.InteropServices;

internal sealed partial class DesktopInput : IDisposable
{
    private const int MaxMove = 120;
    private const int WheelStep = 120;
    private const uint Mouse = 0;
    private const uint Keyboard = 1;
    private const uint Move = 0x0001;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint RightDown = 0x0008;
    private const uint RightUp = 0x0010;
    private const uint Wheel = 0x0800;
    private const uint ExtendedKey = 0x0001;
    private const uint KeyUp = 0x0002;
    private const string DragCommand = "drag";
    private const string StartDragAction = "start";
    private const string EndDragAction = "end";
    private static readonly Lock InputLock = new();
    private static DesktopInput? dragOwner;

    private enum VirtualKey : ushort
    {
        Tab = 0x09,
        Shift = 0x10,
        Control = 0x11,
        Alt = 0x12,
        ArrowLeft = 0x25,
        ArrowRight = 0x27,
        A = 0x41,
        D = 0x44,
        N = 0x4E,
        S = 0x53,
        Windows = 0x5B
    }

    public bool TryApply(string message)
    {
        lock (InputLock)
            return TryApplyInput(message);
    }

    public void Dispose()
    {
        lock (InputLock)
            EndDrag();
    }

    private bool TryApplyInput(string message)
    {
        switch (message.Split(' '))
        {
            case ["move", var x, var y] when ReadOffset(x, out var dx) && ReadOffset(y, out var dy):
                if ((dx != 0 || dy != 0) && (dragOwner is null || dragOwner == this))
                    Send(Create(Move, dx, dy));
                return true;
            case ["left"]:
                if (dragOwner is null)
                    Send(Create(LeftDown), Create(LeftUp));
                return true;
            case [DragCommand, StartDragAction]:
                if (dragOwner is null && Send(Create(LeftDown)))
                    dragOwner = this;
                return true;
            case [DragCommand, EndDragAction]:
                EndDrag();
                return true;
            case ["right"]:
                Send(Create(RightDown), Create(RightUp));
                return true;
            case ["scroll", "up"]:
                Send(Create(Wheel, data: WheelStep));
                return true;
            case ["scroll", "down"]:
                Send(Create(Wheel, data: -WheelStep));
                return true;
            case ["gesture", "3" or "4", "up"]:
                SendShortcut(VirtualKey.Windows, VirtualKey.Tab);
                return true;
            case ["gesture", "3" or "4", "down"]:
                SendShortcut(VirtualKey.Windows, VirtualKey.D);
                return true;
            case ["gesture", "3", "left"]:
                SendShortcut(VirtualKey.Alt, VirtualKey.Shift, VirtualKey.Tab);
                return true;
            case ["gesture", "3", "right"]:
                SendShortcut(VirtualKey.Alt, VirtualKey.Tab);
                return true;
            case ["gesture", "4", "left"]:
                SendShortcut(VirtualKey.Windows, VirtualKey.Control, VirtualKey.ArrowLeft);
                return true;
            case ["gesture", "4", "right"]:
                SendShortcut(VirtualKey.Windows, VirtualKey.Control, VirtualKey.ArrowRight);
                return true;
            case ["gesture", "3", "tap"]:
                SendShortcut(VirtualKey.Windows, VirtualKey.S);
                return true;
            case ["gesture", "4", "tap"]:
                SendShortcut(VirtualKey.Windows, OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                    ? VirtualKey.N : VirtualKey.A);
                return true;
            default:
                return false;
        }
    }

    private void EndDrag()
    {
        if (dragOwner != this)
            return;

        Send(Create(LeftUp));
        dragOwner = null;
    }

    private static bool ReadOffset(string value, out int offset) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out offset) &&
        offset is >= -MaxMove and <= MaxMove;

    private static Input Create(uint flags, int dx = 0, int dy = 0, int data = 0) =>
        new() { Type = Mouse, Value = new InputValue { Mouse = new MouseEvent { X = dx, Y = dy, Data = data, Flags = flags } } };

    private static unsafe void SendShortcut(params ReadOnlySpan<VirtualKey> keys)
    {
        var inputs = stackalloc Input[keys.Length * 2];
        for (var i = 0; i < keys.Length; i++)
        {
            inputs[i] = CreateKey(keys[i], 0);
            inputs[keys.Length * 2 - 1 - i] = CreateKey(keys[i], KeyUp);
        }
        SendInput((uint)(keys.Length * 2), inputs, sizeof(Input));
    }

    private static Input CreateKey(VirtualKey key, uint flags)
    {
        if (key is VirtualKey.Windows or VirtualKey.ArrowLeft or VirtualKey.ArrowRight)
            flags |= ExtendedKey;

        return new Input
        {
            Type = Keyboard,
            Value = new InputValue { Keyboard = new KeyboardEvent { Key = key, Flags = flags } }
        };
    }

    private static unsafe bool Send(Input first) => SendInput(1, &first, sizeof(Input)) == 1;

    private static unsafe void Send(Input first, Input second)
    {
        var inputs = stackalloc Input[2] { first, second };
        SendInput(2, inputs, sizeof(Input));
    }

    [LibraryImport("user32.dll")]
    private static unsafe partial uint SendInput(uint count, Input* inputs, int inputSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputValue Value;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputValue
    {
        [FieldOffset(0)]
        public MouseEvent Mouse;

        [FieldOffset(0)]
        public KeyboardEvent Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardEvent
    {
        public VirtualKey Key;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseEvent
    {
        public int X;
        public int Y;
        public int Data;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
