//! Wire format: u16 LE body length, then body = u8 kind + payload.
//! Integers and floats are little-endian; strings are u8 length + UTF-8.
//! This matches C#'s BinaryReader/BinaryWriter primitives on the plugin side.
use std::io::{self, Read, Write};

pub const VERSION: u8 = 2;
pub const MAX_BODY: usize = 60_000;
pub const MAX_ENTRIES: usize = 1000;
pub const ALL: u8 = 255;

#[derive(Clone, Debug, PartialEq)]
pub struct State {
    pub map: i32,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub flip: bool,
    pub sprite: String,
}

/// One piece of shared progress. The server does not know what categories mean.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Entry {
    pub cat: u8,
    pub idx: i32,
    pub val: i32,
}

/// Progress messages use the same layout in both directions.
#[derive(Clone, Debug, PartialEq)]
pub enum Progress {
    /// Last write wins.
    Set(Vec<Entry>),
    /// Adds to a counter, so simultaneous changes merge.
    Add(Vec<Entry>),
    Blob { cat: u8, idx: i32, data: Vec<u8> },
}

#[derive(Clone, Debug, PartialEq)]
pub enum Msg {
    // client -> server
    Hello { version: u8, room: String, password: String, name: String },
    State(State),
    Chat(String),
    Ping,
    /// Ready to share progress (sent again after loading a save).
    Want,
    /// The upload requested by `Seed` is complete.
    SeedDone,
    Progress(Progress),
    /// The host loaded a save: forget the room's progress and take theirs.
    Reset,
    /// Passed on untouched to one player, or to everyone else if `to` is `ALL`.
    Send { to: u8, data: Vec<u8> },
    // server -> client
    Welcome { id: u8 },
    Joined { id: u8, name: String },
    Left { id: u8 },
    PeerState { id: u8, state: State },
    PeerChat { id: u8, text: String },
    Pong,
    /// The room has no progress yet: upload yours, then send `SeedDone`.
    Seed,
    SnapshotEnd,
    /// Sent to everyone else after a `Reset`.
    HostLoaded,
    Got { from: u8, data: Vec<u8> },
    Rejected(String),
}

fn bad(why: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, why)
}

fn put_str(b: &mut Vec<u8>, s: &str) {
    // Truncate on a char boundary so the length always fits in a byte.
    let mut n = s.len().min(255);
    while !s.is_char_boundary(n) {
        n -= 1;
    }
    b.push(n as u8);
    b.extend_from_slice(&s.as_bytes()[..n]);
}

fn put_state(b: &mut Vec<u8>, s: &State) {
    b.extend(s.map.to_le_bytes());
    b.extend(s.x.to_le_bytes());
    b.extend(s.y.to_le_bytes());
    b.extend(s.z.to_le_bytes());
    b.push(s.flip as u8);
    put_str(b, &s.sprite);
}

fn put_entries(b: &mut Vec<u8>, kind: u8, es: &[Entry]) {
    assert!(es.len() <= MAX_ENTRIES);
    b.push(kind);
    b.extend((es.len() as u16).to_le_bytes());
    for e in es {
        b.push(e.cat);
        b.extend(e.idx.to_le_bytes());
        b.extend(e.val.to_le_bytes());
    }
}

struct Cur<'a>(&'a [u8]);

impl<'a> Cur<'a> {
    fn take(&mut self, n: usize) -> io::Result<&'a [u8]> {
        if self.0.len() < n {
            return Err(bad("truncated message"));
        }
        let (a, b) = self.0.split_at(n);
        self.0 = b;
        Ok(a)
    }
    fn rest(&mut self) -> Vec<u8> {
        std::mem::take(&mut self.0).to_vec()
    }
    fn u8(&mut self) -> io::Result<u8> {
        Ok(self.take(1)?[0])
    }
    fn four(&mut self) -> io::Result<[u8; 4]> {
        Ok(self.take(4)?.try_into().unwrap())
    }
    fn str(&mut self) -> io::Result<String> {
        let n = self.u8()? as usize;
        String::from_utf8(self.take(n)?.to_vec()).map_err(|_| bad("invalid UTF-8"))
    }
    fn state(&mut self) -> io::Result<State> {
        let s = State {
            map: i32::from_le_bytes(self.four()?),
            x: f32::from_le_bytes(self.four()?),
            y: f32::from_le_bytes(self.four()?),
            z: f32::from_le_bytes(self.four()?),
            flip: self.u8()? != 0,
            sprite: self.str()?,
        };
        if !s.x.is_finite() || !s.y.is_finite() || !s.z.is_finite() {
            return Err(bad("non-finite position"));
        }
        Ok(s)
    }
    fn i32(&mut self) -> io::Result<i32> {
        Ok(i32::from_le_bytes(self.four()?))
    }
    fn u16(&mut self) -> io::Result<usize> {
        Ok(u16::from_le_bytes(self.take(2)?.try_into().unwrap()) as usize)
    }
    fn entries(&mut self) -> io::Result<Vec<Entry>> {
        let n = self.u16()?;
        if n > MAX_ENTRIES {
            return Err(bad("too many entries"));
        }
        (0..n).map(|_| Ok(Entry { cat: self.u8()?, idx: self.i32()?, val: self.i32()? })).collect()
    }
}

impl Msg {
    pub fn encode(&self) -> Vec<u8> {
        let mut b = vec![0, 0];
        match self {
            Msg::Hello { version, room, password, name } => {
                b.extend([1, *version]);
                put_str(&mut b, room);
                put_str(&mut b, password);
                put_str(&mut b, name);
            }
            Msg::State(s) => {
                b.push(2);
                put_state(&mut b, s);
            }
            Msg::Chat(t) => {
                b.push(3);
                put_str(&mut b, t);
            }
            Msg::Ping => b.push(4),
            Msg::Want => b.push(5),
            Msg::SeedDone => b.push(6),
            Msg::Progress(Progress::Set(e)) => put_entries(&mut b, 7, e),
            Msg::Progress(Progress::Add(e)) => put_entries(&mut b, 8, e),
            Msg::Progress(Progress::Blob { cat, idx, data }) => {
                b.extend([9, *cat]);
                b.extend(idx.to_le_bytes());
                b.extend((data.len() as u16).to_le_bytes());
                b.extend(data);
            }
            Msg::Reset => b.push(10),
            Msg::Send { to: id, data } | Msg::Got { from: id, data } => {
                b.extend([if matches!(self, Msg::Send { .. }) { 11 } else { 137 }, *id]);
                b.extend(data);
            }
            Msg::HostLoaded => b.push(136),
            Msg::Welcome { id } => b.extend([128, *id]),
            Msg::Joined { id, name } => {
                b.extend([129, *id]);
                put_str(&mut b, name);
            }
            Msg::Left { id } => b.extend([130, *id]),
            Msg::PeerState { id, state } => {
                b.extend([131, *id]);
                put_state(&mut b, state);
            }
            Msg::PeerChat { id, text } => {
                b.extend([132, *id]);
                put_str(&mut b, text);
            }
            Msg::Pong => b.push(133),
            Msg::Seed => b.push(134),
            Msg::SnapshotEnd => b.push(135),
            Msg::Rejected(why) => {
                b.push(255);
                put_str(&mut b, why);
            }
        }
        let n = (b.len() - 2) as u16;
        b[..2].copy_from_slice(&n.to_le_bytes());
        b
    }

    pub fn decode(body: &[u8]) -> io::Result<Msg> {
        let mut c = Cur(body);
        let m = match c.u8()? {
            1 => Msg::Hello { version: c.u8()?, room: c.str()?, password: c.str()?, name: c.str()? },
            2 => Msg::State(c.state()?),
            3 => Msg::Chat(c.str()?),
            4 => Msg::Ping,
            5 => Msg::Want,
            6 => Msg::SeedDone,
            7 => Msg::Progress(Progress::Set(c.entries()?)),
            8 => Msg::Progress(Progress::Add(c.entries()?)),
            9 => {
                let (cat, idx, n) = (c.u8()?, c.i32()?, c.u16()?);
                Msg::Progress(Progress::Blob { cat, idx, data: c.take(n)?.to_vec() })
            }
            10 => Msg::Reset,
            11 => Msg::Send { to: c.u8()?, data: c.rest() },
            136 => Msg::HostLoaded,
            137 => Msg::Got { from: c.u8()?, data: c.rest() },
            128 => Msg::Welcome { id: c.u8()? },
            129 => Msg::Joined { id: c.u8()?, name: c.str()? },
            130 => Msg::Left { id: c.u8()? },
            131 => Msg::PeerState { id: c.u8()?, state: c.state()? },
            132 => Msg::PeerChat { id: c.u8()?, text: c.str()? },
            133 => Msg::Pong,
            134 => Msg::Seed,
            135 => Msg::SnapshotEnd,
            255 => Msg::Rejected(c.str()?),
            _ => return Err(bad("unknown message kind")),
        };
        if !c.0.is_empty() {
            return Err(bad("trailing bytes"));
        }
        Ok(m)
    }
}

pub fn read_msg(r: &mut impl Read) -> io::Result<Msg> {
    let mut len = [0; 2];
    r.read_exact(&mut len)?;
    let n = u16::from_le_bytes(len) as usize;
    if n == 0 || n > MAX_BODY {
        return Err(bad("bad message length"));
    }
    let mut body = vec![0; n];
    r.read_exact(&mut body)?;
    Msg::decode(&body)
}

pub fn write_msg(w: &mut impl Write, m: &Msg) -> io::Result<()> {
    w.write_all(&m.encode())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trips() {
        let s = State { map: -3, x: 1.5, y: -2.25, z: 0.5, flip: true, sprite: "terra_walk".into() };
        for m in [
            Msg::Hello { version: VERSION, room: "r".into(), password: "".into(), name: "ティナ".into() },
            Msg::State(s.clone()),
            Msg::PeerState { id: 3, state: s },
            Msg::PeerChat { id: 1, text: "hi".into() },
            Msg::Rejected("no".into()),
            Msg::Ping,
            Msg::Send { to: ALL, data: vec![7; 50_000] },
            Msg::Got { from: 2, data: vec![] },
            Msg::Progress(Progress::Add(vec![Entry { cat: 9, idx: 70000, val: -1 }])),
            Msg::Progress(Progress::Blob { cat: 1, idx: 2, data: vec![0; 40_000] }),
        ] {
            assert_eq!(read_msg(&mut &m.encode()[..]).unwrap(), m);
        }
    }

    #[test]
    fn rejects_garbage() {
        assert!(Msg::decode(&[]).is_err());
        assert!(Msg::decode(&[77]).is_err());
        assert!(Msg::decode(&[2, 0, 0]).is_err());
        assert!(Msg::decode(&[4, 0]).is_err());
        let s = State { map: 0, x: f32::NAN, y: 0.0, z: 0.0, flip: false, sprite: "".into() };
        assert!(Msg::decode(&Msg::State(s).encode()[2..]).is_err());
    }

    #[test]
    fn long_strings_truncate_on_char_boundary() {
        let m = Msg::Chat("ティ".repeat(100));
        assert!(matches!(read_msg(&mut &m.encode()[..]).unwrap(), Msg::Chat(t) if t.len() == 255));
    }
}
