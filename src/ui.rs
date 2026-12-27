//! The launcher's screen: a small web page served to this computer only.
use crate::launch::{Player, Session, Settings};
use crate::{install, steam};
use std::collections::hash_map::RandomState;
use std::fs;
use std::hash::{BuildHasher, Hasher};
use std::io::{self, BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream, UdpSocket};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

const PAGE: &str = include_str!("ui.html");
/// The launcher quits by itself when nothing is running and the page has been closed this long.
/// Browsers slow down hidden tabs to about one request a minute.
const IDLE: Duration = Duration::from_secs(180);

struct App {
    settings: Settings,
    session: Option<Session>,
    message: String,
    mod_files: PathBuf,
    config: PathBuf,
    seen: Instant,
}

type Form = Vec<(String, String)>;

fn get<'a>(f: &'a Form, k: &str) -> &'a str {
    f.iter().find(|(n, _)| n == k).map_or("", |(_, v)| v)
}

pub fn unescape(s: &str) -> String {
    let b = s.as_bytes();
    let (mut out, mut i) = (Vec::new(), 0);
    while i < b.len() {
        let hex = b.get(i + 1..i + 3).and_then(|h| std::str::from_utf8(h).ok()).and_then(|h| u8::from_str_radix(h, 16).ok());
        match (b[i], hex) {
            (b'%', Some(v)) => {
                out.push(v);
                i += 2;
            }
            (b'+', _) => out.push(b' '),
            (c, _) => out.push(c),
        }
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn escape(s: &str) -> String {
    s.bytes().map(|b| if b.is_ascii_alphanumeric() { (b as char).to_string() } else { format!("%{b:02X}") }).collect()
}

fn form(s: &str) -> Form {
    s.trim().split('&').filter_map(|p| p.split_once('=')).map(|(k, v)| (unescape(k), unescape(v))).collect()
}

fn json(s: &str) -> String {
    let mut o = String::from("\"");
    for c in s.chars() {
        match c {
            '"' | '\\' => o.extend(['\\', c]),
            c if (c as u32) < 32 => o += &format!("\\u{:04x}", c as u32),
            c => o.push(c),
        }
    }
    o + "\""
}

// ---- settings: the same name=value form the page sends, so there is one format to understand ----

fn parse(f: &Form, old: &Settings) -> Settings {
    let n = get(f, "players").parse().unwrap_or(1).clamp(1, crate::launch::MAX_LOCAL);
    Settings {
        game: get(f, "game").trim().into(),
        prefix: get(f, "prefix").trim().into(),
        proton: get(f, "proton").trim().into(),
        players: (0..n)
            .map(|i| Player {
                name: get(f, &format!("name{i}")).trim().into(),
                monitor: get(f, &format!("monitor{i}")).parse().unwrap_or(0),
                pad: get(f, &format!("pad{i}")).parse().unwrap_or(0),
            })
            .collect(),
        stacked: get(f, "stacked") == "true",
        bosses: get(f, "bosses").parse().unwrap_or(0),
        battles: get(f, "battles").parse().unwrap_or(0),
        parties: get(f, "parties").parse().unwrap_or(0),
        join: get(f, "join") == "true",
        address: get(f, "address").trim().into(),
        online: get(f, "online") == "true",
        port: get(f, "port").parse().ok().filter(|p| *p > 0).unwrap_or(old.port),
        password: get(f, "password").into(),
    }
}

fn fields(s: &Settings) -> Form {
    let mut f: Form = [
        ("game", s.game.clone()),
        ("prefix", s.prefix.clone()),
        ("proton", s.proton.clone()),
        ("stacked", s.stacked.to_string()),
        ("bosses", s.bosses.to_string()),
        ("battles", s.battles.to_string()),
        ("parties", s.parties.to_string()),
        ("join", s.join.to_string()),
        ("address", s.address.clone()),
        ("online", s.online.to_string()),
        ("port", s.port.to_string()),
        ("password", s.password.clone()),
        ("players", s.players.len().to_string()),
    ]
    .map(|(k, v)| (k.to_string(), v))
    .into();
    for (i, p) in s.players.iter().enumerate() {
        f.push((format!("name{i}"), p.name.clone()));
        f.push((format!("monitor{i}"), p.monitor.to_string()));
        f.push((format!("pad{i}"), p.pad.to_string()));
    }
    f
}

fn config_dir() -> PathBuf {
    let var = |v| std::env::var_os(v).map(PathBuf::from);
    let base = if cfg!(windows) { var("APPDATA") } else { var("XDG_CONFIG_HOME").or_else(|| var("HOME").map(|h| h.join(".config"))) };
    base.unwrap_or_else(std::env::temp_dir).join("ffvi-coop")
}

/// This computer's address on the local network. Nothing is sent: the system only picks a route.
fn lan() -> String {
    let find = || -> io::Result<String> {
        let s = UdpSocket::bind("0.0.0.0:0")?;
        s.connect("192.0.2.1:9")?;
        Ok(s.local_addr()?.ip().to_string())
    };
    find().unwrap_or_default()
}

impl App {
    fn state(&self) -> String {
        let game = Path::new(&self.settings.game);
        let found = game.join(steam::EXE).is_file();
        let settings: Vec<String> = fields(&self.settings).iter().map(|(k, v)| format!("{}:{}", json(k), json(v))).collect();
        let running: Vec<String> = self.session.iter().flat_map(|s| s.status()).map(|(n, p, what)| {
            format!("{{\"number\":{n},\"name\":{},\"monitor\":{},\"what\":{}}}", json(&p.name), p.monitor, json(what))
        }).collect();
        let problem = self.session.as_ref().and_then(|s| s.problem.clone()).unwrap_or_default();
        format!(
            "{{\"settings\":{{{}}},\"found\":{found},\"installed\":{},\"outdated\":{},\"active\":{},\"host\":{},\"running\":[{}],\"message\":{},\"lan\":{},\"proton\":{}}}",
            settings.join(","),
            install::installed(game),
            install::outdated(game, &self.mod_files),
            self.session.is_some(),
            self.session.as_ref().is_some_and(Session::is_host),
            running.join(","),
            json(if problem.is_empty() { &self.message } else { &problem }),
            json(&lan()),
            !cfg!(windows),
        )
    }

    fn act(&mut self, what: &str, f: &Form) -> Result<(), String> {
        let number = get(f, "number").parse::<usize>().unwrap_or(0);
        let game = PathBuf::from(&self.settings.game);
        match what {
            "save" => {
                self.settings = parse(f, &self.settings);
                let text: Vec<String> = fields(&self.settings).iter().map(|(k, v)| format!("{}={}", escape(k), escape(v))).collect();
                fs::create_dir_all(&self.config).and_then(|_| private(&self.config.join("settings"), &text.join("&"))).map_err(|e| format!("cannot save settings: {e}"))
            }
            "find" => {
                let g = steam::find_game(&steam::roots()).ok_or("FINAL FANTASY VI was not found in your Steam libraries")?;
                self.settings.game = g.display().to_string();
                Ok(())
            }
            "install" | "remove" if self.session.is_some() => Err("close the game first".into()),
            "install" if !game.join(steam::EXE).is_file() => Err("that folder has no FINAL FANTASY VI.exe in it".into()),
            "install" => install::install(&self.mod_files, &game),
            "remove" => install::remove(&game),
            "start" if self.session.is_some() => Err("already running".into()),
            "start" => {
                self.session = Some(Session::start(self.settings.clone())?);
                Ok(())
            }
            _ => {
                let s = self.session.as_mut().ok_or("nothing is running")?;
                match what {
                    "stop" => s.close_all(),
                    "close" => s.close(number),
                    "arrange" => s.arrange(number, get(f, "monitor").parse().unwrap_or(0), get(f, "stacked") == "true"),
                    "add" => {
                        let p = Player { name: get(f, "name").trim().into(), monitor: get(f, "monitor").parse().unwrap_or(0), pad: get(f, "pad").parse().unwrap_or(0) };
                        s.add(p)?;
                    }
                    _ => return Err("unknown action".into()),
                }
                Ok(())
            }
        }
    }
}

/// Holds a password or an access key, so other users of the computer shouldn't read it.
fn private(path: &Path, text: &str) -> io::Result<()> {
    let mut o = fs::OpenOptions::new();
    o.write(true).create(true).truncate(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut o, 0o600);
    o.open(path)?.write_all(text.as_bytes())
}

fn reply(mut s: &TcpStream, code: &str, kind: &str, body: &str) -> io::Result<()> {
    write!(
        s,
        "HTTP/1.1 {code}\r\nContent-Type: {kind}; charset=utf-8\r\nContent-Length: {}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Frame-Options: DENY\r\nConnection: close\r\n\r\n{body}",
        body.len()
    )
}

fn handle(sock: TcpStream, key: &str, app: &Mutex<App>) -> io::Result<()> {
    sock.set_read_timeout(Some(Duration::from_secs(5)))?;
    let mut r = BufReader::new((&sock).take(100_000));
    let mut first = String::new();
    r.read_line(&mut first)?;
    let mut len = 0;
    loop {
        let mut h = String::new();
        if r.read_line(&mut h)? == 0 || h.trim().is_empty() {
            break;
        }
        if let Some((k, v)) = h.split_once(':').filter(|(k, _)| k.eq_ignore_ascii_case("content-length")) {
            let _ = k;
            len = v.trim().parse().unwrap_or(0);
        }
    }
    let mut w = first.split_whitespace();
    let (method, path) = (w.next().unwrap_or(""), w.next().unwrap_or(""));
    // The key keeps other web pages and other users of this computer out.
    let Some(what) = path.strip_prefix(&format!("/{key}/")) else {
        return reply(&sock, "404 Not Found", "text/plain", "Open the launcher again to get a working link.");
    };
    match (method, what) {
        ("GET", "") => reply(&sock, "200 OK", "text/html", PAGE),
        ("GET", "state") => {
            let mut a = app.lock().unwrap();
            a.seen = Instant::now();
            let body = a.state();
            drop(a);
            reply(&sock, "200 OK", "application/json", &body)
        }
        ("POST", what) => {
            let mut body = vec![0; len.min(60_000)];
            r.read_exact(&mut body)?;
            let mut a = app.lock().unwrap();
            a.message = a.act(what, &form(&String::from_utf8_lossy(&body))).err().unwrap_or_default();
            let body = a.state();
            drop(a);
            reply(&sock, "200 OK", "application/json", &body)
        }
        _ => reply(&sock, "404 Not Found", "text/plain", ""),
    }
}

fn browse(url: &str) {
    let mut c = if cfg!(windows) {
        let mut c = Command::new("rundll32");
        c.arg("url.dll,FileProtocolHandler");
        c
    } else {
        Command::new(if cfg!(target_os = "macos") { "open" } else { "xdg-open" })
    };
    let _ = c.arg(url).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null()).spawn();
}

/// If a launcher is already open, returns its page instead of starting a second one.
fn existing(file: &Path) -> Option<String> {
    let url = fs::read_to_string(file).ok()?;
    let (host, path) = url.strip_prefix("http://")?.split_once('/')?;
    let mut s = TcpStream::connect_timeout(&host.parse().ok()?, Duration::from_millis(500)).ok()?;
    s.set_read_timeout(Some(Duration::from_secs(2))).ok()?;
    write!(s, "GET /{path}state HTTP/1.1\r\n\r\n").ok()?;
    let mut answer = String::new();
    s.read_to_string(&mut answer).ok()?;
    answer.starts_with("HTTP/1.1 200").then_some(url)
}

pub fn run(open: bool, mod_files: Option<PathBuf>) -> Result<(), String> {
    let e = |e: io::Error| e.to_string();
    let config = config_dir();
    fs::create_dir_all(&config).map_err(e)?;
    if let Some(url) = existing(&config.join("page")) {
        println!("The launcher is already open: {url}");
        if open {
            browse(&url);
        }
        return Ok(());
    }
    let mut settings = Settings::default();
    if let Ok(t) = fs::read_to_string(config.join("settings")) {
        settings = parse(&form(&t), &settings);
    }
    let beside = std::env::current_exe().map_err(e)?.with_file_name("mod");
    let app = App { settings, session: None, message: String::new(), mod_files: mod_files.unwrap_or(beside), config: config.clone(), seen: Instant::now() };
    let app = Arc::new(Mutex::new(app));

    let listener = TcpListener::bind("127.0.0.1:0").map_err(e)?;
    let key: String = (0..2).map(|_| format!("{:016x}", RandomState::new().build_hasher().finish())).collect();
    let url = format!("http://{}/{key}/", listener.local_addr().map_err(e)?);
    private(&config.join("page"), &url).map_err(e)?;
    println!("Launcher: {url}\nKeep this window open while you play.");
    if open {
        browse(&url);
    }
    let web = app.clone();
    thread::spawn(move || {
        for s in listener.incoming().flatten() {
            let (key, web) = (key.clone(), web.clone());
            thread::spawn(move || handle(s, &key, &web));
        }
    });
    loop {
        thread::sleep(Duration::from_millis(250));
        let mut a = app.lock().unwrap();
        if a.session.as_mut().is_some_and(|s| !s.tick()) {
            a.message = a.session.take().and_then(|s| s.problem.clone()).unwrap_or_default();
            a.seen = Instant::now();
        }
        if a.session.is_none() && a.seen.elapsed() > IDLE {
            let _ = fs::remove_file(config.join("page"));
            return Ok(());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn settings_survive_saving() {
        let mut s = Settings { password: "a&b=c %é".into(), game: r"C:\Games\FF VI".into(), online: true, ..Settings::default() };
        s.players = vec![Player { name: "ティナ + \"Locke\"".into(), monitor: 2, pad: -1 }];
        let text: Vec<String> = fields(&s).iter().map(|(k, v)| format!("{}={}", escape(k), escape(v))).collect();
        assert_eq!(parse(&form(&text.join("&")), &Settings::default()), s);
    }

    #[test]
    fn odd_input_is_safe() {
        assert_eq!(unescape("%"), "%");
        assert_eq!(unescape("%4"), "%4");
        assert_eq!(unescape("a%zzb+c"), "a%zzb c");
        assert_eq!(json("\"\\\n<"), "\"\\\"\\\\\\u000a<\"");
        assert_eq!(parse(&form("players=99"), &Settings::default()).players.len(), 4);
    }
}
