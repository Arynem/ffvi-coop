using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Last.Battle;
using Last.Data.Master;
using Last.Defaine;
using Last.Interpreter;
using Last.Management;
using Last.Map;
using Last.UI;
using UnityEngine;
using BattleState = Last.Battle.BattleController.BattleState;
using ResultType = Last.Battle.BattleEndJugment.ResultType;

namespace FfviCoop;

/// Battles together: everyone fights the same enemies, each with their own party. The host decides
/// whether that goes for bosses, and for ordinary battles nearby or anywhere.
///
/// Whoever runs into the enemies owns the fight. The others are put into the same battle, which runs
/// normally in each copy; only the enemies' HP is shared. The owner's numbers count: helpers report
/// what they did to an enemy and get back where it stands. Nobody loses while someone is standing.
class Bosses {
    public enum Mode : byte { Scaled = 0, Normal = 1, Apart = 2 }
    public enum Share : byte { Off = 0, Nearby = 1, Everything = 2 } // ordinary battles
    enum Role { None, Owner, Helper }
    enum Stage : byte { Loading, Fighting, Over }
    const byte Rules = FirstOp, Fight = FirstOp + 1, Help = FirstOp + 2, Aided = FirstOp + 3;
    public const byte FirstOp = 100; // smaller ones belong to Party and Roster
    const float Silence = 8;

    record struct Unit(int Uid, int Monster);
    record struct Hit(int Seq, Unit On, int Change);
    class Ally { public string Name = ""; public int Id, Standing, Size, Damage, Seq; public Stage Stage; public ResultType Result; public float Heard; public bool Counted; }
    class Snapshot { public byte Owner; public int Id, Party, Background, Ack; public bool Boss; public Stage Stage; public ResultType Result; public Dictionary<Unit, (int Cur, int Max)> Hp = new(); public float Heard; }

    readonly Net net;
    readonly Progress progress;
    readonly Party party;
    readonly Peers peers;
    readonly bool host;
    readonly Dictionary<byte, string> names = new();
    readonly Dictionary<byte, Ally> allies = new();
    readonly Dictionary<Unit, int> last = new(); // HP as of the previous frame, to notice this copy's own changes
    readonly List<Hit> hits = new();              // not yet confirmed by the owner
    Mode mode;
    Share share;
    Snapshot fight;
    Stage stage;
    ResultType result;
    byte me;
    int id, partyId, background, players, seq, damage, finished, size, firstSize, standing;
    float began, nextSend, endAt, toastUntil;
    bool changed, synced, orphan, boss;
    string toast;

    static Role role;
    static bool joining, hold, spoils = true;
    static float fallen = -100;
    static (int Party, int Background, bool Boss)? started;
    static BattleState state = BattleState.None;
    static float engaged = -100; // when the current battle was triggered
    static int beaten = -1;      // which loaded game ended in a game over

    /// From the moment any battle is triggered until it is over, or after a game over
    /// until something is loaded. A battle that never appears stops counting.
    public static bool InBattle => state is not (BattleState.None or BattleState.End) || Time.unscaledTime - engaged < 20 || beaten == Progress.Loads;

    public Bosses(Net n, Progress p, Party g, Peers near, Settings c) { self = this; net = n; progress = p; party = g; peers = near; host = c.Host; mode = c.Bosses; share = c.Battles; }

    static bool Playing => state == BattleState.Play && BattlePlugManager.Instance()?.IsBattle() == true;
    static BattleEndJugment Judge => BattlePlugManager.Instance().BattleEndJugment;
    static bool Fresh(float heard) => Time.unscaledTime - heard < Silence;
    static bool Down(BattleUnitData u) => u.BattleUnitDataInfo.Parameter.CurrentHP <= 0 || BattleUtility.IsNotFight(u);
    static Unit Key(BattleEnemyData u) => new(u.UniqueId, u.GetMonster().Id);
    string Name(byte who) => names.GetValueOrDefault(who, "Someone");

    public string Describe() => $"mode={mode} share={share} boss={boss} role={role} state={state} stage={stage} result={result} players={players} standing={standing}/{size} damage={damage} unconfirmed={hits.Count} hold={hold} orphan={orphan} allies="
        + string.Join(",", allies.Values.Select(a => $"{a.Name}:{a.Stage}:{a.Standing}/{a.Size}:{a.Damage}"));

    // ---- what the game tells us ----

    [HarmonyPatch(typeof(Last.Scene.Battle), nameof(Last.Scene.Battle.CreateBattleArugments))]
    static class Starting {
        static void Prefix(int monsterPartyId, int battleBackGroundAssetId, bool isBoss, int colosseumBetItemId) {
            engaged = Time.unscaledTime;
            state = BattleState.None;
            if (colosseumBetItemId <= 0) started = (monsterPartyId, battleBackGroundAssetId, isBoss || HasBoss(monsterPartyId));
        }
    }
    [HarmonyPatch(typeof(BattleController), nameof(BattleController.StateChange))]
    static class States {
        static void Postfix(BattleState battleState) {
            state = battleState;
            if (state == BattleState.LoseResult) beaten = Progress.Loads;
            if (state is BattleState.Init or BattleState.WinResult) beaten = -1; // the game offers to retry
            if (state is BattleState.None or BattleState.End) engaged = -100;
            // Some scripts switch the check for a win off and on again at their end. The game never resets that, so when such
            // a battle ends in another way, for example because someone else won it, no later battle could be won.
            if (state == BattleState.Init) BattlePlugManager.Instance()?.BattleEndJugment?.SetEnabled(true);
        }
    }
    [HarmonyPatch(typeof(BattleEndJugment), nameof(BattleEndJugment.Execute))]
    static class Verdict {
        static void Postfix(BattleEndJugment __instance) {
            if (__instance.resultType != ResultType.Lose || role == Role.None) return;
            fallen = Time.unscaledTime;
            if (hold) __instance.resultType = ResultType.None;
        }
    }
    // The scripts of the final battle and some others stop once this party has fallen. While others fight on they have to
    // keep going, or this copy would stay behind in a round that is long over.
    [HarmonyPatch(typeof(Last.Interpreter.Instructions.SystemCall.Current), nameof(Last.Interpreter.Instructions.SystemCall.Current.BattleFinishIsPlayersFault))]
    static class PartyFell {
        const DataStorage.Category ScriptLocal = (DataStorage.Category)11;
        static void Prefix(ref int __state) => __state = role != Role.None && hold ? DataStorage.Instance.Get(ScriptLocal, 0) : -1;
        static void Postfix(int __state) {
            if (__state != -1 && DataStorage.Instance.Get(ScriptLocal, 0) == -1) DataStorage.Instance.Set(ScriptLocal, 0, __state);
        }
    }
    // Between those rounds everyone who has fallen is swapped for somebody in reserve. With nobody left at all there would
    // be an empty party for the rest of the battle, so a party whose friends won the round gets up first.
    [HarmonyPatch(typeof(Last.Interpreter.Instructions.SystemCall.Current), nameof(Last.Interpreter.Instructions.SystemCall.Current.ChangePlayerParty))]
    static class NextRound { static void Prefix() { if (role != Role.None) GetUp(); } }
    // Items and gil are shared afterwards, so only the owner's copy may hand them out.
    [HarmonyPatch(typeof(BattleItemDropPlug), nameof(BattleItemDropPlug.SetLotMonster))]
    static class Drops { static bool Prefix() => spoils; }
    [HarmonyPatch(typeof(BattleItemDropPlug), nameof(BattleItemDropPlug.GetDropGils))]
    static class DropGil { static void Postfix(ref int __result) { if (!spoils) __result = 0; } }
    [HarmonyPatch(typeof(BattleAddExpPlug), nameof(BattleAddExpPlug.GetGil))]
    static class Gil { static void Postfix(ref int __result) { if (!spoils) __result = 0; } }

    // Enemies' scripts compare HP with fixed numbers, such as when to flee or change tactics. With more players
    // an enemy has more HP, so those numbers have to grow with it.
    [HarmonyPatch(typeof(Last.Interpreter.Instructions.BattleAI), nameof(Last.Interpreter.Instructions.BattleAI.IsCheckHp))]
    static class HpChecks {
        static void Prefix(BattleAICore bc, ref int __state) {
            __state = bc.op.iValues[0];
            int times = Times();
            if (times > 1) bc.op.iValues[0] = __state * times;
        }
        static void Postfix(BattleAICore bc, int __state, int __result) {
#if DEBUG_HOOKS
            string say = $"HPCHECK {__state} -> {bc.op.iValues[0]} next={__result} hp={string.Join(",", Playing ? Enemies().Select(u => u.BattleUnitDataInfo.Parameter.CurrentHP) : new int[0])}";
            if (say != said) Plugin.Out.LogInfo(said = say);
#endif
            bc.op.iValues[0] = __state;
        }
#if DEBUG_HOOKS
        static string said;
#endif
    }
    // Deathgaze remembers its HP from one fight to the next. What is saved has to make sense for any number of players.
    [HarmonyPatch(typeof(Last.Interpreter.Instructions.SystemCall.Current), nameof(Last.Interpreter.Instructions.SystemCall.Current.MemoryDeathgazeHP))]
    static class RememberHp {
        static void Prefix(ref Dictionary<Unit, int> __state) {
            int times = Times();
            if (times < 2) return;
            __state = new();
            foreach (var u in Enemies()) { var p = u.BattleUnitDataInfo.Parameter; __state[Key(u)] = p.CurrentHP; p.CurrentHP = (p.CurrentHP + times - 1) / times; }
        }
        static void Postfix(Dictionary<Unit, int> __state) {
            if (__state != null) foreach (var u in Enemies()) if (__state.TryGetValue(Key(u), out int hp)) u.BattleUnitDataInfo.Parameter.CurrentHP = hp;
        }
    }
    [HarmonyPatch(typeof(Last.Interpreter.Instructions.SystemCall.Current), nameof(Last.Interpreter.Instructions.SystemCall.Current.SetDeathgazeHP))]
    static class RecallHp {
        static void Postfix() {
            if (role == Role.None) return;
            int times = Times();
            foreach (var u in Enemies()) {
                var p = u.BattleUnitDataInfo.Parameter;
                if (times > 1) p.CurrentHP = Math.Min(p.CurrentHP * times, p.BaseMaxHp);
                if (self.last.ContainsKey(Key(u))) self.last[Key(u)] = p.CurrentHP; // nobody hit it
            }
        }
    }
    static Bosses self;

    /// How many times their usual HP the enemies have.
    static int Times() {
        if (role == Role.None || !Playing) return 1;
        int most = 1;
        foreach (var u in Enemies()) if (u.GetMonster().Hp > 0) most = Math.Max(most, u.BattleUnitDataInfo.Parameter.BaseMaxHp / u.GetMonster().Hp);
        return most;
    }

    // Battles nobody else can join. Terra's flashback, Kefka and the espers, and Kefka's duel in Thamasa play by
    // themselves, and the flashback would leave its yellow tint behind. Terra alone can't hurt Humbaba and has to
    // fall for the story to go on, which would never happen with others still standing.
    static readonly int[] Alone = { 486, 454, 392, 421 };

    static bool HasBoss(int partyId) {
        var all = MasterManager.Instance;
        var p = all.GetData<MonsterParty>(partyId);
        if (p == null) return false;
        return new[] { p.Monster1, p.Monster2, p.Monster3, p.Monster4, p.Monster5, p.Monster6, p.Monster7, p.Monster8, p.Monster9 }
            .Any(i => i > 0 && all.GetData<Monster>(i)?.IsBoss() == true);
    }

    // ---- messages ----

    public void Disconnected() {
        names.Clear();
        allies.Clear();
        if (role == Role.Helper) orphan = true;
        fight = null;
    }

    public void Handle(Msg m) {
        switch (m.Kind) {
            case Kind.Welcome: me = m.Id; break;
            case Kind.Joined: names[m.Id] = m.Text; if (host) SendRules(); break;
            case Kind.Left:
                names.Remove(m.Id);
                if (allies.Remove(m.Id, out var gone) && gone.Counted) Shrink();
                if (fight?.Owner == m.Id) LostOwner();
                break;
            case Kind.Got when m.Data.Length > 0 && m.Data[0] >= FirstOp: Read(m.Id, new BinaryReader(new MemoryStream(m.Data))); break;
        }
    }

#if DEBUG_HOOKS
    public void SetMode(Mode m, Share s) { mode = m; share = s; SendRules(); }
#endif

    void SendRules() => net.SendTo(255, new[] { Rules, (byte)mode, (byte)share, (byte)(Roster.Separate ? 1 : 0) });

    void Read(byte from, BinaryReader r) {
        float now = Time.unscaledTime;
        switch (r.ReadByte()) {
            case Rules: if (!host) { mode = (Mode)r.ReadByte(); share = (Share)r.ReadByte(); Roster.Separate = r.ReadBoolean(); } break;
            case Fight: {
                var f = new Snapshot { Owner = from, Id = r.ReadInt32(), Party = r.ReadInt32(), Background = r.ReadInt32(), Boss = r.ReadBoolean(), Stage = (Stage)r.ReadByte(), Result = (ResultType)r.ReadByte(), Heard = now };
                ReadAlly(from, f.Id, r, f.Stage, f.Result);
                for (int n = r.ReadByte(); n > 0; n--) { byte who = r.ReadByte(); int ack = r.ReadInt32(); if (who == me) f.Ack = ack; }
                for (int n = r.ReadByte(); n > 0; n--) f.Hp[new Unit(r.ReadInt32(), r.ReadInt32())] = (r.ReadInt32(), r.ReadInt32());
                if (role == Role.Helper ? f.Id != id : fight != null && fight.Id != f.Id && fight.Stage != Stage.Over && Fresh(fight.Heard)) return;
                fight = f;
                if (role == Role.Helper) hits.RemoveAll(h => h.Seq <= f.Ack);
                break;
            }
            case Help: {
                int of = r.ReadInt32();
                var s = (Stage)r.ReadByte();
                var a = ReadAlly(from, of, r, s, (ResultType)r.ReadByte());
                var got = new List<Hit>();
                for (int n = r.ReadByte(); n > 0; n--) got.Add(new Hit(r.ReadInt32(), new Unit(r.ReadInt32(), r.ReadInt32()), r.ReadInt32()));
                if (role == Role.Owner && of == id) Take(a, got);
                break;
            }
            case Aided: {
                int of = r.ReadInt32();
                var help = new Aid.Help(r.ReadBoolean(), r.ReadInt32(), r.ReadBoolean(), r.ReadInt32(), r.ReadInt32());
                if (role == Role.None || of != id || !Playing || Judge.resultType != ResultType.None) break;
                if (Aid.Receive(help, Ours().ToList(), Show) is string whom) { Say($"{Name(from)}'s {Aid.NameOf(help)} reaches {whom}"); changed = true; }
                break;
            }
        }
    }

    Ally ReadAlly(byte from, int of, BinaryReader r, Stage s, ResultType res) {
        if (!allies.TryGetValue(from, out var a) || a.Id != of) a = allies[from] = new Ally { Id = of };
        a.Name = Name(from); a.Standing = r.ReadByte(); a.Size = r.ReadByte(); a.Damage = r.ReadInt32(); a.Stage = s; a.Result = res; a.Heard = Time.unscaledTime;
        return a;
    }

    void Send() {
        if (Time.unscaledTime < nextSend && !(changed && Time.unscaledTime > nextSend - 0.85f)) return;
        nextSend = Time.unscaledTime + 1;
        changed = false;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        void Us() { w.Write((byte)standing); w.Write((byte)size); w.Write(damage); }
        if (role == Role.Owner) {
            w.Write(Fight); w.Write(id); w.Write(partyId); w.Write(background); w.Write(boss); w.Write((byte)stage); w.Write((byte)result);
            Us();
            w.Write((byte)allies.Count);
            foreach (var (who, a) in allies) { w.Write(who); w.Write(a.Id == id ? a.Seq : 0); }
            var units = Playing ? Enemies().ToList() : new();
            w.Write((byte)units.Count);
            foreach (var u in units) { var p = u.BattleUnitDataInfo.Parameter; var k = Key(u); w.Write(k.Uid); w.Write(k.Monster); w.Write(p.CurrentHP); w.Write(p.BaseMaxHp); }
        } else {
            w.Write(Help); w.Write(id); w.Write((byte)stage); w.Write((byte)result);
            Us();
            var some = hits.Take(200).ToList(); // the rest follows once these are confirmed
            w.Write((byte)some.Count);
            foreach (var h in some) { w.Write(h.Seq); w.Write(h.On.Uid); w.Write(h.On.Monster); w.Write(h.Change); }
        }
        net.SendTo(255, ms.ToArray());
    }

    /// Somebody in our party helped their own side.
    internal static void Offer(Aid.Help help) {
        if (role == Role.None || self.allies.Count == 0) return;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Aided); w.Write(self.id); w.Write(help.Item); w.Write(help.Id); w.Write(help.Wide); w.Write(help.Hp); w.Write(help.Mp);
        self.net.SendTo(255, ms.ToArray());
    }

    // ---- the fight ----

    static IEnumerable<BattleEnemyData> Enemies() {
        foreach (var u in BattlePlugManager.Instance().GetEnemyUnits()) if (u?.GetMonster() != null && u.BattleUnitDataInfo?.Parameter != null) yield return u;
    }
    static IEnumerable<BattlePlayerData> Ours() {
        foreach (var u in BattlePlugManager.Instance().GetPlayerUnits()) if (u?.BattleUnitDataInfo?.Parameter != null) yield return u;
    }

    public void Update(FieldController map, FieldPlayerController player) {
        float now = Time.unscaledTime;
        if (started is var (p, b, isBoss)) {
            started = null;
            if (joining) { joining = false; Begin(Role.Helper, fight.Id, fight.Party, fight.Background, fight.Boss); }
            else if (!Alone.Contains(p) && (isBoss ? mode != Mode.Apart : share != Share.Off) && names.Count > 0 && net.Status == "connected" && progress.On) {
                Begin(Role.Owner, new System.Random().Next(1, int.MaxValue), p, b, isBoss);
                if (isBoss) Say("Boss! The others are on their way");
            }
        }
        if (role == Role.None) { if (!Join(map, player, now)) Release(); return; }
        if (Playing) {
            Release();
            Count();
            if (stage == Stage.Loading) { stage = Stage.Fighting; changed = true; if (role == Role.Owner) CountPlayers(); }
            if (role == Role.Owner) Own(now); else HelpOut(now);
            Unblock(now);
            var r = Judge.resultType;
            if (r != ResultType.None && result == ResultType.None) { result = r; stage = Stage.Over; changed = true; Plugin.Out.LogInfo($"shared battle ends: {r}"); if (r == ResultType.Win) GetUp(); }
        } else if (stage != Stage.Loading ? state is BattleState.None or BattleState.End : now - began > 30) {
            Finish();
            return;
        }
        Send();
    }

    void Begin(Role as_, int fightId, int monsters, int bg, bool isBoss) {
        role = as_; id = fightId; partyId = monsters; background = bg; boss = isBoss;
        stage = Stage.Loading; result = ResultType.None;
        last.Clear(); hits.Clear();
        if (role == Role.Owner) { allies.Clear(); fight = null; }
        seq = damage = size = firstSize = standing = 0; players = 1;
        endAt = 0; began = Time.unscaledTime; nextSend = 0; fallen = -100; synced = orphan = false;
        hold = true; spoils = role == Role.Owner; state = BattleState.None;
        Plugin.Out.LogInfo($"shared {(boss ? "boss" : "ordinary")} battle {monsters} as {role}");
    }

    void Finish() {
        Release();
        if (stage != Stage.Over) { stage = Stage.Over; result = ResultType.Escape; }
        nextSend = 0;
        Send();
        finished = id;
        // An enemy that fell while talking never gets to put its text box away, and it would stay on the map.
        // The owner's story takes care of that by itself, and may already be saying something else.
        if (role == Role.Helper && Last.Message.MessageWindowManager.Instance is { } box && box.IsOpen()) box.Close();
        role = Role.None;
        hold = false; spoils = true;
        allies.Clear();
    }

    /// The controls we switched off so that the player's last step ends before the battle starts.
    internal static FieldPlayerController Held;
    Vector3 heldAt;
    float heldSince, stillSince;

    static void Release() {
        if (Held != null) Held.InputEnable = true;
        Held = null;
    }

    internal static bool InMenu => Roster.Open || MenuManager.instance is { } m && m != null && m.IsOpen || ShopUIManager.instance is { } s && s != null && s.IsOpen
        || GpsMenuUIManager.instance is { } g && g != null && g.IsOpen;

    /// True while a battle is about to start, so the player has to stand still.
    bool Join(FieldController map, FieldPlayerController player, float now) {
        if (fight == null || fight.Id == finished || fight.Stage == Stage.Over || !Fresh(fight.Heard) || party.Loading || !progress.On) { joining = false; return false; }
        if (joining) {
            if (now - began < 10) return true;
            joining = false; // the battle never started
            finished = fight.Id;
            return false;
        }
        // Someone who walks up to a fight that is still going on joins it then.
        if (!fight.Boss && share != Share.Everything && !peers.IsNear(fight.Owner)) return false;
        string what = fight.Boss ? "a boss" : "monsters";
        if (InMenu) { Say($"{Name(fight.Owner)} is fighting {what}. You join when you close the menu"); return false; }
        if (!progress.Free || map == null || player?.fieldPlayer == null) {
            if (Progress.Story) Say($"{Name(fight.Owner)} is fighting {what}. You join after this scene");
            else if (fight.Boss) Say($"{Name(fight.Owner)} is fighting {what}. You join as soon as you're free");
            return false;
        }
        var monsters = MasterManager.Instance.GetData<MonsterParty>(fight.Party);
        if (monsters == null) { finished = fight.Id; return false; }
        // A step that ends on a door would change the map underneath the battle, so let it end first.
        var at = player.fieldPlayer.transform.localPosition;
        if (Held == null) { Held = player; player.InputEnable = false; heldAt = at; heldSince = stillSince = now; }
        if (at != heldAt) { heldAt = at; stillSince = now; }
        if (now - stillSince < 0.25f && now - heldSince < 3) return true;
        joining = true;
        began = now;
        Say($"Joining {Name(fight.Owner)}'s fight against {what}");
        map.encountLot?.Shuffle(); // the usual steps before our own next random battle, as after any other
        map.Last_Map_IMapEncounter_ExcuteEncount(monsters, fight.Background);
        return true;
    }

    void Count() {
        int n = 0, up = 0;
        foreach (var u in Ours()) { n++; if (!Down(u)) up++; }
        if (Time.unscaledTime - fallen < 0.5f) up = 0; // the game also counts petrified parties and the like as beaten
        if (n != size || up != standing) changed = true;
        size = n; standing = up;
        if (firstSize == 0) firstSize = n;
    }

    /// Notices what this copy's own battle did to an enemy since the last frame.
    int Changed(Unit k, int hp) {
        int d = last.TryGetValue(k, out var was) ? hp - was : 0;
        last[k] = hp;
        if (d != 0) changed = true;
        if (d < 0) damage -= d;
        return d;
    }

    static void Show(BattleUnitData u, int change) {
        // Several hits can arrive at once, but the game's numbers have only four digits and fail beyond that.
        if (change != 0) BattleUtility.CreateDamageView(u, Math.Min(Math.Abs(change), 9999), change > 0, false);
    }

    // ---- owner ----

    // Somebody joins these fights once their owner hits the weakened enemy: Sabin against Vargas, Relm against Ultros.
    // The owner has to see that; after Vargas the story can't even go on without it.
    const int VargasFight = 436;
    static readonly Dictionary<int, int> Arrivals = new() { [VargasFight] = 260, [476] = 303 };
    bool Awaited => Arrivals.ContainsKey(partyId) && size > 0 && size <= firstSize;

    bool Tougher => boss && mode == Mode.Scaled;

    void CountPlayers() {
        foreach (var a in allies.Values) a.Counted = a.Id == id && Fresh(a.Heard);
        players = 1 + allies.Values.Count(a => a.Counted);
        Plugin.Out.LogInfo($"{players} players in this battle");
    }

    void Own(float now) {
        foreach (var u in Enemies()) {
            var p = u.BattleUnitDataInfo.Parameter;
            var k = Key(u);
            if (Tougher && players > 1 && !last.ContainsKey(k)) { p.BaseMaxHp *= players; p.CurrentHP *= players; }
            Changed(k, p.CurrentHP);
        }
        foreach (var a in allies.Values.Where(a => a.Counted && !Fresh(a.Heard)).ToList()) { a.Counted = false; Shrink(); }
        // A script can end the fight in someone else's copy only, for example after the right Blitz.
        var other = allies.Values.FirstOrDefault(a => a.Id == id && a.Result is ResultType.Win or ResultType.Forced or ResultType.ForcedOnSave);
        hold = other != null || allies.Values.Any(a => a.Id == id && a.Stage != Stage.Over && Fresh(a.Heard) && (a.Standing > 0 || a.Stage == Stage.Loading));
        if (other != null && !(Awaited && partyId == VargasFight)) End(other.Result, now, Awaited && standing > 0 ? 60 : standing == 0 ? 1 : 4);
    }

    void Take(Ally a, List<Hit> got) {
        var total = new Dictionary<Unit, int>();
        foreach (var h in got.Where(h => h.Seq > a.Seq)) {
            a.Seq = h.Seq;
            changed = true;
            total[h.On] = total.GetValueOrDefault(h.On) + h.Change;
        }
        if (total.Count == 0 || !Playing) return;
        foreach (var u in Enemies()) {
            var p = u.BattleUnitDataInfo.Parameter;
            var k = Key(u);
            if (!total.TryGetValue(k, out int change) || p.CurrentHP <= 0) continue;
            Changed(k, p.CurrentHP);
            int least = Awaited && k.Monster == Arrivals[partyId] ? Math.Min(p.CurrentHP, p.BaseMaxHp / (Tougher ? players : 2)) : 0;
            last[k] = p.CurrentHP = Math.Clamp(p.CurrentHP + change, least, p.BaseMaxHp); // the game notices 0 by itself
            Show(u, change);
        }
    }

    /// One player fewer: the boss gives up their share of its HP.
    void Shrink() {
        if (role != Role.Owner || players < 2) return;
        players--;
        if (!Tougher || !Playing) return;
        foreach (var u in Enemies()) {
            var p = u.BattleUnitDataInfo.Parameter;
            var k = Key(u);
            if (p.CurrentHP <= 0 || !last.ContainsKey(k)) continue;
            p.BaseMaxHp = p.BaseMaxHp / (players + 1) * players;
            last[k] = p.CurrentHP = Math.Max(1, (int)((long)p.CurrentHP * players / (players + 1)));
        }
        changed = true;
    }

    // ---- helper ----

    void LostOwner(string why = "left") {
        fight = null;
        if (role != Role.Helper || orphan || stage == Stage.Over) return;
        orphan = spoils = true;
        Say($"The player you were helping {why}. The fight is yours now");
    }

    void HelpOut(float now) {
        if (fight != null && !Fresh(fight.Heard)) LostOwner();
        // Running from monsters is a personal choice, so the others may carry on.
        if (fight is { Boss: false, Stage: Stage.Over, Result: ResultType.Escape }) LostOwner("ran away");
        bool sync = fight is { Stage: not Stage.Loading } && fight.Hp.Count > 0;
        foreach (var u in Enemies()) {
            var p = u.BattleUnitDataInfo.Parameter;
            var k = Key(u);
            int d = Changed(k, p.CurrentHP);
            if (orphan) continue;
            if (d != 0) hits.Add(new Hit(++seq, k, d));
            if (!sync || !fight.Hp.TryGetValue(k, out var there)) continue;
            if (p.BaseMaxHp != there.Max) p.BaseMaxHp = there.Max;
            int want = Math.Clamp(there.Cur + hits.Where(h => h.On == k).Sum(h => h.Change), 0, there.Max);
            if (want == p.CurrentHP || p.CurrentHP <= 0) continue;
            int by = want - p.CurrentHP;
            last[k] = p.CurrentHP = want;
            if (synced) Show(u, by);
        }
        if (sync) synced = true;
        if (orphan) { if (standing == 0) End(ResultType.Lose, now, 2); }
        else if (fight?.Stage == Stage.Over) End(fight.Result, now, 2);
    }

    /// Ends this copy's battle the way it ended elsewhere, unless it gets there by itself first.
    void End(ResultType how, float now, float patience) {
        if (Judge.resultType != ResultType.None) return;
        if (endAt == 0) { endAt = now + patience; return; }
        if (now < endAt) return;
        if (how == ResultType.Win && Enemies().Any(u => u.BattleUnitDataInfo.Parameter.CurrentHP > 0)) {
            // Beating them properly is what earns the experience.
            foreach (var u in Enemies()) { var p = u.BattleUnitDataInfo.Parameter; if (p.CurrentHP > 0) last[Key(u)] = p.CurrentHP = 0; }
            endAt = now + 3;
            return;
        }
        if (role == Role.Helper && how is not (ResultType.Win or ResultType.Forced or ResultType.ForcedOnSave)) {
            // Only the owner faces a game over. Helpers go back to where they were.
            GetUp();
            how = ResultType.Escape;
        }
        hold = false;
        Judge.resultType = how;
        endAt = now + 5;
    }

    /// When someone else's hit fells the last enemy just as our attack on it begins, that attack fizzles but stays
    /// marked as under way, and more may follow it. Scripts such as the final battle's wait until nobody has anything
    /// left to do, which could be forever.
    void Unblock(float now) {
        var acts = BattlePlugManager.Instance().BattleActExection;
        bool pointless = Judge.resultType == ResultType.None && !acts.IsEmptyActStack() && acts.BattleActDataStackInterrupt.Count == 0
            && acts.InStagingBattleActData?.AttackUnitData?.TryCast<BattleEnemyData>() == null // a last attack before it is gone
            && Enemies().All(u => u.BattleUnitDataInfo.Parameter.CurrentHP <= 0 && BattleUtility.IsNotFight(u));
        if (!pointless) { blocked = 0; return; }
        if (blocked == 0) blocked = now;
        if (now - blocked < 2 || acts.nowState != BattleActExection.ActState.None) return;
        blocked = 0;
        acts.ClearPlyerAct();
        acts.ClearEnemyAct();
        acts.inStagingBattleActData = null;
        Plugin.Out.LogInfo("dropped attacks that had nobody left to hit");
    }
    float blocked;

    /// A party that fell while others fought on can't walk around with nobody standing.
    static void GetUp() {
        if (Ours().Any(u => !Down(u))) return;
        var conditions = BattlePlugManager.Instance().BattleConditionController;
        foreach (var u in Ours()) {
            conditions.InterruptRemoveCondition(u, ConditionType.UnableFight);
            u.BattleUnitDataInfo.Parameter.CurrentHP = 1;
        }
    }

    // ---- on screen ----

    void Say(string s) { if (toast != s) Plugin.Out.LogInfo(s); toast = s; toastUntil = Time.unscaledTime + 4; }
    public string Toast => Time.unscaledTime < toastUntil ? toast : null;

    public void OnGUI(Peers draw) {
        if (role == Role.None || !Playing) return;
        float y = 6;
        void Line(string s) { draw.Label(new Rect(8, y, Screen.width, 28), s, TextAnchor.MiddleLeft); y += 34; }
        if (toast != null && Time.unscaledTime < toastUntil) Line(toast);
        foreach (var a in allies.Values.Where(a => a.Id == id))
            Line(a.Stage == Stage.Loading ? $"{a.Name}: on the way" : a.Stage == Stage.Over ? $"{a.Name}: done" : a.Standing == 0 ? $"{a.Name}: down, {a.Damage:N0} damage" : $"{a.Name}: {a.Standing}/{a.Size} standing, {a.Damage:N0} damage");
        if (standing == 0 && size > 0 && stage == Stage.Fighting && hold) Line("You are down, the others fight on");
    }
}
