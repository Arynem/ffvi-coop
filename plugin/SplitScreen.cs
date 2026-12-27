using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.InputSystem;
using Device = UnityEngine.InputSystem.InputDevice;

namespace FfviCoop;

/// Keeps this copy's window in its place and lets it hear only its own controller.
class SplitScreen {
    readonly Settings cfg;
    readonly Session session;
    readonly PadFilter filter;
    float next, nextWorld;
    IntPtr window;
    Box? target;
    string heard = "";

    public SplitScreen(Settings c) {
        cfg = c;
        session = new Session(c.Session, c.Player);
        filter = new PadFilter(c.Pad, session);
    }

    public string Describe() => $"window={Current()} target={target} pads=[{heard}] {filter.Describe()} monitors={string.Join(" ", Monitors())}";

    /// What to tell this window's player about controllers, if anything.
    public string Prompt =>
filter.Asking ? $"{cfg.Name}: press a button on your controller\nor Enter to use the keyboard" : null;

    public bool Tap { set => filter.Tap = value; }
    public bool Mute { set => filter.Mute = value; }

    /// What the player pressed since the last call, for our own screens.
    public Roster.Press Pressed() {
        var p = filter.Pressed();
        void On(bool down, Roster.Press what) { if (down) p |= what; }
        if (cfg.Pad >= 0) foreach (var d in others) {
            var g = d.enabled ? d.TryCast<Gamepad>() : null;
            if (g == null) continue;
            On(g.dpad.up.wasPressedThisFrame || g.leftStick.up.wasPressedThisFrame, Roster.Press.Up);
            On(g.dpad.down.wasPressedThisFrame || g.leftStick.down.wasPressedThisFrame, Roster.Press.Down);
            On(g.buttonSouth.wasPressedThisFrame, Roster.Press.Choose);
            On(g.buttonEast.wasPressedThisFrame, Roster.Press.Back);
            On(g.leftTrigger.wasPressedThisFrame, Roster.Press.Toggle);
        }
        if (Application.isFocused && Keyboard.current is { } k) {
            On(k.upArrowKey.wasPressedThisFrame || k.wKey.wasPressedThisFrame, Roster.Press.Up);
            On(k.downArrowKey.wasPressedThisFrame || k.sKey.wasPressedThisFrame, Roster.Press.Down);
            On(k.enterKey.wasPressedThisFrame, Roster.Press.Choose);
            On(k.backspaceKey.wasPressedThisFrame, Roster.Press.Back);
            On(k.pKey.wasPressedThisFrame, Roster.Press.Toggle);
        }
        return p;
    }
    readonly List<Device> others = new();

    public void Update() {
        session.Update();
        if (session.Closing) { Application.Quit(); return; }
        filter.Start();
        if (Application.isFocused && Keyboard.current != null && Keyboard.current.enterKey.wasPressedThisFrame) filter.UseKeyboard();
        if (Time.unscaledTime < next) return;
        next = Time.unscaledTime + 0.5f; // the game and hot-plugging both undo our settings now and then
        Controllers();
        Window();
    }

    /// Resizing a window throws away the picture of the overworld, and the game doesn't redraw it.
    public void RefreshOverworld() {
        if (Time.unscaledTime < nextWorld) return;
        nextWorld = Time.unscaledTime + 0.5f;
        var world = Party.Find<BirdViewMesh>();
        if (world != null && world.mapRenderTexture == null) world.UpdateRenderTexture();
    }

    public void Closed() => session.Closed();

    void Controllers() {
        // Only one window can have focus, so controllers must work without it.
        InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
        bool fresh = filter.HookNew();
        // Controllers that don't use XInput (such as a PlayStation pad on Windows) get past
        // the filter. Those go to players in order.
        var pads = new List<string>();
        others.Clear();
        var devices = InputSystem.devices;
        for (int i = 0; i < devices.Count; i++) {
            var d = devices[i];
            if (d.TryCast<UnityEngine.InputSystem.XInput.XInputController>() != null) pads.Add(d.name);
            else if (d.TryCast<Gamepad>() != null || d.TryCast<Joystick>() != null) others.Add(d);
        }
        others.Sort((a, b) => a.deviceId.CompareTo(b.deviceId));
        for (int i = 0; i < others.Count; i++) {
            bool mine = i == session.Index && cfg.Pad >= 0;
            if (mine && !others[i].enabled) InputSystem.EnableDevice(others[i]);
            if (!mine && others[i].enabled) InputSystem.DisableDevice(others[i], false);
            pads.Add($"{others[i].name}:{(others[i].enabled ? "on" : "off")}");
        }
        heard = string.Join(", ", pads);
        // Unity only looks for controllers when Windows says the hardware changed.
        if (window != IntPtr.Zero && (fresh || pads.Count == 0)) PostMessageW(window, 0x0219, new IntPtr(7), IntPtr.Zero);
    }

    void Window() {
        if (window == IntPtr.Zero || !IsWindow(window)) window = FindOwn();
        if (window == IntPtr.Zero) return;
        var boxes = Layout.Arrange(session.Wanted, Monitors(), session.Stacked);
        if (session.Index < 0 || session.Index >= boxes.Count) return;
        var b = boxes[session.Index];
        target = b;
        if (Screen.width != b.W || Screen.height != b.H || Screen.fullScreenMode != FullScreenMode.Windowed) {
            Screen.SetResolution(b.W, b.H, FullScreenMode.Windowed);
            return; // applied at the end of the frame; place the window on the next pass
        }
        const long popup = 0x80000000, visible = 0x10000000, frame = 0x00CF0000;
        long style = GetWindowLongPtrW(window, -16).ToInt64();
        bool framed = (style & frame) != 0;
        if (!framed && Current() == b) return;
        if (framed) SetWindowLongPtrW(window, -16, new IntPtr((style & ~frame) | popup | visible));
        SetWindowPos(window, IntPtr.Zero, b.X, b.Y, b.W, b.H, 0x0004 | 0x0010 | 0x0020); // keep z-order and focus, refresh frame
    }

    Box Current() => window != IntPtr.Zero && GetWindowRect(window, out var r) ? r.ToBox() : default;

    static List<Box> Monitors() {
        var found = new List<(bool main, Box box)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr m, IntPtr dc, ref Rect r, IntPtr data) => {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfoW(m, ref info)) found.Add(((info.Flags & 1) != 0, info.Monitor.ToBox()));
            return true;
        }, IntPtr.Zero);
        return found.OrderByDescending(f => f.main).ThenBy(f => f.box.X).ThenBy(f => f.box.Y).Select(f => f.box).ToList();
    }

    static IntPtr FindOwn() {
        var result = IntPtr.Zero;
        uint self = (uint)Environment.ProcessId;
        EnumWindows((h, _) => {
            GetWindowThreadProcessId(h, out var pid);
            var name = new char[64];
            int n = GetClassNameW(h, name, name.Length);
            if (pid != self || new string(name, 0, n) != "UnityWndClass") return true;
            result = h;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int L, T, R, B; public Box ToBox() => new(L, T, R - L, B - T); }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    delegate bool MonitorProc(IntPtr monitor, IntPtr dc, ref Rect rect, IntPtr data);
    delegate bool WindowProc(IntPtr window, IntPtr data);
    [DllImport("user32")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc f, IntPtr data);
    [DllImport("user32")] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32")] static extern bool EnumWindows(WindowProc f, IntPtr data);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, [Out] char[] name, int max);
    [DllImport("user32")] static extern bool PostMessageW(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32")] static extern IntPtr GetWindowLongPtrW(IntPtr window, int index);
    [DllImport("user32")] static extern IntPtr SetWindowLongPtrW(IntPtr window, int index, IntPtr value);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
}
