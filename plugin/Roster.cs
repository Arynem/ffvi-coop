using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Last.Data.User;
using Last.Defaine.User;
using Last.Management;
using Last.Map;
using UnityEngine;

namespace FfviCoop;

/// Separate parties: every character walks with one player at a time, and those who walk with nobody are free to take.
///
/// The host keeps the list of who walks with whom. The others tell it when they want to change their own party, or when
/// the story or the game's own party screen has changed it, and everyone follows the list the host sends back.
/// While the story leaves fewer characters than there are players, whoever has none plays copies of the others'.
///
/// Whoever walks with a character also decides what it is like: level, equipment and spells go to everyone else.
class Roster {
    public const byte FirstOp = 50; // smaller ones belong to Party, those from Bosses.FirstOp on to Bosses
    const byte Claim = FirstOp, List = FirstOp + 1;
    const int Full = 4;

    /// The host's choice.
    public static bool Separate;

    readonly Net net;
    readonly Progress progress;
    readonly bool host;
    readonly Dictionary<byte, string> names = new();
    Dictionary<byte, List<int>> parties = new(); // as the host last sent it
    byte me;
    int asked, answered;        // numbers of our last claim and of the last one the host has dealt with
    float askedAt;
    bool leaving;               // the host loaded a save, so this game is over for us
    bool asking;                // about the party as it is now, and the answer hasn't been followed yet
    bool told;                  // the host knows our party
    HashSet<int> settled;       // the party we last agreed on; anything else means the game changed it
    int knownLoads = -1;
    float toastUntil;
    string toast;

    // host
    readonly SortedSet<byte> here = new();             // players whose party counts
    readonly Dictionary<byte, int> done = new();       // their last claim
    readonly HashSet<int> available = new();
    readonly Dictionary<int, byte> before = new();     // who a character was with when the story took it away
    readonly List<(byte from, int number, bool first, List<int> ids)> early = new(); // before we knew our own party
    bool changed;

    // what characters are like
    readonly Dictionary<int, string> known = new();    // as everyone knows them
    readonly Dictionary<int, string> arrived = new();  // not taken over yet
    int turn, sent, taken, passed;

    public Roster(Net n, Progress p, Settings c) { net = n; progress = p; host = c.Host; p.Shared = (id, text) => { known[id] = text; arrived.Remove(id); }; p.Characters = CatchUp; if (host) Separate = c.Separate; }

    public string Toast => Time.unscaledTime < toastUntil ? toast : null;
    void Say(string s) { if (toast != s) Plugin.Out.LogInfo(s); toast = s; toastUntil = Time.unscaledTime + 5; }
    public string Describe() => $"separate={Separate} told={told} asked={asked}/{answered} borrowing={Borrowing} settled={(settled == null ? "-" : string.Join(",", settled))} sent={sent} taken={taken} waiting={string.Join(",", arrived.Keys)} "
        + string.Join(" ", parties.Select(p => $"{Name(p.Key)}:[{string.Join(",", p.Value)}]")) + (host ? $" here={string.Join(",", here)} available={string.Join(",", available)}" : "");

    string Name(byte who) => who == me ? "you" : names.GetValueOrDefault(who, "someone");
    List<int> Of(byte who) => parties.TryGetValue(who, out var l) ? l : new();
    byte? With(int id) { foreach (var (who, l) in parties) if (l.Contains(id)) return who; return null; }

    /// Fewer characters than players: we play copies of theirs.
    bool Borrowing => told && Of(me).Count == 0;

    // ---- messages ----

    public void Disconnected() {
        names.Clear(); parties.Clear(); here.Clear(); done.Clear(); before.Clear(); arrived.Clear(); early.Clear();
        told = false;
        Close();
    }

    public void Handle(Msg m) {
        switch (m.Kind) {
            case Kind.Welcome: me = m.Id; break;
            case Kind.Joined: names[m.Id] = m.Text; if (host && Separate) changed = true; break;
            case Kind.Left:
                names.Remove(m.Id);
                if (host && here.Remove(m.Id)) { parties.Remove(m.Id); done.Remove(m.Id); foreach (var p in here) Fill(p, 1); changed = true; }
                break;
            case Kind.HostLoaded: parties.Clear(); arrived.Clear(); told = false; leaving = !host; break;
            case Kind.SnapshotEnd when knownLoads == Progress.Loads && settled != null:
                // Only the connection was gone, so our own party is ahead of what the others know about it.
                foreach (var id in settled) if (arrived.Remove(id, out var old)) known[id] = old;
                break;
            case Kind.Set when host: foreach (var e in m.Entries) if (e.Cat == Progress.Member) SetAvailable(e.Idx, e.Val == 2); break;
            case Kind.Blob when m.Cat == Progress.Character: arrived[m.Idx] = Encoding.UTF8.GetString(m.Data); break;
            case Kind.Got when m.Data.Length > 0 && m.Data[0] is Claim or List: Read(m.Id, new BinaryReader(new MemoryStream(m.Data))); break;
        }
    }

    void Read(byte from, BinaryReader r) {
        List<int> Ids() { var l = new List<int>(); for (int n = r.ReadByte(); n > 0; n--) l.Add(r.ReadInt32()); return l; }
        if (r.ReadByte() == Claim) {
            if (!host) return;
            int number = r.ReadInt32();
            bool first = r.ReadBoolean();
            if (told && knownLoads == Progress.Loads) Decide(from, number, first, Ids()); else early.Add((from, number, first, Ids()));
        } else if (!host) {
            var got = new Dictionary<byte, List<int>>();
            for (int n = r.ReadByte(); n > 0; n--) {
                byte who = r.ReadByte();
                int number = r.ReadInt32();
                if (who == me) answered = number;
                got[who] = Ids();
            }
            parties = got;
        }
    }

    void SendList() {
        changed = false;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(List);
        w.Write((byte)here.Count);
        foreach (var p in here) { w.Write(p); w.Write(done.GetValueOrDefault(p)); var l = Of(p); w.Write((byte)l.Count); l.ForEach(w.Write); }
        net.SendTo(255, ms.ToArray());
        Plugin.Out.LogInfo("parties: " + string.Join(" ", here.Select(p => $"{Name(p)}=[{string.Join(",", Of(p))}]")));
    }

    void Ask(List<int> ids) {
        foreach (var id in Of(me)) Send(id); // before anybody else can have them
        asked++;
        asking = true;
        askedAt = Time.unscaledTime;
        bool first = !told;
        told = true;
        if (host) { Decide(me, asked, first, ids); foreach (var c in early) Decide(c.from, c.number, c.first, c.ids); early.Clear(); return; }
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Claim); w.Write(asked); w.Write(first); w.Write((byte)ids.Count); ids.ForEach(w.Write);
        net.SendTo(255, ms.ToArray());
    }

    // ---- host ----

    /// Those who only ever fight in the defense of Terra. Mog himself is not one of them.
    static bool Moogle(int id) => id is >= 6 and <= 15;

    void Decide(byte from, int number, bool first, List<int> ids) {
        here.Add(from);
        done[from] = number;
        Plugin.Out.LogInfo($"{Name(from)} would walk with [{string.Join(",", ids)}]{(first ? " for a start" : "")}");
        var got = ids.Distinct().Where(c => available.Contains(c) && (With(c) ?? from) == from).Take(Full).ToList();
        if (first || got.Count > 0) parties[from] = got;
        // Newcomers who can't have the party they come with get a fair share, out of those who walk with nobody if possible.
        if (Of(from).Count == 0 || first && got.Count < ids.Count) Fill(from, first ? Math.Clamp(available.Count / here.Count, 1, Full) : 1);
        foreach (var p in here) Fill(p, 1);
        changed = true;
        if (from == me) answered = number;
    }

    void Fill(byte who, int target) {
        if (!parties.ContainsKey(who)) parties[who] = new();
        var mine = parties[who];
        while (mine.Count < target) {
            int free = available.Where(c => With(c) == null).OrderBy(c => c).FirstOrDefault();
            if (free == 0) {
                var most = here.Where(p => p != who).OrderByDescending(p => Of(p).Count).Select(p => Of(p)).FirstOrDefault();
                if (most == null || most.Count <= (mine.Count == 0 ? 1 : target)) return;
                free = most[^1];
                most.RemoveAt(most.Count - 1);
            }
            mine.Add(free);
        }
    }

    /// The story gave us somebody, or took them away.
    void SetAvailable(int id, bool on) {
        if (Moogle(id)) return;
        if (!(on ? available.Add(id) : available.Remove(id))) return;
        if (told) Plugin.Out.LogInfo($"{NameOf(id)} {(on ? "is there to play" : "has left")}");
        changed = true;
        if (!on) {
            if (With(id) is byte who) { before[id] = who; Of(who).Remove(id); }
            foreach (var p in here) Fill(p, 1);
        } else if (here.Count > 1 || before.ContainsKey(id)) {
            // Whoever has nobody comes first, then whoever had them before, then the smallest party.
            var to = here.Where(p => Of(p).Count < Full).OrderBy(p => Of(p).Count == 0 ? 0 : 1).ThenBy(p => before.TryGetValue(id, out var b) && b == p ? 0 : 1).ThenBy(p => Of(p).Count).ToList();
            if (to.Count > 0) { Fill(to[0], 0); Of(to[0]).Add(id); }
        }
    }

    // ---- everyone ----

    static IEnumerable<OwnedCharacterData> Owned() => Progress.Owned();
    static HashSet<int> Enabled() => Owned().Where(c => c.IsEnableCorps).Select(c => c.Id).ToHashSet();
    static List<Corps> Walking() {
        var user = UserDataManager.Instance();
        return user.corpsSlots.TryGetValue(user.CorpsSlotIndex, out var l) ? l.ToArray().Where(c => c.CharacterId != 0).ToList() : new();
    }
    static HashSet<int> InAnyParty() {
        var all = new HashSet<int>();
        foreach (var kv in UserDataManager.Instance().corpsSlots) foreach (var c in kv.Value) if (c.CharacterId != 0) all.Add(c.CharacterId);
        return all;
    }

    /// The story has this player lead several parties at once. They can have anyone in them until it is over.
    static bool Leading => Progress.LeadsSeveral;

    public void Update(FieldPlayerController field) {
        if (!Separate || !progress.On || !progress.Free) { if (open) Close(); return; }
        if (knownLoads != Progress.Loads) {
            knownLoads = Progress.Loads;
            told = leaving = false;
            settled = null;
            known.Clear();
            if (host) { parties.Clear(); here.Clear(); done.Clear(); before.Clear(); available.Clear(); arrived.Clear(); }
        }
        if (leaving) return;
        // Right after items were exchanged, so that everyone has what a character wears.
        if (passed == progress.Passes || progress.Behind) return;
        passed = progress.Passes;
        if (host) {
            var now = Enabled();
            foreach (var id in available.Where(c => !now.Contains(c)).ToList()) SetAvailable(id, false);
            foreach (var id in now) SetAvailable(id, true);
        }
        if (!Leading && !Progress.Riding) Follow(field);
        Compare();
        Compare();
        if (host && changed) SendList();
    }

    void Follow(FieldPlayerController field) {
        var enabled = Enabled();
        var everyone = Walking();
        var walking = everyone.Where(c => enabled.Contains(c.CharacterId)).ToList();
        var ids = walking.Select(c => c.CharacterId).ToList();
        if (everyone.Count == 0) return; // a save is still being taken over
        if (!told || !asking && settled != null && !settled.SetEquals(ids)) Ask(ids);
        if (asked != answered) {
            if (Time.unscaledTime - askedAt > 4) told = false; // lost with a connection
            return;
        }
        asking = false;
        var want = Of(me).Where(enabled.Contains).ToList();
        if (Of(me).Count == 0) want = parties.OrderBy(p => p.Key).SelectMany(p => p.Value).Concat(enabled.OrderBy(c => c)).Where(enabled.Contains).Distinct().Take(Full).ToList();
        if (want.Count == 0) return; // we'll hear about them in a moment
        if (settled == null) Say("Press LT, or P on the keyboard, to change your party");
        if (walking.Count == everyone.Count && want.ToHashSet().SetEquals(ids)) { settled = want.ToHashSet(); return; }
        // Keep everyone's place and row.
        var party = walking.Where(c => want.Contains(c.CharacterId)).Select(c => c.CharacterId * 10 + (int)c.Id).ToList();
        party.AddRange(want.Where(c => !ids.Contains(c)).Select(c => c * 10 + (int)CorpsId.Front));
        if (settled != null) {
            var lost = ids.Where(c => !want.Contains(c) && With(c) is byte w && w != me).ToList();
            if (lost.Count > 0) Say($"{NameOf(lost[0])} walks with {Name(With(lost[0]).Value)}");
        }
        foreach (int id in want) Take(id);
        Progress.PutParty(party);
        settled = want.ToHashSet();
        field.mapHandle?.TryCast<FieldController>()?.ChangeAssetOfPlayer(false);
    }

    // ---- what characters are like ----

    /// A few at a time, since writing one down takes a moment.
    void Compare() {
        var all = Owned().Where(c => c.IsEnableCorps || arrived.ContainsKey(c.Id)).Select(c => c.Id).ToList();
        if (all.Count == 0) return;
        int id = all[turn++ % all.Count];
        var with = With(id);
        bool copy = with != me && InAnyParty().Contains(id); // ours to play with until we part
        if (arrived.ContainsKey(id)) { if (!copy) Take(id); return; }
        if (copy) return;
        if (with == null || with == me) Send(id);
        else if (known.TryGetValue(id, out var was) && was != Text(id)) { arrived[id] = was; Take(id); }
    }

    static string Text(int id) => Owned().FirstOrDefault(c => c.Id == id)?.ToJSON();

    void Send(int id) {
        if (arrived.ContainsKey(id)) return; // ours is out of date
        var text = Text(id);
        if (text == null) return;
        bool news = known.TryGetValue(id, out var was) && was != text;
        known[id] = text;
        if (!news) return;
        sent++;
        if (!net.SendBlob(Progress.Character, id, Encoding.UTF8.GetBytes(text))) Plugin.Out.LogWarning($"{NameOf(id)} is too large to share");
    }

    void Take(int id) {
        if (!arrived.Remove(id, out var text)) return;
        var list = UserDataManager.Instance().OwnedCharacterList;
        int at = -1;
        for (int i = 0; i < list.Count; i++) if (list[i]?.Id == id) at = i;
        if (at < 0) { arrived[id] = text; return; } // it comes with the story
        if (text != Text(id)) {
            bool enabled = list[at].IsEnableCorps;
            var client = new OwnedCharacterClient();
            // The game only lets them wear what nobody else does, and that includes who they were until now.
            var old = list[at];
            list.RemoveAt(at);
            new OwnedItemClient().FiexedEquipCount();
            client.AddFromJson(text, false, false);
            var now = list.Count > 0 && list[list.Count - 1].Id == id ? list[list.Count - 1] : null;
            if (now != null) list.RemoveAt(list.Count - 1); else Plugin.Out.LogWarning($"could not take over {old.Name}");
            list.Insert(at, now ?? old);
            client.SetEnableCorps(id, enabled);
            new OwnedItemClient().FiexedEquipCount();
            taken++;
        }
        known[id] = Text(id);
    }

    void CatchUp() {
        if (!Separate) return;
        var ours = InAnyParty();
        foreach (var id in arrived.Keys.ToList()) if (With(id) == me || !ours.Contains(id)) Take(id);
    }

    static string NameOf(int id) => Owned().FirstOrDefault(c => c.Id == id)?.Name ?? "Somebody";

    // ---- the party screen ----

    internal static bool Open => open;
    static bool open;
    static FieldPlayerController held;
    internal static FieldPlayerController Held => held;
    int cursor, picked;
    string hint;
    GUIStyle box;

    static void Close() {
        if (held != null) held.InputEnable = true;
        held = null;
        open = false;
    }

    /// Up, down, choose, back, and the one that opens and closes this.
    [Flags] public enum Press { None = 0, Up = 1, Down = 2, Choose = 4, Back = 8, Toggle = 16 }

    public void Input(Press p, FieldPlayerController field) {
        if (p == 0 || !Separate) return;
        if (!open) {
            if ((p & Press.Toggle) == 0 || field == null || !told || !progress.Free || !progress.On || Bosses.Held != null) return;
            if (Leading) { Say("The story leads your parties for now"); return; }
            if (Progress.Riding) { Say("You can change your party once you're on foot"); return; }
            open = true;
            held = field;
            held.InputEnable = false;
            picked = 0;
            hint = null;
            return;
        }
        var list = Rows();
        if (list.Count == 0 || (p & Press.Toggle) != 0) { Close(); return; }
        cursor = Math.Clamp(cursor, 0, list.Count - 1);
        if ((p & Press.Up) != 0) { cursor = (cursor + list.Count - 1) % list.Count; hint = null; }
        if ((p & Press.Down) != 0) { cursor = (cursor + 1) % list.Count; hint = null; }
        if ((p & Press.Back) != 0) { if (picked != 0) { picked = 0; hint = null; } else Close(); }
        if ((p & Press.Choose) != 0 && asked == answered) Choose(list[cursor].Id);
    }

    static List<OwnedCharacterData> Rows() => Owned().Where(c => c.IsEnableCorps && !Moogle(c.Id)).ToList();

    void Choose(int id) {
        var mine = Of(me);
        var with = With(id);
        hint = null;
        if (with is byte who && who != me) { hint = $"{NameOf(id)} walks with {Name(who)}, who has to let them go first"; return; }
        if (picked == 0) {
            if (with == me && mine.Count > 1) Ask(mine.Where(c => c != id).ToList());
            else if (with == null && mine.Count < Full) Ask(mine.Append(id).ToList());
            else picked = id;
        } else if (picked == id) picked = 0;
        else if (With(picked) == me == (with == me)) hint = with == me ? "Choose somebody who is free" : "Choose somebody from your party";
        else {
            int go = with == me ? id : picked, come = with == me ? picked : id;
            picked = 0;
            Ask(mine.Select(c => c == go ? come : c).ToList());
        }
    }

    public void OnGUI(Peers draw) {
        if (!open) return;
        var list = Rows();
        cursor = Math.Clamp(cursor, 0, Math.Max(0, list.Count - 1));
        float h = Mathf.Max(20, Screen.height / 30f), w = Mathf.Min(Screen.width * 0.9f, h * 20), tall = h * (list.Count + 4.5f);
        float x = (Screen.width - w) / 2, y = Mathf.Max(4, (Screen.height - tall) / 2);
        // The game was built without most of Unity's drawing calls, but a label can have a background.
        box ??= new GUIStyle { normal = { background = Texture2D.whiteTexture } };
        GUI.backgroundColor = new Color(0.03f, 0.05f, 0.25f, 0.94f);
        GUI.Label(new Rect(x, y, w, tall), "", box);
        GUI.backgroundColor = Color.white;
        y += h * 0.4f;
        draw.Label(new Rect(x, y, w, h), "Who walks with whom", TextAnchor.MiddleCenter);
        y += h * 1.3f;
        for (int i = 0; i < list.Count; i++, y += h) {
            var c = list[i];
            var who = With(c.Id);
            if (i == cursor) draw.Label(new Rect(x + h * 0.6f, y, h, h), ">", TextAnchor.MiddleLeft);
            draw.Label(new Rect(x + h * 1.6f, y, w * 0.4f, h), c.Name, TextAnchor.MiddleLeft);
            draw.Label(new Rect(x + w * 0.42f, y, w * 0.2f, h), "Lv " + c.Parameter.ConfirmedLevel(), TextAnchor.MiddleLeft);
            draw.Label(new Rect(x + w * 0.6f, y, w * 0.38f, h), c.Id == picked ? "swap with..." : who == null ? "free" : who == me ? "with you" : "with " + Name(who.Value), TextAnchor.MiddleLeft);
        }
        y += h * 0.4f;
        string say = hint ?? (Borrowing ? "Not enough characters for everyone yet. You play copies" : picked == 0 ? $"Your party: {Of(me).Count} of {Full}" : With(picked) == me ? $"Who takes {NameOf(picked)}'s place?" : $"Who makes room for {NameOf(picked)}?");
        draw.Label(new Rect(x, y, w, h), say, TextAnchor.MiddleCenter);
        draw.Label(new Rect(x, y + h, w, h), "A or Enter: add, remove or swap     B or Backspace: close", TextAnchor.MiddleCenter);
    }

#if DEBUG_HOOKS
    public string Test(string[] a, FieldPlayerController field) {
        if (a.Length > 1 && a[1] == "press") Input((Press)int.Parse(a[2]), field);
        if (a.Length > 1 && a[1] == "ask") Ask(a.Skip(2).Select(int.Parse).ToList());
        if (a.Length > 1 && a[1] == "size") return string.Join(" ", Owned().Select(c => $"{c.Id}:{c.ToJSON().Length}"));
        return $"open={open} cursor={cursor} picked={picked} hint={hint} walking={string.Join(",", Walking().Select(c => c.CharacterId))} " + Describe();
    }
#endif
}
