//! Finds the Steam copy of the game, and the Proton build that runs it on Linux.
use std::path::{Path, PathBuf};

pub const APP: &str = "1173820";
pub const EXE: &str = "FINAL FANTASY VI.exe";

/// Values of every `"key"  "value"` line for this key in a Steam .vdf file.
fn vdf(text: &str, key: &str) -> Vec<String> {
    let parts = |l: &str| l.split('"').map(str::to_string).collect::<Vec<_>>();
    text.lines().map(parts).filter(|p| p.len() >= 4 && p[1] == key).map(|p| p[3].replace("\\\\", "\\")).collect()
}

pub fn roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    if cfg!(windows) {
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
