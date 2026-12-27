using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Last.Data.User;
using Last.Defaine.User;
using Last.Entity.Field;
using Last.Interpreter;
using Last.Management;
using Last.Map;
using Last.Message;
using UnityEngine;
using MoveState = Last.Entity.Field.FieldPlayerConstants.MoveState;

namespace FfviCoop;

/// Keeps story flags, chests, items, gil, espers and party members the same for everyone in the room.
///
/// Rather than hooking every way the game can change these, it compares them with the last
/// agreed state a few times a second. It only sends or applies anything while the player is walking
/// around freely, so others receive whole events and nothing changes under a running one.
class Progress {
    const byte Scenario = 1, Treasure = 2, Variable = 3, Airship = 4, Item = 10, Gil = 11, Esper = 12, Lineup = 21;
    internal const byte Member = 20, Character = 22;
    enum Phase { Off, Asked, On }

    static int loads; // counts saves loaded and new games started
    readonly Net net;
    readonly Dictionary<(byte, int), int> agreed = new();
    readonly Dictionary<int, byte[]> characters = new();
    readonly List<Msg> pending = new();
    List<Entry> offline = new();
    Phase phase;
    bool snapshotReady, seedWanted, reloaded;
    int knownLoads, wasMap;
    const float Jump = 150; // further than anyone walks between two looks
    Vector3 was;
    static float settled;
    static float leaving = -100; // when the last change of map began
    static float reading = -100; // when the game began to read a save
    float next, freeSince = -1, toastUntil;
    string toast;

    /// Set while a guest is in some other game than the host's, which must not mix with it.
    public bool Elsewhere;

    readonly bool host;
    public Progress(Net n, bool isHost) { net = n; host = isHost; }
    public static int Loads => loads;
    public bool On => phase == Phase.On && knownLoads == loads;
    public bool Free => freeSince >= 0 && Time.unscaledTime - freeSince >= 0.7f;
    public string Toast => Time.unscaledTime < toastUntil ? toast : null;
    /// Changes from others that wait until this player walks around.
    public int Passes { get; private set; } // how often everything was compared and shared
    public bool Behind => pending.Count > 0;
    public static bool Riding => riding;
    /// The story has this player lead several parties in turn.
    public static bool LeadsSeveral => Flag(SwitchParties) && UserDataManager.Instance() is { } u && Enumerable.Range(0, 3).Count(slot => InSlot(u, slot).Count > 0) > 1;
    /// Told what we sent about a character.
    public Action<int, string> Shared;
    /// Takes over what others did with their characters.
    public Action Characters;
    public string Describe() => $"phase={phase} loads={loads} free={freeSince >= 0} story={Story} pending={pending.Count} agreed={agreed.Count} last={lastSent}";
    string lastSent = "";

    // Flags about what one player is doing right now: the moogle defense, several parties at once, no touch, no menu.
    static readonly HashSet<int> personal = new() { 553, 557, 558, 559 };
    const int SwitchParties = 557, MoogleDefense = 553, WorldEnded = 297; // the game's SpcialFlagData names these
    const int OldWorld = 1, NewWorld = 2, SolitaryHut = 191;

    static bool Mine(byte cat, int idx) => cat == Scenario && personal.Contains(idx);
    static bool Flag(int i) => (DataStorage.Instance.scenario.bits[i / 32] >> (i % 32) & 1) != 0;

    static bool Adds(byte cat) => cat is Item or Gil;

    [HarmonyPatch(typeof(DataStorage), nameof(DataStorage.Deserialize))]
    static class Loaded { static void Postfix() { loads++; reading = -100; settled = Time.unscaledTime + 1.5f; } }
    // The characters and items of a save come in one by one while the old game still seems to go on.
    [HarmonyPatch(typeof(UserDataManager), nameof(UserDataManager.FromJsonAsync))]
    static class Reading { static void Prefix() { reading = Time.unscaledTime; Plugin.Out.LogInfo("reading a save"); } }
    [HarmonyPatch(typeof(EventProcedure), nameof(EventProcedure.EventGotoMap))]
    static class Leaving { static void Prefix() => leaving = Time.unscaledTime; }
    [HarmonyPatch(typeof(DataStorage), nameof(DataStorage.Initialize))]
    static class Started { static void Postfix() => loads++; }

    public void Disconnected() {
        phase = Phase.Off;
        snapshotReady = seedWanted = false;
        pending.Clear();
        characters.Clear();
    }

    public void Handle(Msg m) {
        switch (m.Kind) {
            case Kind.Seed: seedWanted = true; break;
            case Kind.SnapshotEnd: snapshotReady = true; break;
            case Kind.Blob: if (m.Cat == Character) characters[m.Idx] = m.Data; break;
            case Kind.Set: case Kind.Add: pending.Add(m); break;
        }
    }

    public void Update(FieldPlayerController field) {
        // Every frame: controls keep working while the screen fades to another map, and nothing may start then.
        var at = field?.fieldPlayer?.transform.localPosition ?? was;
        bool moved = Coop.Map != wasMap || (at - was).sqrMagnitude > Jump * Jump;
        wasMap = Coop.Map;
        was = at;
        if (moved) { leaving = -100; settled = Time.unscaledTime + 1.5f; }
        if (Time.unscaledTime - reading < 15 || Time.unscaledTime - leaving < 5 || Time.unscaledTime < settled) { freeSince = -1; return; }
        if (Time.unscaledTime < next) return;
        next = Time.unscaledTime + 0.25f;
        bool free = field != null && (field.InputEnable || field == Bosses.Held || field == Roster.Held) && field.gameObject.activeInHierarchy && field.fieldPlayer != null
            && field.fieldPlayer.gameObject.activeInHierarchy && !Story && !Bosses.InBattle;
        if (!free) { freeSince = -1; return; }
        if (freeSince < 0) freeSince = Time.unscaledTime;
        riding = field.fieldPlayer.moveState is not (MoveState.Walk or MoveState.Dush);
        if (Elsewhere || Time.unscaledTime - freeSince < 0.7f || net.Status != "connected") return;

        if (knownLoads != loads) {
            // A different save: nothing we agreed on applies to it any more.
            knownLoads = loads;
            agreed.Clear();
            offline.Clear();
            Disconnected();
            reloaded = host;
        }
        switch (phase) {
            case Phase.Off:
                // Without a load in between, what changed while disconnected is ours to contribute.
                if (agreed.Count > 0) offline = Changes(Read());
                phase = Phase.Asked;
                net.Send(reloaded ? Kind.Reset : Kind.Want);
                reloaded = false;
                break;
            case Phase.Asked when seedWanted:
                seedWanted = false;
                offline.Clear();
                agreed.Clear();
                var all = Read();
                foreach (var c in Owned()) SendCharacter(c);
                net.SendEntries(Kind.Set, all.Where(e => e.Value != 0).Select(e => new Entry(e.Key.Item1, e.Key.Item2, e.Value)).ToList());
                net.Send(Kind.SeedDone);
                Agree(all);
                phase = Phase.On;
                Say("Hosting: others can join now");
                break;
            case Phase.Asked when snapshotReady:
                snapshotReady = false;
                Adopt(field);
                phase = Phase.On;
                Say(host ? "Sharing progress again" : "You joined the host's game");
                break;
            case Phase.On:
                Share(Changes(Read()));
                if (pending.Count > 0) {
                    Apply(Take(), field);
                    Agree(Read());
                }
                Passes++;
                break;
        }
    }

    /// Before the host saves from the menu: what the others did meanwhile belongs in that save, not in the next.
    public void CatchUp() {
        if (!On || !Free && !Bosses.InMenu || Story || Bosses.InBattle) return;
        // The end of the old world also moves the host, which has to wait until the menu is closed.
        if (!Flag(WorldEnded) && pending.Any(m => m.Entries.Any(e => e.Cat == Scenario && e.Idx == WorldEnded && e.Val != 0))) return;
        if (pending.Count > 0) {
            Share(Changes(Read()));
            Apply(Take(), null);
            Agree(Read());
            Plugin.Out.LogInfo("took over what the others did before saving");
        }
        Characters?.Invoke();
    }

    void Say(string s) { toast = s; toastUntil = Time.unscaledTime + 6; Plugin.Out.LogInfo(s); }

    /// In a cutscene, a conversation or any other text box. The game often leaves the controls on during these.
    public static bool Story => Integrator.Instance?.working == true
        || Open(MessageWindowManager.instance, m => m.IsOpen()) || Open(MessageMultipleWindowManager.instance, m => m.IsOpen())
        || Open(MessageSelectWindowManager.instance, m => m.IsOpen()) || Open(MessageChoiceWindowManager.instance, m => m.IsOpen())
        || Open(LineFadeMessageManager.instance, m => m.IsOpen);

    static bool Open<T>(T window, Func<T, bool> open) where T : UnityEngine.Object => window != null && open(window);

    // ---- comparing ----

    /// Everything we share, as numbers. Party line-ups are included but handled specially.
    static Dictionary<(byte, int), int> Read() {
        var now = new Dictionary<(byte, int), int>();
        var ds = DataStorage.Instance;
        void Bits(byte cat, DataStorage.Flags f) {
            var bits = f.bits;
            for (int w = 0; w < bits.Length; w++) {
                uint v = bits[w];
                for (int b = 0; v != 0; b++, v >>= 1) if ((v & 1) != 0 && !Mine(cat, w * 32 + b)) now[(cat, w * 32 + b)] = 1;
            }
        }
        Bits(Scenario, ds.scenario);
        Bits(Treasure, ds.treasure);
        var g = ds.global;
        for (int i = 0; i < g.Length; i++) if (g[i] != 0) now[(Variable, i)] = g[i];
        var user = UserDataManager.Instance();
        foreach (var list in new[] { user.normalOwnedItems, user.importantOwendItems })
            foreach (var kv in list) {
                var it = kv.Value;
                if (it != null && it.Count > 0) now[(Item, it.ContentId)] = now.GetValueOrDefault((Item, it.ContentId)) + it.Count;
            }
        now[(Gil, 0)] = user.OwendGil;
        foreach (var id in user.OwnedMagicStoneList) now[(Esper, id)] = 1;
        foreach (var c in Owned()) now[(Member, c.Id)] = c.IsEnableCorps ? 2 : 1;
        foreach (var kv in user.corpsSlots) {
            int at = 0;
            foreach (var c in kv.Value) now[(Lineup, kv.Key * 100 + at++)] = c.CharacterId * 10 + (int)c.Id;
        }
        // In the air it has no real place yet.
        if (!riding) foreach (var t in user.OwnedTransportationList)
            if (IsAirship(t.Id) && t.Enable && t.MapId is OldWorld or NewWorld) now[(Airship, t.Id)] = t.MapId << 20 | (int)t.Position.x << 10 | (int)t.Position.y;
        return now;
    }

    static bool riding;
    static bool IsAirship(int id) => id is 4 or 5; // the Blackjack and the Falcon; the rest are chocobos and the like

    internal static IEnumerable<OwnedCharacterData> Owned() {
        foreach (var c in UserDataManager.Instance().OwnedCharacterList) if (c != null) yield return c;
    }

    /// Differences from the agreed state: new values, or amounts for things that add up.
    List<Entry> Changes(Dictionary<(byte, int), int> now) {
        var diff = new List<Entry>();
        foreach (var key in now.Keys.Union(agreed.Keys)) {
            int a = now.GetValueOrDefault(key), b = agreed.GetValueOrDefault(key);
            if (a != b) diff.Add(new Entry(key.Item1, key.Item2, Adds(key.Item1) ? a - b : a));
        }
        // Everyone flies their own airship; only getting or losing one is news.
        diff.RemoveAll(e => e.Cat == Airship && (riding || e.Val != 0 && agreed.GetValueOrDefault((Airship, e.Idx)) != 0));
        // Swapping people at will is personal; only share a line-up when who is available changed.
        if (Roster.Separate || !diff.Any(e => e.Cat == Member)) diff.RemoveAll(e => e.Cat == Lineup);
        else {
            diff.RemoveAll(e => e.Cat == Lineup);
            diff.AddRange(now.Keys.Union(agreed.Keys).Where(k => k.Item1 == Lineup).Select(k => new Entry(Lineup, k.Item2, now.GetValueOrDefault(k))));
        }
        return diff;
    }

    void Agree(Dictionary<(byte, int), int> now) {
        agreed.Clear();
        foreach (var kv in now) agreed[kv.Key] = kv.Value;
    }

    void Share(List<Entry> diff) {
        if (diff.Count == 0) return;
        // With separate parties somebody else may walk with them from here on, and the story may have changed them too.
        foreach (var e in diff.Where(e => e.Cat == Member && (Roster.Separate ? e.Val != 0 : !agreed.ContainsKey((Member, e.Idx)))))
            foreach (var c in Owned()) if (c.Id == e.Idx) SendCharacter(c);
        net.SendEntries(Kind.Set, diff.Where(e => !Adds(e.Cat)).ToList());
        net.SendEntries(Kind.Add, diff.Where(e => Adds(e.Cat)).ToList());
        lastSent = string.Join(" ", diff.Take(12).Select(e => $"{e.Cat}:{e.Idx}={e.Val}"));
        foreach (var e in diff) agreed[(e.Cat, e.Idx)] = Adds(e.Cat) ? agreed.GetValueOrDefault((e.Cat, e.Idx)) + e.Val : e.Val;
    }

    void SendCharacter(OwnedCharacterData c) {
        var text = c.ToJSON();
        Shared?.Invoke(c.Id, text);
        if (!net.SendBlob(Character, c.Id, Encoding.UTF8.GetBytes(text))) Plugin.Out.LogWarning($"{c.Name} is too large to share");
    }

    // ---- applying ----

    List<Entry> Take() {
        var changes = new List<Entry>();
        foreach (var m in pending) changes.AddRange(m.Entries);
        pending.Clear();
        return changes;
    }

    /// Makes this game match the room, then adds back anything we did while disconnected.
    void Adopt(FieldPlayerController field) {
        var room = new Dictionary<(byte, int), int>();
        foreach (var m in pending)
            foreach (var e in m.Entries) {
                var k = (e.Cat, e.Idx);
                if (Mine(e.Cat, e.Idx)) continue;
                room[k] = m.Kind == Kind.Add ? Math.Max(0, room.GetValueOrDefault(k) + e.Val) : e.Val;
            }
        pending.Clear();
        agreed.Clear();
        foreach (var kv in room) agreed[kv.Key] = kv.Value;
        // Changes() lists what we have over the room, so its opposite takes us there.
        var mine = Read();
        var fix = new List<Entry>();
        foreach (var k in room.Keys.Union(mine.Keys)) {
            int want = room.GetValueOrDefault(k), have = mine.GetValueOrDefault(k);
            if (k.Item1 == Member && want == 0) continue; // never delete someone's character
            if (k.Item1 == Airship && (want == 0 || have != 0)) continue;
            if (want != have) fix.Add(new Entry(k.Item1, k.Item2, Adds(k.Item1) ? want - have : want));
        }
        if (Roster.Separate || !fix.Any(e => e.Cat == Member)) fix.RemoveAll(e => e.Cat == Lineup);
        Apply(fix, field);
        Agree(Read());
        if (offline.Count > 0) {
            Apply(offline, field);
            Share(Changes(Read()));
            offline.Clear();
        }
    }

    void Apply(List<Entry> changes, FieldPlayerController field) {
        var ds = DataStorage.Instance;
        var user = UserDataManager.Instance();
        var items = new OwnedItemClient();
        bool chests = false, party = false, before = Flag(WorldEnded);
        var lineup = new int[4];
        bool gotLineup = false, joined = false;
        // Characters must exist before a line-up can mention them.
        foreach (var e in changes.OrderBy(e => e.Cat == Lineup)) {
            try {
                if (Mine(e.Cat, e.Idx)) continue; // from a version that still shared these
                switch (e.Cat) {
                    case Scenario: SetBit(ds.scenario, e); break;
                    case Treasure: SetBit(ds.treasure, e); chests = true; break;
                    case Variable: if (e.Idx >= 0 && e.Idx < ds.global.Length) ds.global[e.Idx] = e.Val; break;
                    case Item:
                        if (e.Val > 0) items.AddOwnedItem(e.Idx, e.Val);
                        else {
                            // Leave what this player's party is wearing.
                            var own = user.SearchOwnedItem(e.Idx);
                            int n = own == null ? 0 : Math.Min(-e.Val, own.Count - own.EquipCount);
                            if (n > 0) items.RemoveOwnedItem(e.Idx, n);
                        }
                        break;
                    case Gil: if (e.Val > 0) items.AddGil(e.Val); else items.RemoveGil(Math.Min(-e.Val, user.OwendGil)); break;
                    case Esper: if (e.Val != 0) items.AddMagicStone(e.Idx); else items.RemoveMagicStone(e.Idx); break;
                    case Member:
                        bool had = Owned().Any(c => c.Id == e.Idx && c.IsEnableCorps);
                        party |= SetMember(e.Idx, e.Val);
                        joined |= e.Val == 2 && !had;
                        break;
                    case Lineup: if (e.Idx is >= 0 and < 4) { lineup[e.Idx] = e.Val; gotLineup = true; } break;
                    case Airship: if (e.Val != 0) Park(e.Idx, e.Val, field?.mapHandle?.TryCast<FieldController>()); break;
                }
            } catch (Exception x) { Plugin.Out.LogError($"could not apply {e}: {x}"); }
        }
        bool ended = !before && Flag(WorldEnded);
        // Roster takes care of separate parties, but the new world needs somebody to wake up in it at once.
        if (Roster.Separate) party = ended && Regroup(Owned().Where(c => c.IsEnableCorps).Take(4).Select(c => c.Id * 10 + (int)CorpsId.Front).ToArray(), true, true);
        else if (gotLineup || party) party = Regroup(gotLineup ? lineup : null, joined, ended);
        if (chests) OpenChests();
        if (party) field?.mapHandle?.TryCast<FieldController>()?.ChangeAssetOfPlayer(false);
        if (ended) FollowToNewWorld(field);
        if (changes.Count > 0) lastSent = "got " + string.Join(" ", changes.Take(12).Select(e => $"{e.Cat}:{e.Idx}={e.Val}"));
    }

    /// Takes over a line-up when somebody new has joined. When people only left, everyone keeps the rest of their own party
    /// and the free places go to the others in the line-up. Someone leading several parties at once keeps those,
    /// as long as the one they control has anybody left in it.
    static bool Regroup(int[] lineup, bool joined, bool always) {
        var user = UserDataManager.Instance();
        int active = user.CorpsSlotIndex;
        var parties = Enumerable.Range(0, 3).Select(slot => InSlot(user, slot)).ToArray();
        var theirs = (lineup ?? Array.Empty<int>()).Where(v => Here(v / 10)).ToList();
        if (Flag(SwitchParties) && !always && parties[active].Count > 0 && parties.Count(p => p.Count > 0) > 1) {
            for (int slot = 0; slot < 3; slot++) Put(slot, parties[slot]);
            return true;
        }
        var mine = parties[active];
        if (always || joined && theirs.Count > 0 || mine.Count == 0) mine = theirs;
        else mine.AddRange(theirs.Where(v => mine.All(m => m / 10 != v / 10)).Take(4 - mine.Count).ToList());
        if (mine.Count == 0) return true;
        PutParty(mine);
        return true;
    }

    static bool Here(int id) => id != 0 && Owned().Any(c => c.Id == id && c.IsEnableCorps);
    /// Who is in one of the game's three parties, as character * 10 + row.
    static List<int> InSlot(UserDataManager user, int slot) => user.corpsSlots.TryGetValue(slot, out var l)
        ? l.ToArray().Where(c => Here(c.CharacterId)).Select(c => c.CharacterId * 10 + (int)c.Id).ToList() : new();
    static void Put(int slot, List<int> who) {
        for (int at = 0; at < 4; at++) {
            int v = at < who.Count ? who[at] : 0;
            CorpsClient.Instance().SetSlot((UserDataManager.CorpsSlot)slot, at, v / 10, v % 10 == (int)CorpsId.Back ? CorpsId.Back : CorpsId.Front);
        }
    }

    /// Makes this the only party.
    internal static void PutParty(List<int> who) {
        for (int slot = 0; slot < 3; slot++) Put(slot, slot == 0 ? who : new());
        if (UserDataManager.Instance().CorpsSlotIndex != 0) CorpsClient.Instance().SwitchSlot(UserDataManager.CorpsSlot.Slot1);
        // Switching to a party with nobody in it leaves the screen black for good.
        foreach (int f in new[] { SwitchParties, MoogleDefense }) SetBit(DataStorage.Instance.scenario, new Entry(Scenario, f, 0));
    }

    static void Park(int id, int where, FieldController map) {
        foreach (var t in UserDataManager.Instance().OwnedTransportationList) {
            if (t.Id != id || t.Enable && t.MapId is OldWorld or NewWorld) continue;
            t.MapId = where >> 20;
            t.Position = new Vector3(where >> 10 & 1023, where & 1023, 349);
            t.SetDataStorageFlag(true);
            map?.TransportationDownloadData(false); // the running map keeps its own copy, and would put that back later
        }
    }

    /// The old world is gone, so nobody can stay there. Everyone wakes up where that part of the story starts.
    void FollowToNewWorld(FieldPlayerController field) {
        // An airship would otherwise come along, right into the house.
        if (riding) Last.Interpreter.Instructions.SystemCall.Current.GetOffTransportationBackground(Integrator.Instance.mainCore.Cast<MainCore>());
        var to = new LoadData();
        to.NextMapData(SolitaryHut, 1, ViewType.Normal);
        field.eventHandle.EventGotoMap(to, false, false);
        Say("The world has changed. You wake up on a lonely island");
    }

    static void SetBit(DataStorage.Flags f, Entry e) {
        int w = e.Idx / 32;
        if (e.Idx < 0 || w >= f.bits.Length) return;
        uint bit = 1u << (e.Idx % 32);
        f.bits[w] = e.Val != 0 ? f.bits[w] | bit : f.bits[w] & ~bit;
    }

    bool SetMember(int id, int val) {
        var client = new OwnedCharacterClient();
        if (!Owned().Any(c => c.Id == id)) {
            if (val == 0 || !characters.TryGetValue(id, out var json)) return false;
            client.AddFromJson(Encoding.UTF8.GetString(json), false, false);
            new OwnedItemClient().FiexedEquipCount();
        }
        if (val != 0) client.SetEnableCorps(id, val == 2);
        return true;
    }

    /// Chests already on screen don't look at their flag again by themselves.
    static void OpenChests() {
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<FieldTresureBox>())) {
            var box = o.TryCast<FieldTresureBox>();
            if (box?.tresureBoxProperty != null && !box.isOpen && IsTaken(box)) box.Open();
        }
    }

    internal static bool IsTaken(FieldTresureBox box) => DataStorage.Instance.Get(DataStorage.Category.kTreasureFlag1, box.tresureBoxProperty.FlagId) != 0;
}
