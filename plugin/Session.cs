using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace FfviCoop;

/// The folder shared by the copies running on this computer. The launcher makes a "playerN" file when
/// it opens a window and removes it when the window closes; each copy writes only to its own.
/// "layout" says which monitor each player wants, "closeN" asks a window to close, and "readyN"
/// changes every second for as long as a copy is running.
class Session {
    readonly string dir;
    readonly int player;
    float next;

    /// Numbers of the players with a window, in order.
    public List<int> Players { get; private set; } = new();
    public int Index => Players.IndexOf(player);
    /// False while someone before us has yet to choose a controller.
    public bool MyTurn { get; private set; }

    /// Monitor numbers (0 = any) for each of Players.
    public int[] Wanted { get; private set; } = Array.Empty<int>();
    public bool Stacked { get; private set; }
    public bool Closing { get; private set; }

    public Session(string dir, int player) {
        this.dir = dir;
        this.player = player;
        Look();
        // The launcher can't rely on processes to tell when a window is gone: Proton's stay around
        // while any other copy is running. A thread keeps this going through long loading screens.
        new System.Threading.Thread(() => {
            for (long n = 1; !closed; n++) {
                try { File.WriteAllText(Beat, n.ToString()); } catch (IOException) { }
                System.Threading.Thread.Sleep(1000);
            }
        }) { IsBackground = true }.Start();
    }

    volatile bool closed;
    string Beat => Path.Combine(dir, "ready" + player);

    public void Closed() {
        closed = true;
        System.Threading.Thread.Sleep(20); // in case it is being written right now
        try { File.Delete(Beat); } catch (IOException) { }
    }

    public void Update() {
        if (Time.unscaledTime < next) return;
        next = Time.unscaledTime + 0.25f;
        Look();
    }

    void Look() {
        var found = new List<int>();
        foreach (var f in Directory.GetFiles(dir, "player*"))
            if (int.TryParse(Path.GetFileName(f)[6..], out int n)) found.Add(n);
        found.Sort();
        Players = found;
        Closing = File.Exists(Path.Combine(dir, "close" + player));
        var monitor = new Dictionary<int, int>();
        Stacked = false;
        foreach (var line in Slurp(Path.Combine(dir, "layout")).Split('\n')) {
            if (line == "stacked") Stacked = true;
            var w = line.Split(' ');
            if (w.Length == 2 && int.TryParse(w[0], out int n) && int.TryParse(w[1], out int m)) monitor[n] = m;
        }
        Wanted = found.ConvertAll(n => monitor.GetValueOrDefault(n)).ToArray();
        MyTurn = found.TrueForAll(n => n >= player || Read(n) != "new");
    }

    string Name(int n) => Path.Combine(dir, "player" + n);
    static string Slurp(string f) {
        try {
            using var r = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return r.ReadToEnd();
        } catch (IOException) { return ""; }
    }
    string Read(int n) => Slurp(Name(n));

    public IEnumerable<string> Others() {
        foreach (var n in Players) if (n != player) yield return Read(n);
    }

    public void Report(string what) {
        try {
            using var w = new StreamWriter(new FileStream(Name(player), FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
            w.Write(what);
        } catch (IOException e) { Plugin.Out.LogWarning("could not tell the other windows about this controller: " + e.Message); }
    }
}
