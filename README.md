# Shared Control for Pillars of Eternity II: Deadfire

Repository: https://github.com/davidpryan/pillars-coop

Splits the party between 2–4 players and gives remote players a mouse pointer of
their own. The game stays single-player: one person hosts and runs the game,
everyone else watches a stream of it. This is shared-screen co-op, not two
copies of the game kept in sync.

**Status: version 0.3.0. The network part is tested, including on a bad
connection. Nothing has been run inside the game yet.** The mod now carries a
self-test that checks itself inside your game in a few seconds; run it first.

The mod changes nothing on disk except its own config file. Removing the DLL
removes the mod.

## Download

Everything a player needs is in the [`release`](release) folder of this
repository:

| File | For |
| --- | --- |
| `Install-SharedControl.bat` | Host: installs or removes the mod |
| `SharedControl.dll` | Host: the mod itself (keep it next to the `.bat`) |
| `SharedPointer.exe` | Each guest |

## How this was made

This project follows the
[Co-op Anything](https://github.com/cranebeaker/coop-anything) playbook for
adding co-op to single-player games. Its rules for the work are in
[AGENTS.md](https://github.com/cranebeaker/coop-anything/blob/main/AGENTS.md);
[docs/NOTES.md](docs/NOTES.md) records how each rule was met here and which
could not be. Anyone, person or agent, continuing this project should start
with [AGENTS.md](AGENTS.md) in this repository.

## Before the first run

Copy your save folder somewhere safe (usually
`%USERPROFILE%\Saved Games\Pillars of Eternity II`).

## What each person needs

| Who | Needs |
| --- | --- |
| Host | The game on Windows (64-bit), `Install-SharedControl.bat` and `SharedControl.dll` in one folder |
| Guest | Windows, `SharedPointer.exe`, and any stream of the host's screen |

Host and guests must use files from the same release.

## Host: install and check

1. Close the game. Download `Install-SharedControl.bat` and
   `SharedControl.dll` from [`release`](release) into the same folder and
   double-click the `.bat`. Windows may show "Windows
   protected your PC": choose **More info**, then **Run anyway**.
2. Choose **1 Install or update**. The installer:
   - finds the game (Steam or GOG; otherwise it asks for the folder);
   - installs the BepInEx mod loader if missing, after asking: one fixed
     official release, checked against a known fingerprint before unpacking;
   - copies the mod in, keeping a backup of any older copy;
   - offers to add a firewall rule so guests can connect (Windows asks for
     administrator approval; you can say no).
   It writes only inside the game folder and never touches saves. Running it
   again updates; **2 Uninstall** undoes everything it did.
3. Start the game, load a save, press **F7**.
4. Tick **Accept guests**. If you skipped the firewall rule and Windows asks,
   choose **Allow**. That question can hide behind the game (Alt+Tab to look),
   and a cancelled question blocks guests until you remove the block in
   Windows Security > Firewall > Allow an app.
5. Press **Run self-test**, outside combat, and keep your hands off the mouse
   for five seconds. Every line should say PASS. A character may take a step.
   If a line says FAIL, send that line; it says what went wrong.

## Host: start a session

1. In the F7 panel, assign each character to a player or leave it shared.
2. Press **Copy invite** next to a guest's name and paste it to them in a
   private chat. One invite per guest. The invite is a password for the session.
3. Stream your screen to the guests (see "The stream").
4. Press **F9** to start owned play. Until then everyone can click anything.

The panel shows each guest's state: connected or waiting, ping, updates per
second, whether their pointer is over the stream, and what their last click did.

## Guest: join

1. Copy the invite the host sent you.
2. Run `SharedPointer.exe`. It finds the invite on your clipboard and asks to
   use it. Windows may warn about an unknown program; the source is included
   if you would rather build it yourself.
3. Open the host's stream and click on it. Parsec, Steam Remote Play, Moonlight
   and Discord windows are recognised automatically. For anything else, press
   **Ctrl+Shift+F8** while the stream window is in front.
4. Move the mouse over the stream. Your coloured pointer appears in the game.

If your pointer is offset from your real cursor, mark the game picture once:
mouse on its top-left corner, **Ctrl+Shift+F9**; mouse on its bottom-right
corner, **Ctrl+Shift+F10**. This is remembered, and survives moving or resizing
the window. Full-screen streams normally need no marking.

## The stream

The companion app carries the guests' input, so the stream only has to show the
picture.

- **The stream must not also send the guest's mouse to the host**, or the guest
  drags the host's real cursor around. In Parsec or Steam Remote Play Together,
  switch off that guest's mouse and keyboard input if the app offers it.
  Otherwise use a view-only stream such as a Discord screen share.
- Lower delay is better. Guests see their pointer in the game slightly late.

## Reaching the host

Guests send to the host on **UDP port 47584**. The invite lists every address
of the host's PC, and the guest app tries them all.

- Easiest: everyone joins the same virtual network (Tailscale, ZeroTier or
  similar). Nothing else to set up.
- Or: forward UDP port 47584 on the host's router, and put the host's public
  address into `PublicAddress` in the config file so invites include it.

## How it plays

- Pointers move freely for everyone at all times.
- **Clicks take turns.** A guest's click moves the host's real cursor to the
  guest's pointer for a fraction of a second, clicks, and puts it back. The
  host's mouse is held still for that moment. Two players cannot drag at once.
- **Clicking takes control.** Whoever clicks becomes the active player and can
  only select their own characters. Each player's selection is remembered.
- **The interface shows whoever clicked last.** When control passes to a guest,
  their first click on the interface only brings up their own action bar, and
  a note "your turn - click again" appears at their pointer. The host has no
  such guard: check the banner before clicking an ability.
- A ring in the player's colour shows where each guest click landed.
- Guests can press **Space** (pause) and **Tab**. Add more with `AllowedKeys`
  on the host and `keys` in the guest's `SharedPointer.ini`.
- The camera is shared and the host moves it.
- Turn-based mode: control follows the turn order, and guest clicks are ignored
  during another player's turn.

## Keys (host)

| Key | What it does |
| --- | --- |
| F7 | Panel: assign characters, invites, guest status, self-test |
| F9 / F10 / F11 | Player 1 / 2 / 3 takes control by hand |
| F6 | Everyone: no restrictions, clicks no longer pass control (for travelling) |

Pressing your own key again selects all of your characters. Hotkeys, names and
every switch are in `BepInEx\config\sharedcontrol.deadfire.cfg`.

## Limits

- Remote pointers need Windows on both ends.
- One camera, one interface, one real cursor: turn-taking made smooth, not two
  independent players.
- On a very bad connection some guest clicks are dropped. They are never
  doubled and never stick.
- Pets, animal companions and summons belong to their master's owner.
- Ownership is stored by character name, so two hired adventurers with the same
  name share an owner.
- The invite and session code travel unencrypted. They keep strangers out; they
  are not strong security. Untick **Accept guests** when you are not playing.

## If it does not work

| What you see | What it means |
| --- | --- |
| Panel says the game build is not supported | Your game version lacks something the mod calls. The mod stays off and changes nothing. Send the `Game identity` and error lines from `BepInEx\LogOutput.log`. |
| F7 does nothing | BepInEx is not loading (wrong folder, or 32-bit build), or F7 is bound to something in the game. |
| Guest stuck on "Waiting for the host" | **Accept guests** is off, the firewall question was cancelled, or the address is not reachable (no shared virtual network, no forwarded port). |
| Guest says the code was rejected | Old invite. Copy a new one. |
| Guest says the host runs a different version | Use the two files from the same release. |
| Pointer shows but clicks do nothing | The game window must be in front on the host's PC. The panel's "last:" note says why a click was ignored. |
| Clicks land beside the pointer | Guest: mark the picture corners. Host: run the self-test; it measures the offset. |

## Installing by hand instead

Install BepInEx 5 (x64, 5.4.23 recommended) into the game folder, start the
game once, quit, and copy `SharedControl.dll` into `BepInEx\plugins\`.

## What has and has not been tested

- **Tested without the game:** the network link (38 checks), the same link on
  a bad connection (24 checks), the list of game functions the mod relies on
  (38 of 38 present in the build it was compiled against), and the installer's
  logic against fake game folders (28 checks: install, update, uninstall back
  to a byte-identical folder, and every refusal leaving the folder untouched).
- **Not tested:** anything inside the running game; the installer on real
  Windows (its start-up line, the Steam and GOG registry lookups and the
  firewall step ran nowhere yet; the rest ran under PowerShell 7 on Linux,
  while Windows uses PowerShell 5.1).

## Tests and source

This repository holds all source, the tests with their last results
([tests/README.md](tests/README.md)), the working notes
([docs/NOTES.md](docs/NOTES.md)) and a write-up in the playbook's format
([docs/WRITEUP.md](docs/WRITEUP.md)).

Build the plugin (needs the .NET SDK 6 or later, and the game with BepInEx):

```
dotnet build -c Release -p:GameDir="C:\path\to\Pillars of Eternity II"
```

Build the companion (any Windows PC, nothing to install), from `Companion`:

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /out:SharedPointer.exe SharedPointer.cs ..\Shared\Protocol.cs
```
