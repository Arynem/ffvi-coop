use ffvi_coop::{server, ui};
use std::net::TcpListener;
use std::process::ExitCode;

const USAGE: &str = "\
ffvi-coop                opens the launcher
ffvi-coop --no-browser   the same, but only prints the page's address
ffvi-coop serve [--bind ADDR:PORT] [--password PW] [--max-players N]

serve runs only the server, for a computer that nobody plays on. It listens on
127.0.0.1:7994 (this computer only) unless told otherwise; use
--bind 0.0.0.0:7994 with a --password to accept other computers.
Traffic, including the password, is not encrypted.";

fn run() -> Result<(), String> {
    let mut args = std::env::args().skip(1).peekable();
    if args.next_if(|a| a == "serve").is_none() {
        let (mut open, mut files) = (true, None);
        while let Some(a) = args.next() {
            match a.as_str() {
                "--no-browser" => open = false,
                "--mod" => files = Some(args.next().ok_or("--mod needs a folder")?.into()),
                _ => return Err(USAGE.into()),
            }
        }
        return ui::run(open, files);
    }
    let (mut bind, mut cfg) = ("127.0.0.1:7994".to_string(), server::Config::default());
    while let Some(a) = args.next() {
        let mut val = || args.next().ok_or(format!("{a} needs a value"));
        match a.as_str() {
            "--bind" => bind = val()?,
            "--password" => cfg.password = val()?,
            "--max-players" => match val()?.parse() {
                Ok(n) if (1..=16).contains(&n) => cfg.max_players = n,
                _ => return Err("--max-players takes a number from 1 to 16".into()),
            },
            _ => return Err(format!("unknown argument {a:?}\n\n{USAGE}")),
        }
    }
    let l = TcpListener::bind(&bind).map_err(|e| format!("cannot listen on {bind}: {e}"))?;
    println!("listening on {}", l.local_addr().map_err(|e| e.to_string())?);
    server::serve(l, cfg).map_err(|e| e.to_string())
}

fn main() -> ExitCode {
    match run() {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("{e}");
            ExitCode::FAILURE
        }
    }
}
