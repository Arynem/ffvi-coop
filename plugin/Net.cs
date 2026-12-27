using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace FfviCoop;

// Mirrors src/protocol.rs.
enum Kind : byte {
    Hello = 1, State = 2, Chat = 3, Ping = 4, Want = 5, SeedDone = 6, Set = 7, Add = 8, Blob = 9, Reset = 10, Send = 11,
    Welcome = 128, Joined = 129, Left = 130, PeerState = 131, PeerChat = 132, Pong = 133,
    Seed = 134, SnapshotEnd = 135, HostLoaded = 136, Got = 137, Rejected = 255,
}

record struct Entry(byte Cat, int Idx, int Val);

class PeerState { public int Map; public float X, Y, Z; public bool Flip; public string Sprite = ""; }

class Msg {
    public Kind Kind;
    public byte Id, Cat;
    public int Idx;
    public string Text = "";
    public PeerState State;
    public Entry[] Entries;
    public byte[] Data;
}

/// Keeps one connection to the server alive. No game calls happen on its threads.
class Net {
    const byte Version = 5;
    const int MaxEntries = 1000, MaxBody = 60000;
    readonly string host, room, password, name;
    readonly int port;
    readonly ConcurrentQueue<(int session, Msg msg)> inbox = new();
    volatile BlockingCollection<byte[]> outbox;
    volatile int session;
    volatile string status = "connecting";
    int seen;

    public string Status => status;

    public Net(string server, string room, string password, string name) {
        int colon = server.LastIndexOf(':');
        if (colon > 0 && int.TryParse(server[(colon + 1)..], out var p)) { host = server[..colon]; port = p; }
        else { host = server; port = 7994; }
        this.room = room; this.password = password; this.name = name;
        new Thread(Run) { IsBackground = true, Name = "ffvi-coop net" }.Start();
    }

    /// Next message. reset is true once whenever the connection was replaced or lost.
    public bool Poll(out Msg msg, out bool reset) {
        msg = null;
        reset = seen != session;
        if (reset) { seen = session; return true; }
        while (inbox.TryDequeue(out var e))
            if (e.session == seen) { msg = e.msg; return true; }
        return false;
    }

    void Run() {
        while (true) {
            bool rejected = false;
            try {
                using var tcp = new TcpClient { NoDelay = true, SendTimeout = 15000, ReceiveTimeout = 15000 };
                if (!tcp.ConnectAsync(host, port).Wait(5000)) throw new IOException("timed out");
                using var stream = tcp.GetStream();
                using var queue = new BlockingCollection<byte[]>(2000);
                queue.Add(Frame(Kind.Hello, w => { w.Write(Version); Str(w, room); Str(w, password); Str(w, name); }));
                var writer = new Thread(() => {
                    try {
                        // The answers to regular pings stop us timing out while everyone else is quiet,
                        // so they are needed even when we have plenty to send ourselves.
                        var ping = Frame(Kind.Ping, _ => { });
                        long pinged = Environment.TickCount64;
                        while (true) {
                            if (queue.TryTake(out var b, 4000)) stream.Write(b, 0, b.Length);
                            else if (queue.IsCompleted) return;
                            if (Environment.TickCount64 - pinged < 4000) continue;
                            pinged = Environment.TickCount64;
                            stream.Write(ping, 0, ping.Length);
                        }
                    } catch (Exception) { tcp.Close(); }
                }) { IsBackground = true };
                writer.Start();
                try {
                    var r = new BinaryReader(stream, Encoding.UTF8);
                    while (true) {
                        var m = Parse(r.ReadBytes(r.ReadUInt16()));
                        if (m.Kind == Kind.Rejected) { status = "refused: " + m.Text; rejected = true; break; }
                        if (m.Kind == Kind.Welcome) { session++; outbox = queue; status = "connected"; }
                        if (m.Kind != Kind.Pong) inbox.Enqueue((session, m));
                    }
                } finally {
                    outbox = null;
                    queue.CompleteAdding();
                    tcp.Close();
                    writer.Join(2000);
                }
            } catch (Exception e) {
                if (status == "connected") Plugin.Out.LogWarning("connection lost: " + (e.InnerException ?? e).Message);
                status = "offline: " + (e.InnerException ?? e).Message;
            }
            session++; // whatever we knew about other players is stale now
            Thread.Sleep(rejected ? 15000 : 3000);
        }
    }

    void Send(byte[] frame) {
        try { outbox?.TryAdd(frame); } catch (InvalidOperationException) { } // connection just closed
    }

    public void Send(Kind k) => Send(Frame(k, _ => { }));

    public void SendChat(string text) => Send(Frame(Kind.Chat, w => Str(w, text)));

    public void SendState(PeerState s) => Send(Frame(Kind.State, w => {
        w.Write(s.Map); w.Write(s.X); w.Write(s.Y); w.Write(s.Z); w.Write(s.Flip); Str(w, s.Sprite);
    }));

    public void SendEntries(Kind k, List<Entry> es) {
        for (int at = 0; at < es.Count; at += MaxEntries) {
            var part = es.GetRange(at, Math.Min(MaxEntries, es.Count - at));
            Send(Frame(k, w => {
                w.Write((ushort)part.Count);
                foreach (var e in part) { w.Write(e.Cat); w.Write(e.Idx); w.Write(e.Val); }
            }));
        }
    }

    public bool SendBlob(byte cat, int idx, byte[] data) {
        if (data.Length > MaxBody - 16) return false;
        Send(Frame(Kind.Blob, w => { w.Write(cat); w.Write(idx); w.Write((ushort)data.Length); w.Write(data); }));
        return true;
    }

    public void SendTo(byte to, byte[] data) => Send(Frame(Kind.Send, w => { w.Write(to); w.Write(data); }));

    static byte[] Frame(Kind k, Action<BinaryWriter> body) {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write((ushort)0);
        w.Write((byte)k);
        body(w);
        var b = ms.ToArray();
        BitConverter.TryWriteBytes(b, (ushort)(b.Length - 2));
        return b;
    }

    static void Str(BinaryWriter w, string s) {
        while (Encoding.UTF8.GetByteCount(s) > 255) s = s[..^1];
        var b = Encoding.UTF8.GetBytes(s);
        w.Write((byte)b.Length);
        w.Write(b);
    }

    static Msg Parse(byte[] body) {
        var r = new BinaryReader(new MemoryStream(body));
        string Str() => Encoding.UTF8.GetString(r.ReadBytes(r.ReadByte()));
        var m = new Msg { Kind = (Kind)r.ReadByte() };
        switch (m.Kind) {
            case Kind.Welcome: case Kind.Left: m.Id = r.ReadByte(); break;
            case Kind.Joined: case Kind.PeerChat: m.Id = r.ReadByte(); m.Text = Str(); break;
            case Kind.PeerState:
                m.Id = r.ReadByte();
                m.State = new PeerState { Map = r.ReadInt32(), X = r.ReadSingle(), Y = r.ReadSingle(), Z = r.ReadSingle(), Flip = r.ReadBoolean(), Sprite = Str() };
                break;
            case Kind.Got: m.Id = r.ReadByte(); m.Data = r.ReadBytes(body.Length - 2); break;
            case Kind.Rejected: m.Text = Str(); break;
            case Kind.Set: case Kind.Add:
                m.Entries = new Entry[r.ReadUInt16()];
                for (int i = 0; i < m.Entries.Length; i++) m.Entries[i] = new Entry(r.ReadByte(), r.ReadInt32(), r.ReadInt32());
                break;
            case Kind.Blob: m.Cat = r.ReadByte(); m.Idx = r.ReadInt32(); m.Data = r.ReadBytes(r.ReadUInt16()); break;
        }
        return m;
    }
}
