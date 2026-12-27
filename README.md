# FFVI Co-op

Local split-screen and online co-op for **FINAL FANTASY VI Pixel Remaster** on Steam.

![Two players in one room; one has just opened a chest](docs/split-screen.jpg)

Each player gets their own window and controller. You see each other walk around, and you share story
progress, chests, items, gil, espers and party members. **Boss battles are fought together**, and
ordinary battles can be too. You can all play the same party, or **split the characters between you**.

| | |
| --- | --- |
| Linux (Steam with Proton) | Works, tested with Proton 10 |
| Steam Deck and Bazzite | New. There is an [install script](#steam-deck-and-bazzite), not yet tried on a real Deck |
| Windows 10 and 11 | New. The launcher is tested on Windows; playing has only been tested through Proton |
| Mac | Untested; would need CrossOver |

This is an early version. It is a fan project, not affiliated with Square Enix. Every computer needs
its own Steam copy of the game.

## Install

1. In Steam, start FINAL FANTASY VI once and close it again.
2. Download the file for your system from the
   [Releases page](https://github.com/Arynem/ffvi-coop/releases) and unpack it anywhere outside the
   game's folder.
3. Start the launcher. It opens as a page in your browser that only your computer can reach.

   - **Windows** (`ffvi-coop-windows-x64.zip`): right-click the file, choose **Extract All**, then
     open `ffvi-coop.exe`. Windows may warn about an unknown publisher, because the program isn't
     signed: choose **More info**, then **Run anyway**. Keep the black window open while you play,
     and have Steam running.
   - **Linux** (`ffvi-coop-linux-x64.tar.gz`):

     ```bash
     tar xzf ffvi-coop-linux-x64.tar.gz
     ```

     ```bash
     ./ffvi-coop/ffvi-coop
     ```

4. The launcher finds your Steam copy by itself. If it doesn't, enter the game's folder. Then press
   **Install mod**.

   ![The Install mod button](docs/install.png)

### Steam Deck and Bazzite

This installs the launcher and adds **FFVI Co-op** to your Steam library, so it opens from Game Mode too.

1. In Steam, start FINAL FANTASY VI once and close it again.
2. Switch to Desktop Mode, make sure Steam is running, open **Konsole** (or another terminal) and enter:

   ```bash
   curl -fsSL https://raw.githubusercontent.com/Arynem/ffvi-coop/main/install-steam.sh | bash
   ```

3. Open **FFVI Co-op** from your Steam library and press **Install mod**.

- To update, enter the same line again, then press **Update mod** in the launcher.
- The launcher is a page in a web browser. If you have none, the script offers to install Firefox.
- In Game Mode, the launcher and all players' windows share the screen on a small desktop of their own, so split screen
  works there too. This needs KDE's window manager, which SteamOS and Bazzite's KDE version have. Without it, only one
  window shows at a time, so use Desktop Mode for split screen.
- To click in the launcher in Game Mode, use the touchscreen, or choose a controller layout with a mouse.
- To take the launcher away again, first press **Remove mod** in it, then enter:

   ```bash
   curl -fsSL https://raw.githubusercontent.com/Arynem/ffvi-coop/main/install-steam.sh | bash -s -- --remove
   ```

## Play on one computer

1. List the players. For each one, choose a monitor and how they play: a controller (**Press a
   button** asks each player in turn) or the keyboard.

   ![The launcher with two players](docs/launcher.png)

2. Press **Play**. The first start after installing takes longer, up to a few minutes, and needs the
   internet once: the mod loader downloads files that match the game.
3. When a window asks for it, press a button on your controller, or click the window and press Enter
   to use the keyboard.
4. In the first window, the host loads a save as usual. Everyone else joins by themselves once the
   host is walking around.

With several monitors, everyone gets a whole screen:

![Two players on two monitors](docs/two-monitors.jpg)

While you play, the launcher can add players, close windows and move them to another monitor.
**End game** closes everything.

![The launcher during a game](docs/playing.png)

## Characters

The host chooses under **Characters** in the launcher:

| Setting | What happens |
| --- | --- |
| Same for everyone (default) | Each player has their own copy of every character, with their own party and gear |
| Separate | Each character walks with one player at a time. Their level, spells and gear go with them |

With separate characters, everyone starts with a fair share. To change your party, press **LT** on a
controller or **P** on the keyboard while you walk around:

![The party screen: who walks with whom, and who is free](docs/party.jpg)

- Pick someone who is **free** to add them, or someone who is with you to let them go. If your party is full, or it
  is your last character, you choose who to swap with.
- Someone who walks with another player has to be let go there first.
- Whatever a character wears stays on them when they change hands.
- The game's own party screens work too, but you only get those who are free or already yours.
- New party members go to a player who has nobody, or else to the smallest party. While there are fewer characters than players,
  as in the beginning, those without one play a copy.
- Where the story has you lead several parties, you can use anyone until that part is over.

Your party has at most four characters, and it can be as small as one, so this works best with **Everything** under
**Ordinary battles**.

## Boss battles

When someone runs into a boss, everyone is pulled into the same fight, each with their own party and
gear.

![Two parties fighting one boss; a hit by one player shows on both screens](docs/boss.jpg)

- The boss has one HP total that everybody wears down. By default it grows with the number of
  players. The host can change this under **Boss battles** in the launcher: normal HP, or separate
  fights.
- The others' hits show up on the boss, and the top left corner shows how they are doing.
- **Helping spells reach the other parties.** What is cast on the whole party helps every party: Hastega, Curaga on
  everyone, Mighty Guard or an esper's blessing. A Cure, Raise, Phoenix Down or Esuna on one character
  also helps whoever needs it most in each other party. Haste or Protect on one character stays with
  that character.
- If your party falls, you wait while the others fight on, or until someone revives you. If anyone wins, everyone wins, and a fallen
  party gets up with 1 HP.
- If everyone falls, only the player who ran into the boss gets a game over. The others return to
  where they were with 1 HP. If that player is the host, everyone moves to the save the host loads.
- Someone who is busy, for example in another battle, joins as soon as they are free.
- Gil and items the boss drops count once and are shared afterwards.

## Ordinary battles

The host chooses under **Ordinary battles** in the launcher:

| Setting | What happens |
| --- | --- |
| Everything | Everyone joins every battle, wherever they are |
| Nearby | Players on the same map within about one screen join. Walking up to a fight joins it too |
| Off (default) | Everyone fights their own |

They work like boss battles, except that enemies keep their normal HP, and if the player who ran into
the enemies runs away, the others can finish the fight. Whoever is pulled in gets a fresh stretch of
steps before their own next random battle.

Nobody is pulled out of a story scene, a conversation, a menu or a shop. The game tells you that a fight
is on, and you join once you're done.

### When you're in different places

- Story progress, items and new party members are shared wherever you are. If someone leaves the party, you keep
  the rest of your own line-up.
- Where the story splits you into several parties, each player leads their own. What others do elsewhere
  doesn't change them.
- When one player gets an airship, everyone gets one, parked where the first player lands.
- When the world changes for one player, it changes for everyone: you all wake up in the same place.

## Chat

Press **T** on the keyboard to write to the other players, **Enter** to send it and **Esc** to drop it. It works
anywhere, also in battles and menus. The game doesn't stop while you write, but your character ignores your keys and
your controller until you're done.

On one computer, the keyboard goes to the window you clicked last. Players with a controller can click their own
window and write there too.

## Play online

**Host:** tick **Let other computers join**, choose a password and press **Play**.

![Hosting for other computers](docs/online.png)

**Friends:** install the mod on their own computer, choose **Join someone else's game**, enter the
address and password from the host, and press **Join**.

- On the same home network, the launcher shows the address to give out.
- Over the internet, the host forwards TCP port 7994 on their router, or everyone uses a VPN such as
  Tailscale.
- The connection is **not encrypted**, and that includes the password. Don't use one you use elsewhere.

Online play has been tested between two copies on one computer, not yet between two computers.

## Saves

- Co-op starts from a **copy** of your saves. Your solo saves are never changed.
- **Only the host saves and loads.** For everyone else, Quick Save, Save and Load are greyed out in the menu.
- Each guest's place and gear is kept with the host's save under their name, so use the same name every time.
  New players start where the host is.
- A guest who gets a game over comes back where the host is, with their own party and gear.
- What guests do counts too: doors they open, story they play and chests they find are in the host's next save.
- Anything after the host's last save is lost when the host quits.
- If the host loads another save, everyone moves to it.
- Co-op saves are in `Documents/My Games/FINAL FANTASY VI PR/coop` and are not uploaded to Steam Cloud.

## Known limits

- Two windows side by side on one monitor have borders, because the game keeps its 16:9 picture.
- A story scene plays only for the player who triggers it. The others get its result.
- In boss battles only the enemies' HP is shared. Each player's copy of the boss takes its own turns,
  and effects such as Slow or Poison only count in the copy where they were cast.
- Bosses are tested with a handful of the game's boss fights, not all of them.
- With the same characters for everyone, two players can each wear a copy of the same item.
- On Windows, please report whether it works: nobody has played with it there yet.
- Four players at once and controllers that aren't Xbox-compatible are untested.

## If something goes wrong

| Problem | Try |
| --- | --- |
| "Window 1 closed straight away" | Close the game if it is already running from Steam |
| "is not a Proton prefix" | Start the game from Steam once, then try again |
| A guest keeps waiting | The host must be walking around, not in a battle or menu |
| A controller stopped working | Plug it back in, wait about five seconds and press a button |
| Anything else | See `BepInEx/LogOutput.log` in the game's folder |

## Remove

Press **Remove mod** in the launcher. Your co-op saves stay where they are.

## Build it yourself

The launcher and server are Rust with no dependencies: `cargo build --release`, `cargo test`.

The plugin (C#) compiles against files that only exist in a game folder where BepInEx has run once, so
it needs a build folder, given as `FFVI_TEST_DIR`, containing:

- `game/`: a copy of the game with BepInEx 6.0.0-pre.2 (Unity.IL2CPP, win-x64), started once
- `bepinex-unpacked/`: the same BepInEx download, unpacked
- `dotnet/`: the .NET 8 SDK

Then `plugin/build.sh OUT_DIR` builds the plugin, `plugin/test.sh` tests the window layout, and
`./package.sh` puts the Linux download together in `dist/`. GitHub builds and tests the Windows
launcher after each change; pass its `ffvi-coop.exe` to `package.sh` to get the Windows download too.

`ffvi-coop serve` runs only the server, for a computer nobody plays on. The launcher always hosts its
own, so this is only for experiments so far.

## Licenses

The download includes BepInEx and other open-source software; see [licenses](licenses/README.md).
