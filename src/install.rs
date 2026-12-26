//! Puts the mod into a game folder and takes it out again, touching only its own files.
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

const LIST: &str = "ffvi-coop-files.txt";
const PLUGIN: &str = "BepInEx/plugins/FfviCoop.dll";
/// Made by BepInEx itself while running.
const GENERATED: [&str; 6] =
    ["BepInEx/interop", "BepInEx/unity-libs", "BepInEx/cache", "BepInEx/patchers", "BepInEx/config/ffvi.coop.cfg", "BepInEx/ErrorLog.log"];

pub fn installed(game: &Path) -> bool {
    game.join(PLUGIN).is_file()
}

/// True once BepInEx has finished its slow first start.
pub fn prepared(game: &Path) -> bool {
    game.join("BepInEx/interop/assembly-hash.txt").is_file()
}

/// Installed, but not the version that came with this launcher.
pub fn outdated(game: &Path, source: &Path) -> bool {
    let both = (fs::read(game.join(PLUGIN)), fs::read(source.join(PLUGIN)));
    matches!(both, (Ok(a), Ok(b)) if a != b)
}

fn files(root: &Path, at: &Path, out: &mut Vec<PathBuf>) -> io::Result<()> {
    for e in fs::read_dir(root.join(at))? {
        let e = e?;
        let p = at.join(e.file_name());
        if e.file_type()?.is_dir() {
            files(root, &p, out)?;
        } else {
            out.push(p);
        }
    }
    Ok(())
}

pub fn install(source: &Path, game: &Path) -> Result<(), String> {
    let e = |e: io::Error| e.to_string();
    if !source.join(PLUGIN).is_file() {
        return Err(format!("the mod's files are missing: expected them in {}", source.display()));
    }
    let mut all = Vec::new();
    files(source, Path::new(""), &mut all).map_err(e)?;
    let old = fs::read_to_string(game.join(LIST)).unwrap_or_default();
    // Someone else's BepInEx is left as it is; the plugin works with it.
    if old.is_empty() && game.join("BepInEx/core").is_dir() {
        all.retain(|f| f == Path::new(PLUGIN));
    } else if let Some(f) = all.iter().find(|f| game.join(f).exists() && !old.lines().any(|l| Path::new(l) == **f)) {
        return Err(format!("{} is already in the game folder and isn't ours: move it away first", f.display()));
    }
    // Written first, so an interrupted install can still be removed.
    let list: String = all.iter().map(|f| f.to_string_lossy().replace('\\', "/") + "\n").collect();
    fs::write(game.join(LIST), list).map_err(e)?;
    for f in &all {
        let to = game.join(f);
        fs::create_dir_all(to.parent().unwrap()).map_err(e)?;
        fs::copy(source.join(f), &to).map_err(|x| format!("cannot write {}: {x}", to.display()))?;
    }
    Ok(())
}

pub fn remove(game: &Path) -> Result<(), String> {
    let list = fs::read_to_string(game.join(LIST)).map_err(|_| "this copy of the mod was not installed by the launcher".to_string())?;
    let mut ours: Vec<PathBuf> = Vec::new();
    for l in list.lines().filter(|l| !l.is_empty()) {
        let p = PathBuf::from(l);
        // The list is a plain file anyone can edit: never let it reach outside the game folder.
        if !p.components().all(|c| matches!(c, std::path::Component::Normal(_))) {
            return Err(format!("{LIST} contains an unexpected path: {l}"));
        }
        ours.push(p);
    }
    let mut plugins = Vec::new();
    let _ = files(game, Path::new("BepInEx/plugins"), &mut plugins);
    let whole = ours.len() > 1 && plugins.iter().all(|p| ours.contains(p));
    if !whole {
        ours.retain(|f| f == Path::new(PLUGIN)); // other mods still need BepInEx
    }
    for f in &ours {
        match fs::remove_file(game.join(f)) {
            Err(e) if e.kind() != io::ErrorKind::NotFound => return Err(format!("cannot remove {}: {e} (is the game running?)", f.display())),
            _ => {}
        }
    }
    if whole {
        let logs = ["", ".1", ".2", ".3", ".4", ".5"].map(|n| format!("BepInEx/LogOutput{n}.log"));
        for g in GENERATED.into_iter().chain(logs.iter().map(String::as_str)) {
            let p = game.join(g);
            let _ = if p.is_dir() { fs::remove_dir_all(p) } else { fs::remove_file(p) };
        }
    }
    let mut dirs: Vec<&Path> = ours.iter().flat_map(|f| f.ancestors().skip(1)).filter(|d| !d.as_os_str().is_empty()).collect();
    dirs.sort_by_key(|d| std::cmp::Reverse(d.components().count()));
    dirs.iter().for_each(|d| drop(fs::remove_dir(game.join(d)))); // only succeeds on empty ones
    fs::remove_file(game.join(LIST)).map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tree(name: &str, fs_: &[&str]) -> PathBuf {
        let t = std::env::temp_dir().join(format!("ffvi-install-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&t);
        fs::create_dir_all(&t).unwrap();
        for f in fs_ {
            fs::create_dir_all(t.join(f).parent().unwrap()).unwrap();
            fs::write(t.join(f), f).unwrap();
        }
        t
    }

    fn all(p: &Path) -> Vec<PathBuf> {
        let mut v = Vec::new();
        files(p, Path::new(""), &mut v).unwrap();
        v.sort();
        v
    }

    #[test]
    fn removing_restores_the_game_folder() {
        let src = tree("a-src", &["winhttp.dll", "BepInEx/core/x.dll", PLUGIN]);
        let game = tree("a-game", &["game.exe", "data/a"]);
        let before = all(&game);
        install(&src, &game).unwrap();
        install(&src, &game).unwrap(); // updating works
        assert!(installed(&game) && !outdated(&game, &src));
        fs::create_dir_all(game.join("BepInEx/interop")).unwrap();
        fs::write(game.join("BepInEx/interop/assembly-hash.txt"), "").unwrap();
        fs::write(game.join("BepInEx/LogOutput.1.log"), "").unwrap();
        remove(&game).unwrap();
        assert_eq!(all(&game), before);
        assert!(!game.join("BepInEx").exists());
    }

    #[test]
    fn leaves_other_mods_alone() {
        let src = tree("b-src", &["winhttp.dll", "BepInEx/core/x.dll", PLUGIN]);
        let game = tree("b-game", &["winhttp.dll", "BepInEx/core/x.dll", "BepInEx/plugins/Other.dll"]);
        let before = all(&game);
        install(&src, &game).unwrap();
        remove(&game).unwrap();
        assert_eq!(all(&game), before);

        let clash = tree("b-clash", &["winhttp.dll"]);
        assert!(install(&src, &clash).is_err());
        assert_eq!(all(&clash).len(), 1);

        // A mod added to our BepInEx keeps it.
        let shared = tree("b-shared", &["game.exe"]);
        install(&src, &shared).unwrap();
        fs::write(shared.join("BepInEx/plugins/Other.dll"), "").unwrap();
        remove(&shared).unwrap();
        assert!(!installed(&shared) && shared.join("winhttp.dll").exists());
    }

    #[test]
    fn refuses_paths_outside_the_game() {
        let game = tree("c-game", &["game.exe"]);
        fs::write(game.join(LIST), "../../etc/passwd\n").unwrap();
        assert!(remove(&game).is_err());
    }
}
