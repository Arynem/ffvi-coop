//! Room-based relay. One reader and one writer thread per player, so a slow
//! connection never stalls anyone else.
use crate::protocol::{read_msg, write_msg, Entry, Msg, Progress, State, ALL, MAX_ENTRIES, VERSION};
use std::collections::HashMap;
use std::io;
use std::net::{Shutdown, TcpListener, TcpStream};
use std::sync::mpsc::{sync_channel, SyncSender};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

const QUEUE: usize = 1024;
const MAX_KEYS: usize = 100_000;
const MAX_BLOBS: usize = 256;
const TIMEOUT: Duration = Duration::from_secs(15);

#[derive(Clone)]
pub struct Config {
    pub password: String,
    pub max_players: usize,
    pub max_connections: usize,
}

impl Default for Config {
    fn default() -> Self {
        Config { password: String::new(), max_players: 4, max_connections: 64 }
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Sync {
    Off,
    Waiting,
    Seeding,
    On,
}

struct Player {
    sync: Sync,
    name: String,
    state: Option<State>,
    tx: SyncSender<Msg>,
    sock: TcpStream,
}

#[derive(Default)]
struct Room {
    players: HashMap<u8, Player>,
    seeded: bool,
    values: HashMap<(u8, i32), i32>,
    blobs: HashMap<(u8, i32), Vec<u8>>,
}

impl Room {
    /// Hands progress to waiting players, or picks one of them to provide it.
    fn settle(&mut self) {
        let mut ids: Vec<u8> = self.players.iter().filter(|(_, p)| p.sync == Sync::Waiting).map(|(i, _)| *i).collect();
        ids.sort();
        if self.seeded {
            let mut msgs: Vec<Msg> = Vec::new();
            if !ids.is_empty() {
                let all: Vec<Entry> = self.values.iter().map(|(&(cat, idx), &val)| Entry { cat, idx, val }).collect();
                msgs.extend(all.chunks(MAX_ENTRIES).map(|c| Msg::Progress(Progress::Set(c.to_vec()))));
                msgs.extend(self.blobs.iter().map(|(&(cat, idx), d)| Msg::Progress(Progress::Blob { cat, idx, data: d.clone() })));
                msgs.push(Msg::SnapshotEnd);
            }
            for id in ids {
                let p = self.players.get_mut(&id).unwrap();
                p.sync = Sync::On;
                for m in &msgs {
                    send(p, m);
                }
            }
        } else if !self.players.values().any(|p| p.sync == Sync::Seeding) {
            if let Some(p) = ids.first().and_then(|id| self.players.get_mut(id)) {
                self.values.clear();
                self.blobs.clear();
                p.sync = Sync::Seeding;
                send(p, &Msg::Seed);
            }
        }
    }

    fn progress(&mut self, from: u8, m: Progress) {
        let sync = self.players[&from].sync;
        if sync != Sync::Seeding && sync != Sync::On {
            return; // sent before a reload was noticed; the snapshot replaces it
        }
        match &m {
            Progress::Set(es) | Progress::Add(es) => {
                for e in es {
                    let key = (e.cat, e.idx);
                    if self.values.len() >= MAX_KEYS && !self.values.contains_key(&key) {
                        continue;
                    }
                    let v = self.values.entry(key).or_default();
                    *v = if matches!(m, Progress::Add(_)) { v.saturating_add(e.val).max(0) } else { e.val };
                }
            }
            Progress::Blob { cat, idx, data } => {
                if self.blobs.len() < MAX_BLOBS || self.blobs.contains_key(&(*cat, *idx)) {
                    self.blobs.insert((*cat, *idx), data.clone());
                }
            }
        }
        if sync == Sync::On {
            let m = Msg::Progress(m);
            for (_, p) in self.players.iter().filter(|(id, p)| **id != from && p.sync == Sync::On) {
                send(p, &m);
            }
        }
    }
}

#[derive(Default)]
struct Shared {
    rooms: HashMap<String, Room>,
    connections: usize,
}

type Hub = Arc<Mutex<Shared>>;

/// A full queue means the client stopped reading: drop the connection and let
/// its own reader thread clean up.
fn send(p: &Player, m: &Msg) {
    if p.tx.try_send(m.clone()).is_err() {
        let _ = p.sock.shutdown(Shutdown::Both);
    }
}

fn broadcast(room: &Room, from: u8, m: &Msg) {
    for (_, p) in room.players.iter().filter(|(id, _)| **id != from) {
        send(p, m);
    }
}

/// A server running in the background until dropped.
pub struct Running {
    pub address: std::net::SocketAddr,
    stop: Arc<AtomicBool>,
    hub: Hub,
}

impl Drop for Running {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::SeqCst);
        let _ = TcpStream::connect(("127.0.0.1", self.address.port())); // wakes the accept loop
        for r in self.hub.lock().unwrap().rooms.values() {
            r.players.values().for_each(|p| drop(p.sock.shutdown(Shutdown::Both)));
        }
    }
}

pub fn spawn(listener: TcpListener, cfg: Config) -> io::Result<Running> {
    let r = Running { address: listener.local_addr()?, stop: Default::default(), hub: Hub::default() };
    let (stop, hub) = (r.stop.clone(), r.hub.clone());
    thread::spawn(move || accept(listener, cfg, &stop, hub));
    Ok(r)
}

pub fn serve(listener: TcpListener, cfg: Config) -> io::Result<()> {
    accept(listener, cfg, &AtomicBool::new(false), Hub::default());
    Ok(())
}

fn accept(listener: TcpListener, cfg: Config, stop: &AtomicBool, hub: Hub) {
    for sock in listener.incoming() {
        if stop.load(Ordering::SeqCst) {
            return;
        }
        let sock = match sock {
            Ok(s) => s,
            Err(e) => {
                eprintln!("accept failed: {e}");
                thread::sleep(Duration::from_millis(100));
                continue;
            }
        };
        {
            let mut h = hub.lock().unwrap();
            if h.connections >= cfg.max_connections {
                continue; // dropping the socket closes it
            }
            h.connections += 1;
        }
        let (hub, cfg) = (hub.clone(), cfg.clone());
        thread::spawn(move || {
            let _ = client(sock, &hub, &cfg);
            hub.lock().unwrap().connections -= 1;
        });
    }
}

fn client(mut sock: TcpStream, hub: &Hub, cfg: &Config) -> io::Result<()> {
    sock.set_nodelay(true)?;
    sock.set_read_timeout(Some(TIMEOUT))?;
    sock.set_write_timeout(Some(TIMEOUT))?;

    let Msg::Hello { version, room, password, name } = read_msg(&mut sock)? else {
        return write_msg(&mut sock, &Msg::Rejected("expected hello".into()));
    };
    if version != VERSION {
        let why = format!("server uses protocol {VERSION}, you use {version}");
        return write_msg(&mut sock, &Msg::Rejected(why));
    }
    if password != cfg.password {
        return write_msg(&mut sock, &Msg::Rejected("wrong password".into()));
    }

    let (tx, rx) = sync_channel::<Msg>(QUEUE);
    let joined = {
        let mut h = hub.lock().unwrap();
        let r = h.rooms.entry(room.clone()).or_default();
        // The host stores each player's position and gear under their name.
        let twin = r.players.values().any(|p| p.name == name);
        match (0..cfg.max_players.min(255) as u8).find(|i| !r.players.contains_key(i)) {
            _ if twin => Err("someone here already uses that name"),
            None => Err("room is full"),
            Some(id) => {
                let _ = tx.try_send(Msg::Welcome { id });
                for (&pid, p) in r.players.iter() {
                    let _ = tx.try_send(Msg::Joined { id: pid, name: p.name.clone() });
                    if let Some(state) = p.state.clone() {
                        let _ = tx.try_send(Msg::PeerState { id: pid, state });
                    }
                }
                broadcast(r, id, &Msg::Joined { id, name: name.clone() });
                let sock = sock.try_clone()?;
                r.players.insert(id, Player { sync: Sync::Off, name: name.clone(), state: None, tx: tx.clone(), sock });
                Ok(id)
            }
        }
    };
    let id = match joined {
        Ok(id) => id,
        Err(why) => return write_msg(&mut sock, &Msg::Rejected(why.into())),
    };
    println!("{name:?} joined room {room:?} as player {}", id + 1);

    let result = match sock.try_clone() {
        Ok(mut out) => {
            thread::spawn(move || {
                for m in rx {
                    if write_msg(&mut out, &m).is_err() {
                        let _ = out.shutdown(Shutdown::Both);
                        break;
                    }
                }
            });
            read_loop(&mut sock, hub, &room, id, &tx)
        }
        Err(e) => Err(e),
    };

    let mut h = hub.lock().unwrap();
    if let Some(r) = h.rooms.get_mut(&room) {
        r.players.remove(&id);
        broadcast(r, id, &Msg::Left { id });
        r.settle(); // in case the player who was seeding left
        if r.players.is_empty() {
            h.rooms.remove(&room);
        }
    }
    println!("{name:?} left room {room:?}");
    result
}

fn read_loop(sock: &mut TcpStream, hub: &Hub, room: &str, id: u8, tx: &SyncSender<Msg>) -> io::Result<()> {
    loop {
        let m = read_msg(sock)?;
        let mut h = hub.lock().unwrap();
        let Some(r) = h.rooms.get_mut(room) else { return Ok(()) };
        match m {
            Msg::State(state) => {
                if let Some(p) = r.players.get_mut(&id) {
                    p.state = Some(state.clone());
                }
                broadcast(r, id, &Msg::PeerState { id, state });
            }
            Msg::Chat(text) => broadcast(r, id, &Msg::PeerChat { id, text }),
            Msg::Ping => {
                let _ = tx.try_send(Msg::Pong);
            }
            Msg::Want => {
                if let Some(p) = r.players.get_mut(&id) {
                    p.sync = Sync::Waiting;
                }
                r.settle();
            }
            Msg::SeedDone => {
                if let Some(p) = r.players.get_mut(&id).filter(|p| p.sync == Sync::Seeding) {
                    p.sync = Sync::On;
                    r.seeded = true;
                    r.settle();
                }
            }
            Msg::Progress(p) => r.progress(id, p),
            Msg::Reset => {
                // Everyone else is still playing the old save: they ask again once they have reloaded.
                r.players.values_mut().for_each(|p| p.sync = Sync::Off);
                r.seeded = false;
                if let Some(p) = r.players.get_mut(&id) {
                    p.sync = Sync::Waiting;
                }
                broadcast(r, id, &Msg::HostLoaded);
                r.settle();
            }
            Msg::Send { to: ALL, data } => broadcast(r, id, &Msg::Got { from: id, data }),
            Msg::Send { to, data } => {
                if let Some(p) = r.players.get(&to) {
                    send(p, &Msg::Got { from: id, data });
                }
            }
            _ => return Err(io::Error::new(io::ErrorKind::InvalidData, "unexpected message")),
        }
    }
}
