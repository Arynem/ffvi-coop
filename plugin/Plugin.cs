using System;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Last.Entity.Field;
using Last.Management;
using Last.Map;
using UnityEngine;

namespace FfviCoop;

[BepInPlugin("ffvi.coop", "FFVI Co-op", "0.4.2")]
public class Plugin : BasePlugin {
    internal static ManualLogSource Out;
    internal static Settings Cfg;

    public override void Load() {
        Out = Log;
        Cfg = new Settings(Config);
        new HarmonyLib.Harmony("ffvi.coop").PatchAll(typeof(Plugin).Assembly);
        AddComponent<Coop>();
    }
}

/// Values from BepInEx/config/ffvi.coop.cfg; the split-screen launcher overrides them per window.
class Settings {
    public readonly string Server, Room, Password, Name, Session;
    public readonly int Player, Pad;
    public readonly bool Host, Separate;
    internal readonly Bosses.Mode Bosses;
    internal readonly Bosses.Share Battles;
    public bool Guest => Server != "" && !Host;

    public Settings(BepInEx.Configuration.ConfigFile c) {
        // Several copies start at once and share the file, so writing it can fail: do it once, and carry on without.
        c.SaveOnConfigSet = false;
        T Get<T>(string section, string key, T fallback, string help) {
            var v = c.Bind(section, key, fallback, help).Value;
            var env = Environment.GetEnvironmentVariable("FFVI_COOP_" + key.ToUpperInvariant());
            if (string.IsNullOrEmpty(env)) return v;
            try { return (T)Convert.ChangeType(env, typeof(T), System.Globalization.CultureInfo.InvariantCulture); }
            catch (FormatException) { Plugin.Out.LogError($"ignoring bad FFVI_COOP_{key.ToUpperInvariant()}={env}"); return v; }
        }
        Server = Get("Online", "Server", "", "Server to use, as address:port. Empty turns co-op off. The launcher sets all of these.");
        Host = Get("Online", "Host", false, "This copy hosts: its save is the one everybody plays.");
        Bosses = Get("Online", "Bosses", 0, "Boss battles, decided by the host. 0: together, and bosses have more HP for each player. 1: together with normal HP. 2: everyone for themselves.") switch { 1 => FfviCoop.Bosses.Mode.Normal, 2 => FfviCoop.Bosses.Mode.Apart, _ => FfviCoop.Bosses.Mode.Scaled };
        Battles = Get("Online", "Battles", 0, "Ordinary battles, decided by the host. 0: everyone for themselves. 1: together with players nearby. 2: everything together.") switch { 1 => FfviCoop.Bosses.Share.Nearby, 2 => FfviCoop.Bosses.Share.Everything, _ => FfviCoop.Bosses.Share.Off };
        Separate = Get("Online", "Parties", 0, "Who plays which characters, decided by the host. 0: everyone plays the same ones. 1: each character walks with one player at a time.") == 1;
        Room = Get("Online", "Room", "main", "Players in the same room play together.");
        Password = Get("Online", "Password", "", "The server's password. It is sent unencrypted, so don't reuse a real one.");
        Name = Get("Online", "Name", "Player", "Name shown above your character. The host keeps your place under this name.");
        Player = Get("SplitScreen", "Player", 1, "Which of the copies on this computer this is, from 1.");
        Pad = Get("SplitScreen", "Pad", 0, "0 asks the player to press a button. 1-4 picks a controller by number, -1 means keyboard only.");
        Session = Environment.GetEnvironmentVariable("FFVI_COOP_SESSION") ?? ""; // shared by the copies the launcher starts together
        try { if (!System.IO.File.Exists(c.ConfigFilePath)) c.Save(); } catch (System.IO.IOException) { }
    }
}

public class Coop : MonoBehaviour {
    public Coop(IntPtr p) : base(p) { }

    Net net;
    readonly Peers peers = new();
    FieldPlayerController[] controllers = Array.Empty<FieldPlayerController>();
    FieldPlayerController controller; // the game keeps one per way of moving and enables one at a time
    Progress progress;
    Party party;
    Bosses bosses;
    Roster roster;
    Chat chat;
    GUIStyle coverStyle;
    SplitScreen split;
    internal static string Blocked;
    float nextFind, lastError = -100;
#if DEBUG_HOOKS
    DebugHooks debug;
#endif

    internal FieldPlayer Me => controller != null ? controller.fieldPlayer : null;
    internal FieldPlayerController Controller => controller;
    internal static int Map => UserDataManager.Instance()?.CurrentMapId ?? 0;
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp] internal Peers Others => peers;
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp] internal SplitScreen Split => split;
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp] internal Progress Shared => progress;
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp] internal Party Party => party;
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp] internal Bosses Bosses => bosses;
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp] internal Roster Roster => roster;
    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp] internal Chat Chat => chat;
    internal string Status => net?.Status ?? "co-op off";

    void Awake() {
        var c = Plugin.Cfg;
        if (c.Server != "") net = new Net(c.Server, c.Room, c.Password, c.Name);
        if (net != null) { progress = new Progress(net, c.Host); party = new Party(net, progress, c.Host); bosses = new Bosses(net, progress, party, peers, c); roster = new Roster(net, progress, c); chat = new Chat(net, peers, c.Name); }
        if (c.Session != "") split = new SplitScreen(c);
        Application.runInBackground = true;
#if DEBUG_HOOKS
        debug = new DebugHooks(this);
#endif
    }

    void OnApplicationQuit() => split?.Closed();

    void Update() {
        try { Tick(); }
        catch (Exception e) {
            if (Time.unscaledTime - lastError < 5) return;
            lastError = Time.unscaledTime;
            Plugin.Out.LogError(e);
        }
#if DEBUG_HOOKS
        debug.Tick();
#endif
    }

    void Tick() {
        split?.Update();
#if DEBUG_HOOKS
        if (DebugHooks.Bare) return;
#endif
        if (net == null || Blocked != null) return;
        if ((controllers.Length == 0 || controllers[0] == null) && Time.unscaledTime >= nextFind) {
            nextFind = Time.unscaledTime + 0.5f;
            controllers = FindControllers();
        }
        controller = null;
        foreach (var c in controllers)
            if (c != null && (controller == null || c.InputEnable || c == Bosses.Held || c == Roster.Held)) controller = c;
        while (net.Poll(out var m, out var reset)) {
            if (reset) { peers.Clear(); progress.Disconnected(); party.Disconnected(); bosses.Disconnected(); roster.Disconnected(); }
            else { peers.Handle(m); progress.Handle(m); party.Handle(m); bosses.Handle(m); roster.Handle(m); chat.Handle(m); }
        }
        bool overworld = controller != null && controller.mapHandle?.TryCast<Last.Map.FieldController>()?.IsBirdView == true;
        if (overworld && progress.Free) split?.RefreshOverworld();
        peers.Update(net, Me, Map, overworld);
        progress.Update(controller);
        roster.Update(controller);
        chat.Update(!Roster.Open && split?.Prompt == null);
        if (split?.Pressed() is Roster.Press p && !Chat.Quiet) roster.Input(p, controller);
        party.Update();
        bosses.Update(controller?.mapHandle?.TryCast<Last.Map.FieldController>(), controller);
        if (split != null) { split.Tap = party.SkipLogos; split.Mute = party.Loading || Roster.Open; }
    }

    [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
    static FieldPlayerController[] FindControllers() =>
        UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<FieldPlayerController>()).Select(o => o.Cast<FieldPlayerController>()).ToArray();

    void OnGUI() {
        if (net == null || Event.current.type != EventType.Repaint) return;
        if (party.Cover is string cover) {
            coverStyle ??= new GUIStyle { normal = { background = Texture2D.whiteTexture } };
            GUI.backgroundColor = Color.black;
            GUI.Label(new Rect(0, 0, Screen.width, Screen.height), "", coverStyle);
            GUI.backgroundColor = Color.white;
            peers.Label(new Rect(0, Screen.height * 0.45f, Screen.width, 40), cover, TextAnchor.MiddleCenter);
        } else { if (!Bosses.InBattle && !Roster.Open) peers.OnGUI(); bosses.OnGUI(peers); roster.OnGUI(peers); }
        chat.OnGUI(peers);
        if (split?.Prompt is string prompt) peers.Label(new Rect(0, Screen.height * 0.9f, Screen.width, 40), prompt, TextAnchor.MiddleCenter);
        if (Blocked != null || net.Status != "connected") peers.Label(new Rect(8, 6, Screen.width, 32), "Co-op " + (Blocked ?? net.Status), TextAnchor.MiddleLeft);
        else if ((party.Toast ?? bosses.Toast ?? roster.Toast ?? progress.Toast) is string toast) peers.Label(new Rect(8, 6, Screen.width, 32), toast, TextAnchor.MiddleLeft);
    }
}
