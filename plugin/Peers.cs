using System.Collections.Generic;
using System.Linq;
using Last.Entity.Field;
using UnityEngine;

namespace FfviCoop;

/// Sends where our character is and draws everyone else on the same map.
class Peers {
    class Peer {
        public string Name = "";
        public PeerState State;
        public GameObject Go;
        public SpriteRenderer Rend;
        public Vector3 Pos;
        public string Shown;
        public bool Exact;
    }

    const float SendInterval = 1f / 15, Snap = 64f, WorldSize = 4096f, Near = 240f;
    readonly Dictionary<byte, Peer> peers = new();
    readonly Dictionary<string, Sprite> sprites = new();
    PeerState last;
    float nextSend, nextIndex;
    int indexedMap = -1;
    bool wraps;
    GUIStyle style;
    Material material;
    SpriteRenderer self;

    public int Count => peers.Count;
    public IEnumerable<string> Describe() => peers.Select(p =>
        $"peer {p.Key} name={p.Value.Name} map={p.Value.State?.Map} sprite={p.Value.State?.Sprite} drawn={p.Value.Go != null && p.Value.Go.activeInHierarchy} exact={p.Value.Exact} pos={p.Value.Pos}");

    public void Clear() {
        foreach (var p in peers.Values) Hide(p);
        peers.Clear();
        last = null;
    }

    public void Handle(Msg m) {
        switch (m.Kind) {
            case Kind.Joined: Get(m.Id).Name = m.Text; break;
            case Kind.PeerState: Get(m.Id).State = m.State; break;
            case Kind.Left: if (peers.Remove(m.Id, out var p)) Hide(p); break;
        }
    }

    public string NameOf(byte id) => peers.TryGetValue(id, out var p) && p.Name != "" ? p.Name : "Someone";

    Peer Get(byte id) => peers.TryGetValue(id, out var p) ? p : peers[id] = new Peer();

    /// Within about one screen of us, on the same map.
    public bool IsNear(byte id) {
        if (self == null || last == null || !peers.TryGetValue(id, out var p) || p.State == null || p.State.Map != last.Map) return false;
        float x = Mathf.Abs(p.State.X - last.X), y = Mathf.Abs(p.State.Y - last.Y);
        if (wraps) { x = Mathf.Min(x, WorldSize - x); y = Mathf.Min(y, WorldSize - y); }
        return x < Near && y < Near;
    }

    static void Hide(Peer p) {
        if (p.Go != null) Object.Destroy(p.Go);
        p.Go = null; p.Rend = null; p.Shown = null;
    }

    public void Update(Net net, FieldPlayer me, int map, bool overworld) {
        var mine = me != null && me.gameObject.activeInHierarchy ? me.SpriteRenderer : null;
        self = mine;
        wraps = overworld;
        var parent = mine != null ? me.transform.parent : null;
        if (mine == null || parent == null) {
            foreach (var p in peers.Values) Hide(p);
            return;
        }
        Send(net, me, mine, map);
        foreach (var p in peers.Values) {
            if (p.State == null || p.State.Map != map) { Hide(p); continue; }
            Draw(p, me, mine, map, overworld);
        }
    }

    void Send(Net net, FieldPlayer me, SpriteRenderer mine, int map) {
        if (Time.unscaledTime < nextSend) return;
        var pos = me.transform.localPosition;
        var s = new PeerState {
            Map = map, X = pos.x, Y = pos.y, Z = pos.z, Flip = mine.flipX,
            Sprite = Key(mine.sprite),
        };
        if (last != null && last.Map == s.Map && last.X == s.X && last.Y == s.Y && last.Z == s.Z && last.Flip == s.Flip && last.Sprite == s.Sprite) return;
        nextSend = Time.unscaledTime + SendInterval;
        last = s;
        net.SendState(s);
    }

    void Draw(Peer p, FieldPlayer me, SpriteRenderer mine, int map, bool overworld) {
        var target = new Vector3(p.State.X, p.State.Y, p.State.Z);
        var parent = me.transform.parent;
        if (p.Go == null) {
            p.Go = new GameObject("FfviCoopPeer");
            p.Rend = p.Go.AddComponent<SpriteRenderer>();
            // The game's own character shader clips by the position of the character it was made for.
            if (material == null) {
                var plain = Shader.Find("Sprites/Default");
                if (plain != null) material = new Material(plain) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (material != null) p.Rend.sharedMaterial = material;
            p.Pos = target;
        }
        var t = p.Go.transform;
        if (t.parent != parent) t.SetParent(parent, false);
        // Glide between updates, but jump on teleports.
        p.Pos = (target - p.Pos).sqrMagnitude > Snap * Snap ? target : Vector3.Lerp(p.Pos, target, 1 - System.MathF.Exp(-18 * Time.unscaledDeltaTime));
        // Place them relative to us, since only the game knows where our own picture belongs.
        var away = p.Pos - me.transform.localPosition;
        var here = mine.transform.position;
        if (overworld) {
            // The world map is a tilted plane: map x,y become scene x,z, and our own picture
            // always sits 16 map units in front of the plane's origin, which gives the scale.
            if (away.x > WorldSize / 2) away.x -= WorldSize; else if (away.x < -WorldSize / 2) away.x += WorldSize;
            if (away.y > WorldSize / 2) away.y -= WorldSize; else if (away.y < -WorldSize / 2) away.y += WorldSize;
            float scale = -here.z / 16;
            t.position = new Vector3(here.x + away.x * scale, here.y, here.z + away.y * scale);
        } else {
            t.position = here + parent.TransformVector(away);
        }
        t.rotation = mine.transform.rotation;
        var want = mine.transform.lossyScale;
        var have = parent.lossyScale;
        t.localScale = new Vector3(want.x / have.x, want.y / have.y, 1);
        p.Go.layer = mine.gameObject.layer;
        p.Rend.sortingLayerID = mine.sortingLayerID;
        p.Rend.sortingOrder = mine.sortingOrder;
        p.Rend.flipX = p.State.Flip;
        if (p.Shown == p.State.Sprite && p.Rend.sprite != null && p.Exact) return;
        var s = Find(p.State.Sprite, map);
        p.Exact = s != null;
        p.Rend.sprite = s != null ? s : mine.sprite; // their character isn't loaded here
        p.Shown = p.State.Sprite;
    }

    /// Every character has a "Default_01", so the sheet and the place on it identify a picture.
    static string Key(Sprite s) {
        if (s == null || s.texture == null) return "";
        var uv = UnityEngine.Sprites.DataUtility.GetOuterUV(s); // Sprite.rect is not the place on a packed sheet
        int w = s.texture.width, h = s.texture.height;
        return $"{s.texture.name}|{uv.x * w:f0},{uv.y * h:f0},{uv.z * w:f0},{uv.w * h:f0}";
    }

    Sprite Find(string name, int map) {
        if (sprites.TryGetValue(name, out var s) && s != null) return s;
        if (map == indexedMap && Time.unscaledTime < nextIndex) return null;
        indexedMap = map;
        nextIndex = Time.unscaledTime + 5; // scanning is slow, so don't repeat it every frame
        sprites.Clear();
        foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppInterop.Runtime.Il2CppType.Of<Sprite>())) {
            var x = o.TryCast<Sprite>();
            if (x != null && x.texture != null) sprites[Key(x)] = x;
        }
        return sprites.TryGetValue(name, out s) ? s : null;
    }

    public void OnGUI() {
        if (self == null) return;
        Camera cam = null;
        foreach (var p in peers.Values) {
            if (p.Go == null || !p.Go.activeInHierarchy) continue;
            if (cam == null) cam = CharacterCamera();
            if (cam == null) return;
            var b = p.Rend.bounds;
            var top = new Vector3(b.center.x, b.max.y, b.max.z);
            var at = cam.WorldToViewportPoint(top); // cameras may render at another resolution
            Label(new Rect(at.x * Screen.width - 150, (1 - at.y) * Screen.height - 34, 300, 32), p.Name, TextAnchor.MiddleCenter);
        }
    }

    /// The game stacks many cameras. The one showing characters has ours near its centre.
    Camera CharacterCamera() {
        Camera best = null;
        float closest = 1;
        foreach (var c in Camera.allCameras) {
            if ((c.cullingMask & (1 << self.gameObject.layer)) == 0) continue;
            var v = c.WorldToViewportPoint(self.bounds.center);
            float off = System.MathF.Max(System.MathF.Abs(v.x - 0.5f), System.MathF.Abs(v.y - 0.5f));
            if (v.z > 0 && off < closest) { best = c; closest = off; }
        }
        return best;
    }

    public void Label(Rect r, string text, TextAnchor anchor) {
        style ??= new GUIStyle { fontStyle = FontStyle.Bold, richText = false };
        style.fontSize = Mathf.Max(13, Screen.height / 45);
        style.alignment = anchor;
        style.normal.textColor = Color.black;
        GUI.Label(new Rect(r.x + 1, r.y + 1, r.width, r.height), text, style);
        style.normal.textColor = Color.white;
        GUI.Label(r, text, style);
    }
}
