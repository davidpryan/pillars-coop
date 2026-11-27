# Tests

None of these need the game running. They cover the network layer and the list of
game members the mod depends on. They do not cover anything that happens inside the game;
for that, use the "Run self-test" button in the F7 panel.

Built and run with Mono (`mcs`, `mono`) on Linux; they also build with the .NET Framework
compiler on Windows.

```
mcs -out:LoopTest.exe  LoopTest.cs  ../Shared/Protocol.cs && mono LoopTest.exe
mcs -out:ChaosTest.exe ChaosTest.cs ../Shared/Protocol.cs && mono ChaosTest.exe
mcs -out:CompatTest.exe CompatTest.cs && mono CompatTest.exe "<game dir>/PillarsOfEternityII_Data/Managed" ../Compatibility.cs
```

- **LoopTest**: host listener and guest sender over localhost: parsing, invites, ping,
  rate limiting, wrong code / wrong seat / occupied seat, auto-release of a silent guest,
  malformed and oversized datagrams, clean stop and restart.
- **ChaosTest**: the same link through a relay that drops, duplicates, delays and reorders
  datagrams (method from the Co-op Anything playbook, network-chaos-testing). Asserts no
  stuck button, no click applied twice, clicks land where made, latest position wins.
- **CompatTest**: every type and member named in `Compatibility.cs` exists in a given
  `Assembly-CSharp.dll`. Reads metadata only; no game code runs.

- **installer/run.sh**: runs the installer's PowerShell body against fake Steam libraries:
  first install, second run, update over an older version, uninstall back to a byte-identical
  folder, pre-existing BepInEx with another mod, and every refusal (32-bit game, wrong
  download hash, game running, foreign loader, damaged plugin, game not found). Needs
  PowerShell 7 and the official BepInEx zip:
  `installer/run.sh <pwsh> ../release <BepInEx zip> <any other zip>`

Last run 2026-11-27: installer 28 passed (PowerShell 7.4.6 on Linux; not run on Windows); LoopTest 38 passed, 1 skipped (busy-port check cannot run on Linux);
ChaosTest 24 passed; CompatTest 38 lookups, 0 missing.
