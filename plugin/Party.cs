using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using Last.Data.User;
using Last.Defaine;
using Last.Interpreter;
using Last.Management;
using Last.Map;
using Last.UI;
using Last.UI.KeyInput;
using UnityEngine;
using ResultCode = Il2CppSystems.Files.FileOperationUtility.ResultCode;

namespace FfviCoop;

/// The host owns the only save. Guests ask the host for a starting point and load it through their
/// own throwaway save folder; whenever the host saves, each guest's own position and gear is stored next to that save.
class Party {
    enum Op : byte { Ask = 1, Start = 2, Saved = 3, Keep = 4 }
    enum Step { Need, Opening, List, Confirm, Entering, Playing, Leaving }

    const byte All = 255;
    const int Chunk = 50000, MaxSave = 16 << 20, NoSlot = -1, AtHost = -2;
    readonly Net net;
    readonly Progress progress;
    readonly bool host;
    readonly Dictionary<byte, string> names = new();
    readonly Dictionary<byte, (Op op, int slot, byte[] data, int have)> incoming = new();
    // host
    readonly HashSet<byte> asking = new(), respawning = new(); // the second had a game over, and starts again where the host is
    readonly Dictionary<string, byte[]> latest = new(); // each guest's most recent state, by name
    int slot = NoSlot, knownLoads;
    float slotSince = -100;
    // guest
    Step step = Step.Need;
    byte[] start;
    bool leave, owesSave, respawn;
    int saveSlot = NoSlot;
    float nextAsk, nextKeep, stepSince, nextLook, nextOver, fell;
    TitleWindowController title;

    static int savedSlot = NoSlot, loadedSlot = NoSlot;
    static float refused = -100;

    public Party(Net n, Progress p, bool isHost) { self = this; net = n; progress = p; host = isHost; }
    static Party self;

    public string Describe() => host ? $"host slot={slot} latest={string.Join(",", latest.Keys)}" : $"guest step={step} start={start?.Length}";
    public bool Loading => !host && (step != Step.Playing || progress.Elsewhere);
    /// While the mod works the menus for a guest, their keys must not choose another save there.
    internal static bool Deaf => self != null && (self.Loading && !self.SkipLogos || self.fell > 0);
    /// The logos before the title screen can be skipped with a button.
    public bool SkipLogos => !host && step == Step.Need && title == null;
    public string Cover => !Loading ? null : net.Status != "connected" ? "Connecting to the host" : start == null ? "Waiting for the host to be walking around" : "Joining the host's game";
    public string Toast => Time.unscaledTime - refused < 5 ? "Only the host can save and load. Your place and gear are kept with the host's save." : null;

    public void Disconnected() { names.Clear(); incoming.Clear(); asking.Clear(); respawning.Clear(); nextAsk = 0; }

    public void Handle(Msg m) {
        switch (m.Kind) {
            case Kind.Joined: names[m.Id] = m.Text; break;
            case Kind.Left: names.Remove(m.Id); incoming.Remove(m.Id); asking.Remove(m.Id); respawning.Remove(m.Id); break;
            case Kind.HostLoaded when !host:
                respawn = false;
                // What we were given belongs to the game before. If we're entering that one already, we leave it again right after.
                if (step is Step.Need or Step.Leaving) { start = null; nextAsk = 0; } else leave = true;
                break;
            case Kind.Got: Receive(m.Id, m.Data); break;
        }
    }

    void Receive(byte from, byte[] b) {
        if (b.Length < 13 || b[0] >= Roster.FirstOp) return;
        var op = (Op)b[0];
        int at = BitConverter.ToInt32(b, 1), total = BitConverter.ToInt32(b, 5), offset = BitConverter.ToInt32(b, 9), n = b.Length - 13;
        if (total < 0 || total > MaxSave) return;
        if (offset == 0) incoming[from] = (op, at, new byte[total], 0);
        if (!incoming.TryGetValue(from, out var part) || part.op != op || part.have != offset || offset + n > part.data.Length) return;
        Buffer.BlockCopy(b, 13, part.data, offset, n);
        incoming[from] = part with { have = offset + n };
        if (offset + n < part.data.Length) return;
        incoming.Remove(from);
        if (host) {
            if (op == Op.Ask) { asking.Add(from); if (at == AtHost) respawning.Add(from); else respawning.Remove(from); }
            if (op == Op.Keep && names.TryGetValue(from, out var name)) {
                latest[name] = part.data;
                if (at != NoSlot && at == slot) Store(slot, name, part.data);
            }
        } else {
            if (op == Op.Start && step == Step.Need) start = part.data;
            if (op == Op.Saved) { owesSave = true; saveSlot = at; }
        }
    }

    void Send(byte to, Op op, int at, byte[] data) {
        int offset = 0;
        do {
            int n = Math.Min(Chunk, data.Length - offset);
            var b = new byte[13 + n];
            b[0] = (byte)op;
            BitConverter.TryWriteBytes(b.AsSpan(1), at);
            BitConverter.TryWriteBytes(b.AsSpan(5), data.Length);
            BitConverter.TryWriteBytes(b.AsSpan(9), offset);
            Buffer.BlockCopy(data, offset, b, 13, n);
            net.SendTo(to, b);
            offset += n;
        } while (offset < data.Length);
    }

    public void Update() {
        if (host) UpdateHost(); else UpdateGuest();
    }

    // ---- host ----

    void UpdateHost() {
        if (knownLoads != Progress.Loads) {
            knownLoads = Progress.Loads;
            // One load counts more than once. A new game belongs to no slot until it is saved.
            if (loadedSlot != NoSlot) { slot = loadedSlot; loadedSlot = NoSlot; slotSince = Time.unscaledTime; }
            else if (Time.unscaledTime - slotSince > 10) slot = NoSlot;
            latest.Clear();
        }
        if (savedSlot != NoSlot) {
            int to = savedSlot;
            savedSlot = NoSlot;
            // Players who aren't here now keep the place they had in the save we came from.
            if (slot != to) CarryOver(slot, to);
            slot = to;
            foreach (var (name, data) in latest) Store(to, name, data);
            Send(All, Op.Saved, to, Array.Empty<byte>());
        }
        if (asking.Count == 0 || !progress.Free || !progress.On) return;
        byte[] mine = null;
        foreach (var id in asking) {
            if (!names.TryGetValue(id, out var name)) continue;
            var data = latest.GetValueOrDefault(name) ?? Stored(slot, name);
            bool back = data != null && respawning.Contains(id);
            Plugin.Out.LogInfo($"{name} starts from {(data == null ? "where the host is" : back ? "where the host is, with their own party" : "their own place")}");
            if (back) data = Progress.LeadsSeveral ? null : MoveTo(data, mine ??= Capture());
            Send(id, Op.Start, NoSlot, data ?? (mine ??= Capture()));
        }
        asking.Clear();
        respawning.Clear();
    }

    static string Folder(int slot) => Path.Combine(Saves.Players, "slot" + slot);

    static string FileFor(int slot, string name) =>
        // Names come from other computers, so they never become file names directly.
        Path.Combine(Folder(slot), Convert.ToHexString(Encoding.UTF8.GetBytes(name)).PadLeft(2, '0') + ".sav");

    static byte[] Stored(int slot, string name) {
        if (slot == NoSlot) return null;
        var f = FileFor(slot, name);
        return File.Exists(f) ? File.ReadAllBytes(f) : null;
    }

    static void Store(int slot, string name, byte[] data) {
        var f = FileFor(slot, name);
        Directory.CreateDirectory(Folder(slot));
        File.WriteAllBytes(f + ".tmp", data);
        File.Move(f + ".tmp", f, true);
    }

    static void CarryOver(int from, int to) {
        // What was stored with the save being replaced no longer matches it.
        if (Directory.Exists(Folder(to))) foreach (var f in Directory.GetFiles(Folder(to), "*.sav")) File.Delete(f);
        if (from == NoSlot || !Directory.Exists(Folder(from))) return;
        Directory.CreateDirectory(Folder(to));
        foreach (var f in Directory.GetFiles(Folder(from), "*.sav")) File.Copy(f, Path.Combine(Folder(to), Path.GetFileName(f)), true);
    }

    // ---- guest ----

    void Go(Step s) { step = s; stepSince = Time.unscaledTime; }

    void UpdateGuest() {
        float now = Time.unscaledTime;
        if (title == null && now >= nextLook) { nextLook = now + 0.25f; title = Find<TitleWindowController>(); }
        if (step != Step.Need && step != Step.Playing && now - stepSince > 20) {
            Plugin.Out.LogWarning($"joining got stuck at {step}, trying again");
            start = null;
            leave = step == Step.Leaving;
            Go(leave ? Step.Playing : Step.Need);
        }
        switch (step) {
            case Step.Need:
                if (start == null && net.Status == "connected" && now >= nextAsk) { nextAsk = now + 5; Send(All, Op.Ask, respawn ? AtHost : NoSlot, Array.Empty<byte>()); }
                if (start == null || title?.stateMachine == null || now - stepSince < 0.5f) return;
                if (title.stateMachine.Current == TitleWindowController.State.None) {
                    // "Press any button": skipping past it leaves the game's own interface switched off.
                    title.ChangeStateFromNoneToSelect();
                    stepSince = now;
                    return;
                }
                if (title.stateMachine.Current != TitleWindowController.State.Select) return;
                title.stateMachine.Change(TitleWindowController.State.LoadGame);
                Go(Step.List);
                break;
            case Step.List: {
                var list = title?.loadGameController?.listController;
                if (list?.OnKeyAction == null || list.contentList == null || list.contentList.Count == 0 || now - stepSince < 0.4f) return;
                var data = Unpack(start);
                var saves = SaveSlotManager.Instance();
                var result = saves.Save(data.Id, data); // the game reads the file again before loading it
                if (result != ResultCode.Success) { Plugin.Out.LogError($"could not prepare the host's game: {result}"); start = null; Go(Step.Need); return; }
                list.CurrentSlotData = data;
                list.OnKeyAction.Invoke();
                Go(Step.Confirm);
                break;
            }
            case Step.Confirm: {
                var yes = title?.loadGameController?.savePopup?.OnPositiveAction;
                if (yes == null || now - stepSince < 0.2f) return;
                yes.Invoke();
                Go(Step.Entering);
                break;
            }
            case Step.Entering:
                if (!progress.Free || !progress.On) return;
                start = null;
                owesSave = respawn = false;
                nextKeep = now + 5;
                knownLoads = Progress.Loads;
                Go(Step.Playing);
                break;
            case Step.Playing:
                if (title != null && !progress.Free) { fell = 0; nextAsk = 0; start = null; progress.Elsewhere = false; Go(Step.Need); return; } // game over, or left through the menu
                if (knownLoads != Progress.Loads && !progress.Elsewhere) {
                    // After a game over, or in the menu, the game offers saves that are not the host's.
                    Plugin.Out.LogInfo("that was not the host's game, joining again");
                    progress.Elsewhere = leave = true;
                    start = null;
                }
                if (!progress.Free) { AfterGameOver(now); return; }
                fell = 0;
                if (leave) {
                    leave = false;
                    Plugin.Out.LogInfo("the host loaded a save, joining again");
                    if (Prompt() is FieldHelpController ask) ask.OpenBackToTitlePopup();
                    Go(Step.Leaving);
                } else if (owesSave || now >= nextKeep) {
                    // The regular copy lets someone who drops out come back where they were.
                    nextKeep = now + 30;
                    Send(All, Op.Keep, owesSave ? saveSlot : NoSlot, Capture());
                    owesSave = false;
                }
                break;
            case Step.Leaving:
                if (title != null) { nextAsk = 0; progress.Elsewhere = false; Go(Step.Need); return; }
                if (now - stepSince < 0.5f || Prompt()?.IsOpenPopup != true) return;
                Confirm(Prompt());
                break;
        }
    }

    /// The game over screen offers saves to load, and none of them is the host's game. Going back to the title joins that again.
    void AfterGameOver(float now) {
        if (fell == 0 || now - fell < 2 || now < nextOver) return;
        nextOver = now + 0.25f;
        var over = Find<GameOverPopupController>();
        if (over == null || !over.IsOpen || over.stateMachine == null) { fell = 0; return; }
        progress.Elsewhere = respawn = true;
        if (over.stateMachine.Current == GameOverPopupController.State.BackTitlePopup) over.commonPopup?.OnPositiveAction?.Invoke();
        else if (over.stateMachine.Current != GameOverPopupController.State.End) { Plugin.Out.LogInfo("game over, joining the host again"); over.SetNextState(GameOverPopupController.State.BackTitlePopup); }
    }

    /// The game's own "return to title" question, which is the only thing that leaves cleanly.
    internal static FieldHelpController Prompt() {
        // It is switched off until asked, and there is also a template that isn't in any scene.
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<FieldHelpController>())) {
            var c = o.Cast<FieldHelpController>();
            if (!string.IsNullOrEmpty(c.gameObject.scene.name)) return c;
        }
        return null;
    }
    internal static void Confirm(FieldHelpController ask) => ask._OpenBackToTitlePopup_b__36_0();

    internal static T Find<T>() where T : UnityEngine.Object =>
        UnityEngine.Object.FindObjectOfType(Il2CppInterop.Runtime.Il2CppType.Of<T>())?.Cast<T>();

    // ---- save data ----

    internal static byte[] Capture() {
        var maps = SaveMapManager.Instance;
        maps.DelegateSetupParameters?.Invoke(false); // writes down where we are standing
        var user = UserDataManager.Instance();
        return Pack(user.ToJSON(false), maps.ToJson(false), DataStorage.Instance.Serialize(), user.Config.ToJSON());
    }

    static byte[] Pack(params string[] parts) {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(new GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest), Encoding.UTF8)) foreach (var p in parts) w.Write(p);
        return ms.ToArray();
    }

    /// Who somebody is and what they have, put where somebody else is.
    static byte[] MoveTo(byte[] who, byte[] where) {
        try {
            SaveSlotData a = Unpack(who), b = Unpack(where);
            JsonNode user = JsonNode.Parse(a.UserData), there = JsonNode.Parse(b.UserData);
            foreach (var key in new[] { "currentArea", "currentLocation", "ownedTransportationList" }) user[key] = there[key] is { } v ? JsonNode.Parse(v.ToJsonString(Plain)) : null;
            return Pack(user.ToJsonString(Plain), b.MapData, b.DataStorage, a.ConfigData);
        } catch (Exception e) { Plugin.Out.LogError("could not move a player to the host: " + e); return who; }
    }
    static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static SaveSlotData Unpack(byte[] data) {
        using var r = new BinaryReader(new GZipStream(new MemoryStream(data), CompressionMode.Decompress), Encoding.UTF8);
        var d = new SaveSlotData {
            Id = 1, UserData = r.ReadString(), MapData = r.ReadString(), DataStorage = r.ReadString(), ConfigData = r.ReadString(),
            PictureData = "", TimeStamp = DateTime.Now.ToString(System.Globalization.CultureInfo.InvariantCulture),
            IsSuccess = true, IsLoad = true,
        };
        d.CreateSlotListData();
        return d;
    }

    // Left alone, the title screen starts a long demo, and a guest could only join once that ends.
    // Stopping the demo itself is too late: the game would still go back to the title after the next battle.
    [HarmonyPatch(typeof(TitleWindowController), nameof(TitleWindowController.IsIdleState))]
    static class Idle { static void Postfix(ref bool __result) { if (Plugin.Cfg.Guest) __result = false; } }

    [HarmonyPatch(typeof(SaveSlotManager), nameof(SaveSlotManager.Save), typeof(int), typeof(Il2CppSystem.Action<bool>), typeof(bool))]
    static class Save {
        static bool Prefix(ref ResultCode __result, Il2CppSystem.Action<bool> callback) {
            if (Plugin.Cfg.Host) try { self?.progress.CatchUp(); } catch (Exception e) { Plugin.Out.LogError("could not catch up before saving: " + e); }
            if (!Plugin.Cfg.Guest) return true;
            refused = Time.unscaledTime;
            __result = ResultCode.Success; // anything else makes the game show an error
            callback?.Invoke(true);
            return false;
        }
        static void Postfix(int slotId, ResultCode __result) {
            if (Plugin.Cfg.Host && __result == ResultCode.Success) savedSlot = slotId;
        }
    }

    [HarmonyPatch(typeof(GameOverPopupController), nameof(GameOverPopupController.Open))]
    static class Fell { static void Postfix() { if (Plugin.Cfg.Guest && self != null) self.fell = Time.unscaledTime; } }

    static bool HostOnly(MenuCommandId id) => Plugin.Cfg.Guest && id is (MenuCommandId.Save or MenuCommandId.Load or MenuCommandId.Interruption);

    [HarmonyPatch(typeof(CommandMenuContentView), nameof(CommandMenuContentView.SetEnable))]
    static class Grey { static void Prefix(CommandMenuContentView __instance, ref bool isEnable) { if (__instance.Data is { } d && HostOnly(d.Id)) isEnable = false; } }

    [HarmonyPatch(typeof(MainMenuController), nameof(MainMenuController.OnCommandMenuKeyAction))]
    static class Choose {
        static bool Prefix(MenuCommandId id) {
            if (!HostOnly(id)) return true;
            refused = Time.unscaledTime;
            return false;
        }
    }

    // The game has two ways of loading; the title screen and the menu use the first.
    [HarmonyPatch(typeof(SaveSlotManager), nameof(SaveSlotManager.LoadAsync), typeof(int), typeof(Il2CppSystem.Action<bool>), typeof(bool))]
    static class Load { static void Prefix(int slotId) { loadedSlot = slotId; Plugin.Out.LogInfo("loading save " + slotId); } }
    [HarmonyPatch(typeof(SaveSlotManager), nameof(SaveSlotManager.GotoLoadSaveData))]
    static class Goto { static void Prefix(SaveSlotData saveData) { loadedSlot = saveData?.Id ?? NoSlot; Plugin.Out.LogInfo("going to save " + loadedSlot); } }
}
