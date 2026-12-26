//! Finds the Steam copy of the game, and the Proton build that runs it on Linux.
use std::path::{Path, PathBuf};
use std::process::Command;

pub const APP: &str = "1173820";
pub const EXE: &str = "FINAL FANTASY VI.exe";

/// Values of every `"key"  "value"` line for this key in a Steam .vdf file.
fn vdf(text: &str, key: &str) -> Vec<String> {
    let parts = |l: &str| l.split('"').map(str::to_string).collect::<Vec<_>>();
    text.lines().map(parts).filter(|p| p.len() >= 4 && p[1] == key).map(|p| p[3].replace("\\\\", "\\")).collect()
}

/// The value in the output of `reg query`, which may contain spaces.
fn registry_value(text: &str) -> Option<String> {
    Some(text.lines().find_map(|l| l.split_once("REG_SZ"))?.1.trim().to_string())
}

pub fn roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    if cfg!(windows) {
        // Steam notes where it is installed; the usual folders are only a fallback.
        let asked = Command::new("reg").args(["query", r"HKCU\Software\Valve\Steam", "/v", "SteamPath"]).output();
        roots.extend(asked.ok().and_then(|o| registry_value(&String::from_utf8_lossy(&o.stdout))).map(PathBuf::from));
        for v in ["ProgramFiles(x86)", "ProgramFiles"] {
            roots.extend(std::env::var_os(v).map(|p| PathBuf::from(p).join("Steam")));
        }
    } else if let Some(home) = std::env::var_os("HOME").map(PathBuf::from) {
        roots.push(home.join(".local/share/Steam"));
        roots.push(home.join(".steam/steam"));
        roots.push(home.join(".var/app/com.valvesoftware.Steam/.local/share/Steam"));
    }
    roots.retain(|r| r.join("steamapps").is_dir());
    roots
}

pub fn find_game(roots: &[PathBuf]) -> Option<PathBuf> {
    for root in roots {
        let text = std::fs::read_to_string(root.join("steamapps/libraryfolders.vdf")).unwrap_or_default();
        let libraries = vdf(&text, "path").into_iter().map(PathBuf::from).chain([root.clone()]);
        for apps in libraries.map(|l| l.join("steamapps")) {
            let Ok(m) = std::fs::read_to_string(apps.join(format!("appmanifest_{APP}.acf"))) else { continue };
            let dir = vdf(&m, "installdir").first().map(|d| apps.join("common").join(d));
            if let Some(d) = dir.filter(|d| d.join(EXE).is_file()) {
                return Some(d);
            }
        }
    }
    None
}

/// Proton records which build made a prefix: a path inside that build is in config_info.
pub fn find_proton(prefix: &Path) -> Option<PathBuf> {
    let info = std::fs::read_to_string(prefix.join("config_info")).ok()?;
    let inside = info.lines().find(|l| l.contains("/files/"))?;
    let proton = Path::new(inside.split("/files/").next()?).join("proton");
    proton.is_file().then_some(proton)
}

/// Where Steam keeps the Windows environment for a game in one of its libraries.
pub fn default_prefix(game: &Path) -> Option<PathBuf> {
    Some(game.parent()?.parent()?.join("compatdata").join(APP))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_steam_path_from_registry_output() {
        let text = "\r\nHKEY_CURRENT_USER\\Software\\Valve\\Steam\r\n    SteamPath    REG_SZ    d:/my games/steam\r\n\r\n";
        assert_eq!(registry_value(text).as_deref(), Some("d:/my games/steam"));
        assert_eq!(registry_value("ERROR: not found"), None);
    }

    #[test]
    fn finds_game_in_second_library() {
        let t = std::env::temp_dir().join(format!("ffvi-coop-test-{}", std::process::id()));
        let (steam, lib) = (t.join("Steam"), t.join("My Games"));
        let dir = lib.join("steamapps/common/FF VI");
        std::fs::create_dir_all(steam.join("steamapps")).unwrap();
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join(EXE), "").unwrap();
        std::fs::write(lib.join(format!("steamapps/appmanifest_{APP}.acf")), "\"AppState\"\n{\n\t\"installdir\"\t\t\"FF VI\"\n}\n").unwrap();
        let folders = format!("\"0\"\n{{\n\t\"path\"\t\t\"{}\"\n}}\n", lib.display().to_string().replace('\\', "\\\\"));
        std::fs::write(steam.join("steamapps/libraryfolders.vdf"), folders).unwrap();
        assert_eq!(find_game(&[steam]), Some(dir));
        std::fs::remove_dir_all(t).unwrap();
    }
}
