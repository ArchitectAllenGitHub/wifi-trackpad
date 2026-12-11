using System.Globalization;
using System.Runtime.InteropServices;

internal sealed partial class DesktopInput(ILogger logger) : IDisposable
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
    private const string TouchpadStart = "ts";
    private const string TouchpadMove = "tm";
    private const string TouchpadEnd = "te";
    private const string TouchpadCancel = "tc";
    private const string WindowSwitch = "window";
    private const string WindowLeft = "left";
    private const string WindowRight = "right";
    private const string WindowUp = "up";
    private const string WindowDown = "down";
    private const string ConfirmWindow = "end";
    private const string CancelWindow = "cancel";
    private const string KeepWindow = "hold";
    private static readonly TimeSpan WindowSwitchTimeout = TimeSpan.FromSeconds(8);
    private const int FallbackScrollDistance = 400;
    private static readonly Lock InputLock = new();
    private static DesktopInput? dragOwner;
    private static DesktopInput? windowSwitchOwner;
    private Timer? windowSwitchTimer;
    private long windowSwitchActivity;
    private PrecisionTouchpad? touchpad;
    private bool touchpadActive;
    private bool touchpadUnavailable;
    private int lastCenterY;
    private int scrollRemainder;

    private enum VirtualKey : ushort
    {
        Tab = 0x09,
        Shift = 0x10,
        Control = 0x11,
        Alt = 0x12,
        Escape = 0x1B,
        ArrowLeft = 0x25,
        ArrowUp = 0x26,
        ArrowRight = 0x27,
        ArrowDown = 0x28,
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
        {
            EndDrag();
            EndTouchpad(cancel: true);
            EndWindowSwitch(cancel: true);
        }
    }

    private bool TryApplyInput(string message)
    {
        var command = message.Split(' ');
        if (command[0] != WindowSwitch)
            windowSwitchOwner?.EndWindowSwitch(cancel: true);

        switch (command)
        {
            case [WindowSwitch, WindowLeft or WindowRight or WindowUp or WindowDown]:
                StepWindowSwitch(command[1]);
                return true;
            case [WindowSwitch, ConfirmWindow or CancelWindow]:
                EndWindowSwitch(cancel: command[1] == CancelWindow);
                return true;
            case [WindowSwitch, KeepWindow]:
                if (windowSwitchOwner == this)
                    windowSwitchActivity = Environment.TickCount64;
                return true;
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
            case [TouchpadStart, var start] when PrecisionTouchpad.TryParseFrame(start, out var initialFrame):
                StartTouchpad(initialFrame);
                return true;
            case [TouchpadMove, var move] when PrecisionTouchpad.TryParseFrame(move, out var updatedFrame):
                MoveTouchpad(updatedFrame);
                return true;
            case [TouchpadEnd]:
                EndTouchpad(cancel: false);
                return true;
            case [TouchpadCancel]:
                EndTouchpad(cancel: true);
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

    private void StepWindowSwitch(string direction)
    {
        if (windowSwitchOwner is null)
        {
            if (direction is WindowUp or WindowDown || dragOwner is not null || !Send(CreateKey(VirtualKey.Alt, 0)))
                return;
            windowSwitchOwner = this;
            windowSwitchActivity = Environment.TickCount64;
            windowSwitchTimer = new Timer(CheckWindowSwitchTimeout, null, WindowSwitchTimeout, Timeout.InfiniteTimeSpan);
            if (direction == WindowLeft)
                SendShortcut(VirtualKey.Shift, VirtualKey.Tab);
            else
                SendShortcut(VirtualKey.Tab);
            return;
        }
        if (windowSwitchOwner != this)
            return;

        windowSwitchActivity = Environment.TickCount64;
        SendShortcut(direction switch
        {
            WindowLeft => VirtualKey.ArrowLeft,
            WindowRight => VirtualKey.ArrowRight,
            WindowUp => VirtualKey.ArrowUp,
            _ => VirtualKey.ArrowDown
        });
    }

    private void CheckWindowSwitchTimeout(object? state)
    {
        lock (InputLock)
        {
            if (windowSwitchOwner != this)
                return;
            var elapsed = TimeSpan.FromMilliseconds(Environment.TickCount64 - windowSwitchActivity);
            if (elapsed >= WindowSwitchTimeout)
                EndWindowSwitch(cancel: true);
            else
                windowSwitchTimer?.Change(WindowSwitchTimeout - elapsed, Timeout.InfiniteTimeSpan);
        }
    }

    private void EndWindowSwitch(bool cancel)
    {
        if (windowSwitchOwner != this)
            return;

        if (cancel)
            SendShortcut(VirtualKey.Escape);
        Send(CreateKey(VirtualKey.Alt, KeyUp));
        windowSwitchOwner = null;
        windowSwitchTimer?.Dispose();
        windowSwitchTimer = null;
    }

    private void StartTouchpad(PrecisionTouchpad.ContactFrame frame)
    {
        if (touchpadActive)
            EndTouchpad(cancel: true);
        touchpadActive = true;
        lastCenterY = frame.CenterY;
        scrollRemainder = 0;
        if (touchpadUnavailable)
            return;

        if (touchpad is null && (touchpad = PrecisionTouchpad.TryCreate(out var error)) is null)
        {
            touchpadUnavailable = true;
            logger.LogWarning("当前 Windows 无法创建原生触摸板（错误 {Error}），双指仅支持上下滚动。", error);
        }
        else if (!touchpad.Start(frame))
        {
            HandleTouchpadError();
        }
    }

    private void MoveTouchpad(PrecisionTouchpad.ContactFrame frame)
    {
        if (!touchpadActive)
            return;
        var deltaY = lastCenterY - frame.CenterY;
        lastCenterY = frame.CenterY;

        if (touchpad is not null)
        {
            if (touchpad.Move(frame))
                return;
            HandleTouchpadError();
        }

        scrollRemainder += deltaY;
        var steps = scrollRemainder / FallbackScrollDistance;
        scrollRemainder %= FallbackScrollDistance;
        if (steps != 0)
            Send(Create(Wheel, data: Math.Clamp(steps, -4, 4) * WheelStep));
    }

    private void EndTouchpad(bool cancel)
    {
        if (touchpadActive && !cancel && touchpad is not null && !touchpad.Release())
            HandleTouchpadError();
        touchpadActive = false;
        if (cancel)
        {
            touchpad?.Dispose();
            touchpad = null;
        }
    }

    private void HandleTouchpadError()
    {
        logger.LogWarning("Windows 原生触摸板输入失败（错误 {Error}），双指仅支持上下滚动。",
            Marshal.GetLastPInvokeError());
        touchpad?.Dispose();
        touchpad = null;
        touchpadUnavailable = true;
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
        if (key is VirtualKey.Windows or VirtualKey.ArrowLeft or VirtualKey.ArrowUp or VirtualKey.ArrowRight or VirtualKey.ArrowDown)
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
