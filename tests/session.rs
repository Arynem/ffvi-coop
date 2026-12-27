use ffvi_coop::protocol::{read_msg, write_msg, Entry, Msg, Progress, State, ALL, VERSION};
use ffvi_coop::server::{serve, spawn, Config};
use std::net::{SocketAddr, TcpListener, TcpStream};
use std::time::Duration;

fn start(cfg: Config) -> SocketAddr {
    let l = TcpListener::bind("127.0.0.1:0").unwrap();
    let a = l.local_addr().unwrap();
    std::thread::spawn(move || serve(l, cfg));
    a
}

fn join(a: SocketAddr, room: &str, name: &str, pw: &str) -> (TcpStream, Msg) {
    let mut s = TcpStream::connect(a).unwrap();
    s.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
    let hello = Msg::Hello { version: VERSION, room: room.into(), password: pw.into(), name: name.into() };
    write_msg(&mut s, &hello).unwrap();
    let m = read_msg(&mut s).unwrap();
    (s, m)
}

#[test]
fn players_see_each_other_and_rooms_are_isolated() {
    let a = start(Config::default());
    let (mut p1, w) = join(a, "x", "Terra", "");
    assert_eq!(w, Msg::Welcome { id: 0 });
    let st = State { map: 5, x: 1.0, y: 2.0, z: 0.0, flip: false, sprite: "s".into() };
    write_msg(&mut p1, &Msg::State(st.clone())).unwrap();
    write_msg(&mut p1, &Msg::Ping).unwrap();
    assert_eq!(read_msg(&mut p1).unwrap(), Msg::Pong); // state is now stored

    let (mut other, _) = join(a, "y", "Kefka", "");
    let (mut p2, w) = join(a, "x", "Locke", "");
    assert_eq!(w, Msg::Welcome { id: 1 });
    assert_eq!(read_msg(&mut p2).unwrap(), Msg::Joined { id: 0, name: "Terra".into() });
    assert_eq!(read_msg(&mut p2).unwrap(), Msg::PeerState { id: 0, state: st });
    assert_eq!(read_msg(&mut p1).unwrap(), Msg::Joined { id: 1, name: "Locke".into() });

    write_msg(&mut p2, &Msg::Chat("hi".into())).unwrap();
    assert_eq!(read_msg(&mut p1).unwrap(), Msg::PeerChat { id: 1, text: "hi".into() });
    drop(p2);
    assert_eq!(read_msg(&mut p1).unwrap(), Msg::Left { id: 1 });

    // Nothing from room x may have reached room y.
    write_msg(&mut other, &Msg::Ping).unwrap();
    assert_eq!(read_msg(&mut other).unwrap(), Msg::Pong);
}

#[test]
fn rejects_wrong_password_and_full_room() {
    let a = start(Config { password: "pw".into(), max_players: 1, ..Config::default() });
    assert_eq!(join(a, "x", "A", "no").1, Msg::Rejected("wrong password".into()));
    let (_keep, w) = join(a, "x", "A", "pw");
    assert_eq!(w, Msg::Welcome { id: 0 });
    assert_eq!(join(a, "x", "B", "pw").1, Msg::Rejected("room is full".into()));
}

fn say(s: &mut TcpStream, m: Msg) {
    write_msg(s, &m).unwrap();
}

/// Next message, ignoring other players coming and going.
fn next(s: &mut TcpStream) -> Msg {
    loop {
        match read_msg(s).unwrap() {
            Msg::Joined { .. } | Msg::Left { .. } => {}
            m => return m,
        }
    }
}

fn set(idx: i32, val: i32) -> Msg {
    Msg::Progress(Progress::Set(vec![Entry { cat: 1, idx, val }]))
}

fn add(val: i32) -> Msg {
    Msg::Progress(Progress::Add(vec![Entry { cat: 9, idx: 1, val }]))
}

#[test]
fn first_player_seeds_then_changes_merge() {
    let a = start(Config::default());
    let (mut p1, _) = join(a, "x", "A", "");
    let (mut p2, _) = join(a, "x", "B", "");
    say(&mut p1, Msg::Want);
    assert_eq!(next(&mut p1), Msg::Seed);
    say(&mut p2, Msg::Want); // must wait for the seed
    say(&mut p1, Msg::Progress(Progress::Set(vec![Entry { cat: 9, idx: 1, val: 5 }])));
    say(&mut p1, Msg::SeedDone);
    assert_eq!(next(&mut p2), Msg::Progress(Progress::Set(vec![Entry { cat: 9, idx: 1, val: 5 }])));
    assert_eq!(next(&mut p2), Msg::SnapshotEnd);

    // Both use items at the same moment: each sees only the other's change.
    say(&mut p1, add(-2));
    say(&mut p2, add(1));
    assert_eq!(next(&mut p2), add(-2));
    assert_eq!(next(&mut p1), add(1));

    // Reloading an old save gives you the room's progress, not the reverse.
    say(&mut p2, Msg::Want);
    assert_eq!(next(&mut p2), Msg::Progress(Progress::Set(vec![Entry { cat: 9, idx: 1, val: 4 }])));
    assert_eq!(next(&mut p2), Msg::SnapshotEnd);
}

#[test]
fn waiting_player_takes_over_if_the_seeder_leaves() {
    let a = start(Config::default());
    let (mut p1, _) = join(a, "x", "A", "");
    let (mut p2, _) = join(a, "x", "B", "");
    say(&mut p1, Msg::Want);
    assert_eq!(next(&mut p1), Msg::Seed);
    say(&mut p1, set(3, 1));
    say(&mut p2, Msg::Want);
    say(&mut p2, Msg::Ping);
    assert_eq!(next(&mut p2), Msg::Pong);
    drop(p1);
    assert_eq!(next(&mut p2), Msg::Seed);
    say(&mut p2, Msg::SeedDone);
    // The half-finished upload must be gone.
    say(&mut p2, Msg::Want);
    assert_eq!(next(&mut p2), Msg::SnapshotEnd);
}

#[test]
fn host_reload_replaces_progress_and_tells_guests() {
    let a = start(Config::default());
    let (mut guest, _) = join(a, "x", "G", "");
    let (mut host, _) = join(a, "x", "H", "");
    say(&mut host, Msg::Reset);
    assert_eq!(next(&mut guest), Msg::HostLoaded);
    assert_eq!(next(&mut host), Msg::Seed);
    say(&mut host, set(1, 1));
    say(&mut host, Msg::SeedDone);
    say(&mut guest, Msg::Want);
    assert_eq!(next(&mut guest), set(1, 1));
    assert_eq!(next(&mut guest), Msg::SnapshotEnd);

    say(&mut host, Msg::Reset);
    assert_eq!(next(&mut host), Msg::Seed); // the server knows about the new save, the guest hasn't read about it yet
    say(&mut guest, set(9, 9)); // still the old save: must not leak into the new one
    assert_eq!(next(&mut guest), Msg::HostLoaded);
    say(&mut guest, Msg::Want);
    say(&mut guest, Msg::Ping);
    assert_eq!(next(&mut guest), Msg::Pong);
    say(&mut host, set(2, 1));
    say(&mut host, Msg::SeedDone);
    assert_eq!(next(&mut guest), set(2, 1));
    assert_eq!(next(&mut guest), Msg::SnapshotEnd);
}

#[test]
fn data_reaches_the_right_player() {
    let a = start(Config::default());
    let (mut p1, _) = join(a, "x", "A", "");
    let (mut p2, _) = join(a, "x", "B", "");
    let (mut p3, _) = join(a, "x", "C", "");
    say(&mut p1, Msg::Send { to: 2, data: vec![1; 40_000] });
    say(&mut p1, Msg::Send { to: ALL, data: vec![2] });
    assert_eq!(next(&mut p2), Msg::Got { from: 0, data: vec![2] });
    assert_eq!(next(&mut p3), Msg::Got { from: 0, data: vec![1; 40_000] });
    assert_eq!(next(&mut p3), Msg::Got { from: 0, data: vec![2] });
    assert_eq!(join(a, "x", "B", "").1, Msg::Rejected("someone here already uses that name".into()));
}

#[test]
fn dropping_the_server_disconnects_everyone() {
    let s = spawn(TcpListener::bind("127.0.0.1:0").unwrap(), Config::default()).unwrap();
    let a = s.address;
    let (mut p, _) = join(a, "x", "A", "");
    drop(s);
    assert!(read_msg(&mut p).is_err());
    std::thread::sleep(Duration::from_millis(100));
    assert!(TcpStream::connect(a).is_err());
}
