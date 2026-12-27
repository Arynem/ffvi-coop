using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Unity.IL2CPP.Hook;

namespace FfviCoop;

/// Gives this copy of the game one controller, chosen by its player pressing a button.
///
/// The game is told that slot 0 always holds a controller and the other slots are empty; slot 0
/// passes on whichever real controller was claimed. Copies may number identical controllers
/// differently (they do under Proton), so slot numbers mean nothing to anyone else. Instead every
/// player's copy writes its own controller's latest press to a file in the session folder: a
/// press that someone else also reports came from their controller, not from a free one.
class PadFilter {
    const uint NotConnected = 1167;
    const int Slots = 4, Settle = 250, Same = 90; // milliseconds
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint Call(uint slot, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint CapsCall(uint slot, uint flags, IntPtr data);

    static readonly string[] Libraries = { "xinput1_4", "xinput1_3", "xinput9_1_0", "xinput1_2", "xinput1_1", "xinputuap" };
    readonly HashSet<string> hooked = new();
    readonly List<object> alive = new(); // the game calls these for its whole lifetime
    readonly Session session;
    readonly bool ask;
    readonly bool[] connected = new bool[Slots];
    readonly int[] held = new int[Slots];
    readonly (long at, int buttons)[] press = new (long, int)[Slots]; // not yet known to be someone's
    readonly Queue<(long at, int buttons)> mine = new();
    volatile Call read;
    volatile int slot = -1;
    volatile bool quiet; // hide the claiming press from the game until it is released
    volatile bool keyboard;

    /// Set to make the game believe a button is being tapped.
    public volatile bool Tap;
    /// The game behind a waiting screen must not react to buttons, nor to the one that closed it.
    public bool Mute { get => mute; set { if (mute && !value) quiet = true; mute = value; } }
    volatile bool mute;
    int pressed, down; // for our own screens

    /// pad: 0 asks, 1-4 is a fixed slot, anything lower means no controller.
    public PadFilter(int pad, Session s) {
        session = s;
        ask = pad == 0;
        if (pad > 0) slot = pad - 1;
    }

    public bool Asking => ask && slot < 0 && !keyboard && session.MyTurn && Array.IndexOf(connected, true) >= 0;
    public bool AnyPad => Array.IndexOf(connected, true) >= 0;
    public string Describe() => $"slot={slot} keyboard={keyboard} connected={string.Join("", Array.ConvertAll(connected, t => t ? 1 : 0))} hooks={string.Join(",", hooked)}";

    public void UseKeyboard() {
        lock (mine) {
            if (!Asking) return;
            keyboard = true;
            session.Report("keyboard");
        }
    }

    // Copies recognise each other's presses by their time. The game can stand still for much longer than that while
    // it loads, so this must not wait for it: someone else's press would look like a new one and be claimed.
    public void Start() {
        if (watching || read == null) return;
        watching = true;
        new Thread(() => {
            while (true) {
                try { lock (mine) Watch(); Listen(); } catch (Exception e) { Plugin.Out.LogWarning("could not check the controllers: " + e.Message); Thread.Sleep(1000); }
                Thread.Sleep(8);
            }
        }) { IsBackground = true, Name = "Controllers" }.Start();
    }
    bool watching;

    void Watch() {
        long now = Environment.TickCount64;
        for (int i = 0; i < Slots; i++) {
            int buttons = Buttons(i);
            if (!connected[i] && buttons > 0) held[i] = buttons; // it was down before we looked, so who knows since when
            connected[i] = buttons >= 0;
            if (!connected[i] && slot == i && ask) { slot = -1; mine.Clear(); session.Report("new"); } // unplugged: ask again
            int fresh = buttons < 0 ? 0 : buttons & ~held[i];
            held[i] = Math.Max(0, buttons);
            if (fresh == 0) continue;
            if (slot != i) { if (press[i].at == 0) press[i] = (now, fresh); continue; }
            mine.Enqueue((now, fresh));
            while (mine.Count > 6) mine.Dequeue();
            Report();
        }
        for (int i = 0; i < Slots; i++) {
            var p = press[i];
            // Give the controller's owner, if it has one, time to report the same press.
            if (p.at == 0 || now - p.at < Settle) continue;
            press[i] = default;
            if (!Asking || !connected[i] || Owned(p)) continue;
            slot = i;
            quiet = held[i] != 0;
            mine.Clear();
            mine.Enqueue(p);
            Report();
        }
    }

    /// What was pressed on our controller since the last call.
    public Roster.Press Pressed() => (Roster.Press)Interlocked.Exchange(ref pressed, 0);

    void Listen() {
        int s = slot;
        var now = Roster.Press.None;
        if (s >= 0) {
            var state = Marshal.AllocHGlobal(32);
            try {
                if (read((uint)s, state) == 0) {
                    int b = (ushort)Marshal.ReadInt16(state, 4), stick = Marshal.ReadInt16(state, 10);
                    if ((b & 1) != 0 || stick > 16000) now |= Roster.Press.Up;
                    if ((b & 2) != 0 || stick < -16000) now |= Roster.Press.Down;
                    if ((b & 0x1000) != 0) now |= Roster.Press.Choose;
                    if ((b & 0x2000) != 0) now |= Roster.Press.Back;
                    if (Marshal.ReadByte(state, 6) > 100) now |= Roster.Press.Toggle;
                }
            } finally { Marshal.FreeHGlobal(state); }
        }
        Interlocked.Or(ref pressed, (int)now & ~down);
        down = (int)now;
    }

    void Report() => session.Report("pad " + string.Join(" ", mine.Select(p => p.at + ":" + p.buttons)));

    bool Owned((long at, int buttons) p) {
        foreach (var other in session.Others())
            foreach (var word in other.Split(' ')) {
                var part = word.Split(':');
                if (part.Length == 2 && long.TryParse(part[0], out var at) && int.TryParse(part[1], out var b) && b == p.buttons && Math.Abs(at - p.at) < Same) return true;
            }
        return false;
    }

    /// Digital buttons held on a real slot, or -1 if nothing is plugged in there.
    int Buttons(int i) {
        var state = Marshal.AllocHGlobal(32);
        try { return read((uint)i, state) == 0 ? (ushort)Marshal.ReadInt16(state, 4) : -1; }
        finally { Marshal.FreeHGlobal(state); }
    }

    /// Hooks any XInput library the game has loaded since the last call. True if there was a new one.
    public bool HookNew() {
        bool any = false;
        foreach (var lib in Libraries) {
            var h = hooked.Contains(lib) ? IntPtr.Zero : GetModuleHandleW(lib + ".dll");
            if (h == IntPtr.Zero) continue;
            hooked.Add(lib);
            any = true;
            if (NativeLibrary.TryGetExport(h, "XInputGetState", out var get)) read = HookState(get);
            var getEx = GetProcAddress(h, new IntPtr(100)); // XInputGetStateEx, exported by number only
            if (getEx != IntPtr.Zero && getEx != get) HookState(getEx);
            if (NativeLibrary.TryGetExport(h, "XInputSetState", out var set)) {
                Call original = null;
                Call mine = (s, d) => s != 0 ? NotConnected : slot < 0 ? 0 : original((uint)slot, d);
                Keep(mine, INativeDetour.CreateAndApply(set, mine, out original), original);
            }
            if (NativeLibrary.TryGetExport(h, "XInputGetCapabilities", out var caps)) {
                CapsCall original = null;
                CapsCall mine = (s, f, d) => {
                    if (s != 0) return NotConnected;
                    if (slot >= 0 && original((uint)slot, f, d) == 0) return 0;
                    Zero(d, 20);
                    Marshal.WriteInt16(d, 0, 0x0101); // type gamepad, subtype gamepad
                    return 0;
                };
                Keep(mine, INativeDetour.CreateAndApply(caps, mine, out original), original);
            }
        }
        return any;
    }

    Call HookState(IntPtr function) {
        Call original = null;
        Call mine = (s, d) => {
            if (s != 0) return NotConnected;
            if (slot >= 0 && !Mute && original((uint)slot, d) == 0) {
                if (!quiet) return 0;
                if (Marshal.ReadInt16(d, 4) == 0) quiet = false;
            }
            Zero(d, 16); // nothing pressed
            if (Tap && Environment.TickCount64 / 150 % 2 == 0) Marshal.WriteInt16(d, 4, 0x1000); // A
            return 0;
        };
        Keep(mine, INativeDetour.CreateAndApply(function, mine, out original), original);
        return original;
    }

    void Keep(params object[] things) => alive.AddRange(things);
    static void Zero(IntPtr p, int bytes) { for (int i = 0; i < bytes; i += 4) Marshal.WriteInt32(p, i, 0); }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32")] static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
}
