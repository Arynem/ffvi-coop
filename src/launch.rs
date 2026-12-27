//! Runs the game windows on this computer, and the local server when hosting.
use crate::{install, server, steam};
use std::fs;
use std::net::TcpListener;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

pub const MAX_LOCAL: usize = 4;

#[derive(Clone, Debug, PartialEq)]
pub struct Player {
    pub name: String,
    /// 0 is automatic; otherwise counted from 1, main monitor first, then left to right.
    pub monitor: u8,
    /// 0 asks for a button press, -1 is keyboard only.
    pub pad: i8,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Settings {
    pub game: String,
    pub prefix: String,
    pub proton: String,
    pub players: Vec<Player>,
    pub stacked: bool,
    /// 0: boss fights together, with more HP for each player; 1: together, normal HP; 2: apart.
    pub bosses: u8,
    /// Ordinary battles. 0: apart; 1: together with players nearby; 2: together everywhere.
    pub battles: u8,
    /// 0: everyone plays the same characters; 1: each character walks with one player at a time.
    pub parties: u8,
    /// Join someone else's game instead of hosting.
    pub join: bool,
    pub address: String,
    /// Let other computers into the hosted game.
    pub online: bool,
    pub port: u16,
    pub password: String,
}

impl Default for Settings {
    fn default() -> Self {
        let player = |n: &str| Player { name: n.into(), monitor: 0, pad: 0 };
        let mut s = Settings {
            game: String::new(),
            prefix: String::new(),
            proton: String::new(),
            players: vec![player("Player 1"), player("Player 2")],
            stacked: false,
            bosses: 0,
            battles: 0,
            parties: 0,
            join: false,
            address: String::new(),
            online: false,
            port: 7994,
            password: String::new(),
        };
        if let Some(g) = steam::find_game(&steam::roots()) {
            s.game = g.display().to_string();
        }
        s
    }
}

impl Settings {
    pub fn check(&self) -> Result<(), String> {
        if self.players.is_empty() || self.players.len() > MAX_LOCAL {
            return Err(format!("choose 1 to {MAX_LOCAL} players"));
        }
        for (i, p) in self.players.iter().enumerate() {
            if p.name.trim().is_empty() || p.name.len() > 60 {
                return Err("every player needs a name of up to 60 letters".into());
            }
            if self.players[..i].iter().any(|o| o.name == p.name) {
                return Err(format!("two players are called {}: names must differ", p.name));
            }
        }
        if self.join && self.address.trim().is_empty() {
            return Err("enter the host's address".into());
        }
        if !self.join && self.online && self.password.is_empty() {
            return Err("choose a password before letting other computers in".into());
        }
        Ok(())
    }

    fn command(&self, game: &Path) -> Result<Command, String> {
        let exe = game.join(steam::EXE);
        if cfg!(windows) {
            return Ok(Command::new(exe));
        }
        let prefix = match self.prefix.as_str() {
            "" => steam::default_prefix(game).ok_or("cannot find the Proton prefix")?,
            p => p.into(),
        };
        if !prefix.join("pfx").is_dir() {
            return Err(format!("{} is not a Proton prefix: start the game from Steam once first", prefix.display()));
        }
        let proton = match self.proton.as_str() {
            "" => steam::find_proton(&prefix).ok_or("cannot tell which Proton this game uses")?,
            p => p.into(),
        };
        let root = steam::roots().into_iter().next().ok_or("cannot find Steam")?;
        let mut c = Command::new(proton);
        c.arg("run").arg(exe);
        c.env("STEAM_COMPAT_DATA_PATH", prefix).env("STEAM_COMPAT_CLIENT_INSTALL_PATH", root);
        c.env("WINEDLLOVERRIDES", "winhttp=n,b"); // lets BepInEx load
        Ok(c)
    }
}

struct Copy {
    number: usize,
    player: Player,
    child: Option<Child>, // None until it is this one's turn to start
    started: Instant,
    /// The last heartbeat, and when it was noticed. Empty until the mod is running.
    beat: (String, Instant),
}

/// How long a copy may be silent before it counts as crashed.
const SILENCE: Duration = Duration::from_secs(15);

/// A game in progress.
pub struct Session {
    settings: Settings,
    dir: PathBuf,
    server: Option<server::Running>,
    address: String,
    copies: Vec<Copy>,
    ending: Option<Instant>,
    pub problem: Option<String>,
}

impl Session {
    pub fn start(settings: Settings) -> Result<Session, String> {
        settings.check()?;
        let game = Path::new(&settings.game);
        if !install::installed(game) {
            return Err("the mod is not installed yet".into());
        }
        settings.command(game)?; // report problems before opening anything
        let (server, address) = if settings.join {
            (None, settings.address.trim().to_string())
        } else {
            let bind = if settings.online { format!("0.0.0.0:{}", settings.port) } else { "127.0.0.1:0".into() };
            let l = TcpListener::bind(&bind).map_err(|e| format!("cannot open port {}: {e}", settings.port))?;
            let password = if settings.online { settings.password.clone() } else { String::new() };
            let s = server::spawn(l, server::Config { password, max_players: 8, ..Default::default() }).map_err(|e| e.to_string())?;
            let address = format!("127.0.0.1:{}", s.address.port());
            (Some(s), address)
        };
        let dir = std::env::temp_dir().join(format!("ffvi-coop-{}-{}", std::process::id(), address.rsplit(':').next().unwrap_or("")));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
        let mut s = Session { settings: settings.clone(), dir, server, address, copies: Vec::new(), ending: None, problem: None };
        for p in settings.players {
            s.add(p)?;
        }
        Ok(s)
    }

    pub fn is_host(&self) -> bool {
        self.server.is_some()
    }

    pub fn add(&mut self, player: Player) -> Result<(), String> {
        let number = (1..=MAX_LOCAL).find(|n| !self.copies.iter().any(|c| c.number == *n)).ok_or("there is no room for another player")?;
        let mut all: Vec<Player> = self.copies.iter().map(|c| c.player.clone()).collect();
        all.push(player.clone());
        Settings { players: all, ..self.settings.clone() }.check()?;
        self.copies.push(Copy { number, player, child: None, started: Instant::now(), beat: (String::new(), Instant::now()) });
        self.layout();
        Ok(())
    }

    /// Asks a window to close. Closing the host's ends the game for everybody.
    pub fn close(&mut self, number: usize) {
        let _ = fs::write(self.dir.join(format!("close{number}")), "");
        self.copies.retain(|c| c.number != number || c.child.is_some());
    }

    pub fn close_all(&mut self) {
        self.ending.get_or_insert_with(Instant::now);
        for n in self.copies.iter().map(|c| c.number).collect::<Vec<_>>() {
            self.close(n);
        }
    }

    /// Moves windows while they are open.
    pub fn arrange(&mut self, number: usize, monitor: u8, stacked: bool) {
        self.settings.stacked = stacked;
        if let Some(c) = self.copies.iter_mut().find(|c| c.number == number) {
            c.player.monitor = monitor;
        }
        self.layout();
    }

    fn layout(&self) {
        let mut t: String = self.copies.iter().map(|c| format!("{} {}\n", c.number, c.player.monitor)).collect();
        if self.settings.stacked {
            t += "stacked\n";
        }
        let _ = fs::write(self.dir.join("layout"), t);
    }

    fn ready(&self, c: &Copy) -> bool {
        !c.beat.0.is_empty()
    }

    /// Call regularly. Returns false when everything has closed.
    pub fn tick(&mut self) -> bool {
        let mut gone = Vec::new();
        for c in &mut self.copies {
            let Some(child) = &mut c.child else { continue };
            let now = fs::read_to_string(self.dir.join(format!("ready{}", c.number)));
            let deleted = now.is_err() && !c.beat.0.is_empty();
            // Empty means it was caught in the middle of being written.
            if let Some(b) = now.ok().filter(|b| !b.is_empty() && *b != c.beat.0) {
                c.beat = (b, Instant::now());
            }
            let silent = !c.beat.0.is_empty() && c.beat.1.elapsed() > SILENCE;
            if deleted || silent || matches!(child.try_wait(), Ok(Some(_))) {
                // Under Proton its helper process outlives the game while other copies run.
                #[cfg(not(windows))]
                let _ = child.kill().and_then(|_| child.wait());
                gone.push((c.number, c.started.elapsed()));
            }
        }
        for (n, lived) in &gone {
            for f in ["player", "ready", "close"] {
                let _ = fs::remove_file(self.dir.join(format!("{f}{n}")));
            }
            if *lived < Duration::from_secs(10) && self.ending.is_none() {
                self.problem = Some(format!("Window {n} closed straight away. Is the game already running from Steam?"));
            }
        }
        if !gone.is_empty() {
            self.copies.retain(|c| !gone.iter().any(|(n, _)| *n == c.number));
            self.layout();
            if self.is_host() && gone.iter().any(|(n, _)| *n == 1) {
                self.close_all(); // guests have nothing to play without the host's save
            }
        }
        if self.ending.is_some_and(|t| t.elapsed() > Duration::from_secs(20)) {
            self.copies.iter_mut().filter_map(|c| c.child.as_mut()).for_each(|c| drop(c.kill()));
        }
        // One at a time: BepInEx prepares shared files on its first start, and loading is heavy.
        let busy = self.copies.iter().any(|c| c.child.is_some() && !self.ready(c));
        if !busy && self.ending.is_none() {
            if let Some(i) = self.copies.iter().position(|c| c.child.is_none()) {
                if let Err(e) = self.open(i) {
                    self.problem = Some(e);
                    self.copies.remove(i);
                    self.layout();
                }
            }
        }
        !self.copies.is_empty()
    }

    fn open(&mut self, i: usize) -> Result<(), String> {
        let c = &self.copies[i];
        let n = c.number;
        let game = PathBuf::from(&self.settings.game);
        fs::write(self.dir.join(format!("player{n}")), if c.player.pad == 0 { "new" } else { "set" }).map_err(|e| e.to_string())?;
        // Under Proton the game sees the whole disk as drive Z.
        let seen = if cfg!(windows) { self.dir.display().to_string() } else { format!("Z:{}", self.dir.display()) };
        let password = if self.is_host() && !self.settings.online { "" } else { &self.settings.password };
        let mut cmd = self.settings.command(&game)?;
        cmd.current_dir(&game).env("SteamAppId", steam::APP).env("SteamGameId", steam::APP);
        cmd.env("FFVI_COOP_SERVER", &self.address).env("FFVI_COOP_ROOM", "main").env("FFVI_COOP_PASSWORD", password);
        cmd.env("FFVI_COOP_HOST", (self.is_host() && n == 1).to_string());
        cmd.env("FFVI_COOP_NAME", &c.player.name).env("FFVI_COOP_PLAYER", n.to_string());
        cmd.env("FFVI_COOP_BOSSES", self.settings.bosses.to_string()).env("FFVI_COOP_BATTLES", self.settings.battles.to_string());
        cmd.env("FFVI_COOP_PARTIES", self.settings.parties.to_string());
        cmd.env("FFVI_COOP_PAD", c.player.pad.to_string()).env("FFVI_COOP_SESSION", seen);
        cmd.stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
        let child = cmd.spawn().map_err(|e| format!("cannot start the game: {e}"))?;
        self.copies[i].child = Some(child);
        self.copies[i].started = Instant::now();
        Ok(())
    }

    /// Number, player and what they are up to.
    pub fn status(&self) -> Vec<(usize, Player, &'static str)> {
        let what = |c: &Copy| {
            if self.ending.is_some() || self.dir.join(format!("close{}", c.number)).exists() {
                return "closing";
            }
            match (&c.child, self.ready(c)) {
                (None, _) => "waiting to open",
                (_, false) if !install::prepared(Path::new(&self.settings.game)) => "getting ready (the first start takes a few minutes)",
                (_, false) => "opening",
                _ if fs::read_to_string(self.dir.join(format!("player{}", c.number))).is_ok_and(|t| t == "new") => "choosing a controller",
                _ => "playing",
            }
        };
        self.copies.iter().map(|c| (c.number, c.player.clone(), what(c))).collect()
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.dir);
    }
}
