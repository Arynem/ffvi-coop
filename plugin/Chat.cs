using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using Il2CppSystem.Input;
using UnityEngine;
using UnityEngine.InputSystem;

namespace FfviCoop;

/// Text messages between players. T starts one, Enter sends it, Escape drops it.
/// It works anywhere in the game, and nobody waits for it: the game goes on, but doesn't hear the writer's keys.
class Chat {
    const int Longest = 120, Kept = 30, Shown = 6;
    const float Stay = 12;

    readonly Net net;
    readonly Peers peers;
    readonly string name;
    readonly List<(float at, string text)> lines = new();
    readonly StringBuilder draft = new();
    readonly Il2CppSystem.Action<char> hear;
    Keyboard keyboard;
    bool writing;
    int since;        // frame it was opened in; the T itself is not part of the message
    float nextErase;
    GUIStyle box;

    /// The game must not react to keys that are meant for a message, nor to the one that ended it.
    internal static bool Quiet;
    public bool Writing => writing;

    public Chat(Net n, Peers p, string me) { net = n; peers = p; name = me; hear = (Action<char>)Hear; }

    public void Handle(Msg m) {
        if (m.Kind == Kind.PeerChat) Add(peers.NameOf(m.Id), m.Text);
    }

    void Add(string who, string text) {
        text = Clean(text);
        if (text == "") return;
        lines.Add((Time.unscaledTime, $"{who}: {text}"));
        if (lines.Count > Kept) lines.RemoveAt(0);
    }

    static string Clean(string s) => new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();

    void Hear(char c) {
        if (writing && Time.frameCount > since + 1 && !char.IsControl(c) && draft.Length < Longest) draft.Append(c);
    }

    /// allowed: nothing else of ours is waiting for keys.
    public void Update(bool allowed) {
        var k = Keyboard.current;
        if (k == null) { writing = Quiet = false; return; }
        if (keyboard == null || keyboard.Pointer != k.Pointer) {
            if (keyboard != null) keyboard.remove_onTextInput(hear);
            keyboard = k;
            k.add_onTextInput(hear);
        }
        if (!Application.isFocused) { Quiet = false; return; } // the keys go elsewhere, and the draft waits
        if (!writing) {
            if (Quiet && !k.anyKey.isPressed) Quiet = false;
            if (allowed && !Quiet && k.tKey.wasPressedThisFrame) { writing = Quiet = true; since = Time.frameCount; draft.Clear(); }
            return;
        }
        Quiet = true;
        if (k.escapeKey.wasPressedThisFrame) writing = false;
        else if (k.enterKey.wasPressedThisFrame || k.numpadEnterKey.wasPressedThisFrame) { writing = false; Say(draft.ToString()); }
        else if (k.backspaceKey.isPressed && draft.Length > 0 && (k.backspaceKey.wasPressedThisFrame || Time.unscaledTime >= nextErase)) {
            nextErase = Time.unscaledTime + (k.backspaceKey.wasPressedThisFrame ? 0.4f : 0.04f);
            draft.Length -= draft.Length > 1 && char.IsLowSurrogate(draft[^1]) ? 2 : 1;
        }
    }

    void Say(string text) {
        text = Clean(text);
        if (text == "") return;
        net.SendChat(text);
        Add(name, text);
    }

    public void OnGUI(Peers draw) {
        float now = Time.unscaledTime, h = Mathf.Max(18, Screen.height / 34f), w = Screen.width * 0.6f;
        // Letters are about half as wide as they are tall, and Japanese ones twice that.
        int fit = Math.Max(20, (int)(w / (Mathf.Max(13, Screen.height / 45) * 0.62f)));
        var show = lines.Where(l => writing || now - l.at < Stay).SelectMany(l => Wrap(l.text, fit)).ToList();
        if (show.Count > Shown) show.RemoveRange(0, show.Count - Shown);
        int old = show.Count;
        if (writing) {
            var mine = Wrap("Say: " + draft + (now % 1 < 0.6f ? "_" : " "), fit);
            show.AddRange(mine);
            show.Add("Enter: send     Esc: cancel");
        }
        if (show.Count == 0) return;
        // Above the battle menu, and low enough to leave the game's own text boxes alone.
        float bottom = Screen.height * (Bosses.InBattle ? 0.62f : 0.94f), y = bottom - show.Count * h;
        box ??= new GUIStyle { normal = { background = Texture2D.whiteTexture } };
        GUI.backgroundColor = new Color(0.02f, 0.03f, 0.12f, writing ? 0.85f : 0.55f);
        GUI.Label(new Rect(6, y - 4, w + 12, show.Count * h + 8), "", box);
        GUI.backgroundColor = Color.white;
        foreach (var line in show) { draw.Label(new Rect(12, y, w, h), line, TextAnchor.MiddleLeft); y += h; }
    }

    static int Width(char c) => c >= 0x2E80 ? 2 : 1;

    static List<string> Wrap(string s, int fit) {
        var all = new List<string>();
        while (true) {
            int n = 0, width = 0;
            while (n < s.Length && width + Width(s[n]) <= fit) width += Width(s[n++]);
            if (n == s.Length) { all.Add(s); return all; }
            int gap = s.LastIndexOf(' ', n, n);
            if (gap > fit / 2) n = gap;
            else if (char.IsLowSurrogate(s[n])) n--;
            all.Add(s[..n]);
            s = "   " + s[n..].TrimStart(' ');
        }
    }

    [HarmonyPatch]
    static class Ears {
        static readonly string[] Names = { "GetKey", "GetKeyDown", "GetKeyUp", "GetAnyKey", "AnyKey", "AnyKeyDown", "AnyKeyUp" };
        static IEnumerable<System.Reflection.MethodBase> TargetMethods() =>
            new[] { typeof(InputSystemManager), typeof(InputListener), typeof(Il2CppSystem.Input.KeyConfig.KeyConfig) }
                .SelectMany(t => AccessTools.GetDeclaredMethods(t)).Where(m => m.ReturnType == typeof(bool) && Names.Contains(m.Name));
        static bool Prefix(ref bool __result) { if (!Quiet && !Party.Deaf) return true; __result = false; return false; }
    }

    [HarmonyPatch(typeof(InputSystemManager), nameof(InputSystemManager.GetAxisValue))]
    static class Stick {
        static bool Prefix(ref float __result) { if (!Quiet && !Party.Deaf) return true; __result = 0; return false; }
    }

#if DEBUG_HOOKS
    public string Test(string[] a) {
        if (a.Length > 2 && a[1] == "say") Say(string.Join(" ", a.Skip(2)));
        return $"writing={writing} quiet={Quiet} draft=[{draft}] lines={string.Join(" | ", lines.Select(l => l.text))}";
    }
#endif
}
