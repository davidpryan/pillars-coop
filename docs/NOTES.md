# Pillars of Eternity II: Deadfire, working notes

Project repository: https://github.com/davidpryan/pillars-coop

Written in the format the [Co-op Anything](https://github.com/cranebeaker/coop-anything)
playbook asks for (read at commit 836ec31), following its
[AGENTS.md](https://github.com/cranebeaker/coop-anything/blob/main/AGENTS.md). Rule numbers
below refer to that file. By the owner's decision nothing has been sent back to the
playbook repository.

## Game identity

| | |
|---|---|
| Owner's copy | **unknown**: store, version and hashes not recorded yet. The plugin writes them to `BepInEx/LogOutput.log` at start-up ("Game identity: ..."). |
| Reference build used to compile | `Assembly-CSharp.dll`, SHA-256 `70c1d7020947973cf7199bbbae5aa732643193f2b1b8f49b97ba5102950210c3` |
| Where the reference came from | The `bin/Debug` folder of the public mod repo `Dajo321/Deadfire-Full-Respec`. It is **not** from the owner's install, and its store and patch number are **unknown**. |
| Engine | Unity, Mono scripting backend (game code in `Assembly-CSharp.dll`). Unity version **unknown** (not read). |
| OS | Windows assumed for host and guests. |

## Triage (playbook/triage.md)

1. **Which game:** Deadfire (2018). Owner's store and build unknown.
2. **Already done?** No entry in the playbook's `DIRECTORY.md` or `games/` at commit 836ec31.
   Not found by: one web search ("Pillars of Eternity 2 Deadfire co-op multiplayer mod");
   four GitHub repository searches ("deadfire multiplayer", "deadfire coop", "pillars of
   eternity multiplayer mod", "pillars eternity co-op"). **Not checked:** Nexus Mods search,
   ModDB, the game's Discord, forks and non-default branches, and the playbook repo's open
   issues and pull requests (the session could not list them without using the owner's
   GitHub account).
3. **Engine family:** Unity/Mono with BepInEx 5; other Deadfire BepInEx mods exist.
4. **Source:** C# that decompiles; no script source needed.
5. **Shipped multiplayer:** none found. The reference assembly has no references to
   `UnityEngine.Networking`, Photon or LiteNetLib (text search of the disassembly). It does
   reference Steamworks and GOG Galaxy; what they are used for was not examined.
6. **Shipping:** the mod is one plugin DLL and one guest program; no game files are shipped.
   No anti-cheat was seen; not specifically checked.

## Decision that is still the owner's

The playbook describes networked co-op: each player runs the game and the mod keeps the
copies in sync. What exists here is a different, much smaller thing: **one** copy of the
game, streamed, with the party split between players and remote mouse pointers. It was
chosen in conversation before the playbook was read. Networked co-op for this game would be
the playbook's "closed binary, no multiplayer" case, with no existing framework found.

## Observations (seen directly)

- Every selection goes through `PartyManager.SelectPartyMember(PartyMember)`: it is the only
  method that adds to `m_selectedPartyMembers` (one `Add` call site in the disassembly), and
  click-select, drag-select, select-all and `EnsurePartyMemberSelected` all call it.
- `InGameUIManager.MouseOverUI` is recomputed every frame from a UI raycast in `OnyxUpdate`.
- Turn-based mode is `Game.TacticalModeManager` (`IsTacticalModeEnabled`,
  `IsInTacticalCombat()`, `WhoseTurn`).
- The reference assembly targets mscorlib 2.0.0.0 (.NET 3.5 profile).
- All 38 type and member lookups in `Compatibility.cs` resolve against the reference assembly.

## Derived (follows from the above, not run in the game)

- A Harmony prefix on that one method is enough to restrict who can be selected.
- Three frames after moving the cursor are enough for `MouseOverUI` to be current.

## Guesses (not verified)

- Windows delivers `mouse_event` clicks and `SetCursorPos` moves to this game the same as
  real input.
- The game's window is not a console window class (the only classes the mod refuses).
- Unity immediate-mode GUI (`OnGUI`) is drawn in this game (other Deadfire mods use it).
- The game's runtime has `System.Net.NetworkInformation`; if not, invites fall back to
  host-name lookup.
- Default hotkeys F6, F7, F9, F10, F11 do not clash with the game's own bindings.
- Stream viewers' process names: `parsecd`, `streaming_client`, `moonlight`, `discord`.

## Unknowns

- Whether anything works inside the running game. **No in-game check has been run.**
- Behaviour with a controller, on the Microsoft Store build, on Linux/Proton, on macOS.
- Whether scripted scenes other than cutscenes need a selection the filter would refuse.
- Whether Parsec and Steam Remote Play can switch off a guest's mouse input per guest.

## Checks that actually ran (2026-11-27, in a Linux sandbox, no game present)

- LoopTest: 38 passed, 1 skipped.
- ChaosTest: 24 passed. Clicks delivered: 60/60 clean, 60/60 at 2% loss, 60/60 at 10% loss
  with reordering, 48-54/60 at 30% loss with up to 300 ms delay (lost clicks are dropped,
  never doubled or stuck).
- CompatTest: 38 lookups, 0 missing, against the reference assembly.
- Installer: 28 passed (see tests/README.md).
- Both programs compile without warnings (`mcs`, warning level 4); the plugin against the
  .NET 2.0 reference assemblies.

## Playbook rules that could not be met here

- **Rule 2 (test copy of the install)** and **phase 6 (automated tests with real game
  clients):** the session has no access to the game. The in-game self-test is the
  substitute; it has not been executed yet.
- **"First, every session" (check issues and PRs):** the playbook repository's issues and
  pull requests could not be listed from the session. Still not checked.
- **Phase 7 (one install file):** shipped as `Install-SharedControl.bat` after the owner
  approved installing PowerShell in the sandbox. 28 checks passed against fake Steam
  libraries under PowerShell 7.4.6 on Linux. **Not run on Windows:** the batch start-up
  line, registry lookups, the firewall step, and Windows PowerShell 5.1 itself.
- **Phase 8 (send it back):** the owner decided nothing is to be sent back.

## Sources

- Playbook: https://github.com/cranebeaker/coop-anything (methods.md, networking.md,
  network-chaos-testing.md, shipping-to-players.md, automated-qa via AGENTS.md rule 11).
- Reference assemblies: https://github.com/Dajo321/Deadfire-Full-Respec
- BepInEx 5.4.23.5: https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.5
  (`BepInEx_win_x64_5.4.23.5.zip`, SHA-256
  `82f9878551030f54657792c0740d9d51a09500eeae1fba21106b0c441e6732c4`, hashed from the
  download on 2026-11-27).
- "No multiplayer mod": https://playco-opgame.com/pillars-of-eternity-ii-deadfire/
