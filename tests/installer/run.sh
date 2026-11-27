#!/bin/bash
# Tests the installer's PowerShell body against a fake Steam library (no Windows, no real game).
# Usage: run.sh <pwsh> <release dir with the .bat and SharedControl.dll> <official BepInEx zip> <a different zip>
PWSH="$1"; REL="$2"; ZIP="$3"; BADZIP="$4"
W=$(mktemp -d); pass=0; fail=0
ok(){ if eval "$2"; then echo "PASS  $1"; pass=$((pass+1)); else echo "FAIL  $1"; fail=$((fail+1)); fi; }
tree(){ (cd "$1" && find . -type f -print0 | sort -z | xargs -0 sha256sum 2>/dev/null | sha256sum | cut -c1-16); }
fake_exe(){ python3 - "$1" "$2" <<'PY'
import struct,sys
machine = 0x8664 if sys.argv[2]=="x64" else 0x014c
b = bytearray(0x200); b[0:2]=b"MZ"; struct.pack_into("<i",b,0x3C,0x80); b[0x80:0x84]=b"PE\0\0"; struct.pack_into("<H",b,0x84,machine)
open(sys.argv[1],"wb").write(b)
PY
}
new_game(){ # $1 = steam root, $2 = arch ; echoes game dir
  local root="$1" lib="$1/second library"
  mkdir -p "$root/steamapps" "$lib/steamapps/common/Pillars of Eternity II/PillarsOfEternityII_Data/Managed" "$root/saves"
  printf '"libraryfolders"\n{\n\t"0"\n\t{\n\t\t"path"\t\t"%s"\n\t}\n\t"1"\n\t{\n\t\t"path"\t\t"%s"\n\t}\n}\n' "$root" "$lib" > "$root/steamapps/libraryfolders.vdf"
  printf '"AppState"\n{\n\t"appid"\t\t"560130"\n\t"installdir"\t\t"Pillars of Eternity II"\n}\n' > "$lib/steamapps/appmanifest_560130.acf"
  local g="$lib/steamapps/common/Pillars of Eternity II"
  fake_exe "$g/PillarsOfEternityII.exe" "$2"; echo "game code" > "$g/PillarsOfEternityII_Data/Managed/Assembly-CSharp.dll"; echo "save" > "$root/saves/save1.savegame"
  echo "$g"
}
run(){ # env assignments as args, then runs installer; output in $W/out.txt, exit code in $rc
  ( export SC_SELF="$REL/Install-SharedControl.bat" SC_YES=1 SC_TEST_NO_FIREWALL=1 SC_TEST_BEPINEX_ZIP="$ZIP"; for kv in "$@"; do export "$kv"; done
    "$PWSH" -NoLogo -NoProfile -Command 'Invoke-Expression ([IO.File]::ReadAllText($env:SC_SELF))' ) > "$W/out.txt" 2>&1; rc=$?; }
MODHASH=$(sha256sum "$REL/SharedControl.dll" | cut -d' ' -f1)

# 1. first install
S="$W/s1"; G=$(new_game "$S" x64); before=$(tree "$G"); saves=$(tree "$S/saves")
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"
ok "first install succeeds (finds the game in a second Steam library with spaces in its path)" '[ $rc -eq 0 ] && grep -q "Found the game (Steam)" "$W/out.txt"'
ok "BepInEx unpacked, loader files in place" '[ -f "$G/BepInEx/core/BepInEx.dll" ] && [ -f "$G/winhttp.dll" ] && [ -f "$G/doorstop_config.ini" ]'
ok "plugin installed and byte-identical" '[ "$(sha256sum "$G/BepInEx/plugins/SharedControl/SharedControl.dll" | cut -d" " -f1)" = "$MODHASH" ]'
ok "game exe and game code untouched" '[ "$(sha256sum "$G/PillarsOfEternityII_Data/Managed/Assembly-CSharp.dll" | cut -c1-8)" = "$(echo "game code" | sha256sum | cut -c1-8)" ]'
ok "reports the build differs from the reference (fake game code)" 'grep -q "different from the one the mod was built against" "$W/out.txt"'
after1=$(tree "$G")
# 2. second run changes nothing
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"
ok "second run: already installed, nothing changed" '[ $rc -eq 0 ] && grep -q "already installed. Nothing to copy" "$W/out.txt" && [ "$(tree "$G")" = "$after1" ] && [ ! -d "$G/BepInEx/SharedControl-backup" ]'
# 3. update over an older version plus a hand-installed loose copy
echo "old version" > "$G/BepInEx/plugins/SharedControl/SharedControl.dll"; echo "older loose copy" > "$G/BepInEx/plugins/SharedControl.dll"
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"
ok "update: new version installed" '[ $rc -eq 0 ] && [ "$(sha256sum "$G/BepInEx/plugins/SharedControl/SharedControl.dll" | cut -d" " -f1)" = "$MODHASH" ]'
ok "update: old loose copy moved away (no duplicate plugin), both old files kept as backups" '[ ! -f "$G/BepInEx/plugins/SharedControl.dll" ] && [ "$(find "$G/BepInEx/SharedControl-backup" -name SharedControl.dll | wc -l)" -ge 1 ] && grep -rq "old" "$G/BepInEx/SharedControl-backup"'
# 4. uninstall puts the folder back exactly
mkdir -p "$G/BepInEx/config"; echo "Port = 47584" > "$G/BepInEx/config/sharedcontrol.deadfire.cfg"
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=uninstall"
ok "uninstall: game folder byte-identical to before the first install" '[ $rc -eq 0 ] && [ "$(tree "$G")" = "$before" ] && [ ! -e "$G/BepInEx" ] && [ ! -e "$G/winhttp.dll" ]'
ok "saves never touched" '[ "$(tree "$S/saves")" = "$saves" ]'
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=uninstall"
ok "uninstall twice is harmless" '[ $rc -eq 0 ] && [ "$(tree "$G")" = "$before" ]'

# 5. BepInEx that was already there, with someone else's mod
S="$W/s5"; G=$(new_game "$S" x64); (cd "$G" && unzip -q "$ZIP"); mkdir -p "$G/BepInEx/plugins"; echo "other mod" > "$G/BepInEx/plugins/OtherMod.dll"; pre=$(tree "$G")
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"
ok "existing BepInEx is kept, not reinstalled" '[ $rc -eq 0 ] && grep -q "already installed" "$W/out.txt" && [ ! -f "$G/BepInEx/installed-by-shared-control.txt" ]'
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=uninstall"
ok "uninstall leaves that BepInEx and the other mod exactly as they were" '[ $rc -eq 0 ] && [ "$(tree "$G")" = "$pre" ]'

# 5b. we installed BepInEx, then the user added another mod: uninstall must keep BepInEx
S="$W/s5b"; G=$(new_game "$S" x64); run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"; echo "other mod" > "$G/BepInEx/plugins/OtherMod.dll"
run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=uninstall"
ok "BepInEx we installed is kept if another mod now uses it" '[ $rc -eq 0 ] && [ -f "$G/BepInEx/core/BepInEx.dll" ] && [ -f "$G/BepInEx/plugins/OtherMod.dll" ] && [ ! -e "$G/BepInEx/plugins/SharedControl" ]'

# refusals: each must exit non-zero and leave the game folder untouched
refuse(){ local name="$1" expect="$2"; shift 2; local pre=$(tree "$G"); run "$@"; ok "$name: refused, nothing changed" '[ $rc -ne 0 ] && [ "$(tree "$G")" = "$pre" ] && grep -q "$expect" "$W/out.txt"'; }
S="$W/s6"; G=$(new_game "$S" x86);  refuse "32-bit game" "not a 64-bit" "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"
S="$W/s7"; G=$(new_game "$S" x64);  refuse "wrong BepInEx download (hash mismatch)" "not the expected one" "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install" "SC_TEST_BEPINEX_ZIP=$BADZIP"
                                    refuse "game running" "The game is running" "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install" "SC_TEST_GAME_RUNNING=1"
                                    refuse "game running (uninstall)" "The game is running" "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=uninstall" "SC_TEST_GAME_RUNNING=1"
                                    refuse "unknown action" "Unknown SC_ACTION" "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=format"
echo "x" > "$G/winhttp.dll";        refuse "another mod loader's winhttp.dll" "another mod loader" "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"; rm "$G/winhttp.dll"
rm "$G/PillarsOfEternityII_Data/Managed/Assembly-CSharp.dll"; refuse "incomplete game folder" "incomplete" "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"
S="$W/s8"; G=$(new_game "$S" x64); R2="$W/rel2"; mkdir -p "$R2"; cp "$REL/Install-SharedControl.bat" "$R2/"; echo "tampered" > "$R2/SharedControl.dll"
pre=$(tree "$G"); ( export SC_SELF="$R2/Install-SharedControl.bat" SC_YES=1 SC_TEST_NO_FIREWALL=1 SC_TEST_BEPINEX_ZIP="$ZIP" SC_TEST_STEAM_ROOT="$S" SC_ACTION=install; "$PWSH" -NoLogo -NoProfile -Command 'Invoke-Expression ([IO.File]::ReadAllText($env:SC_SELF))' ) > "$W/out.txt" 2>&1; rc=$?
ok "damaged or mismatched SharedControl.dll: refused before anything is changed" '[ $rc -ne 0 ] && grep -q "damaged or from a different release" "$W/out.txt" && [ "$(tree "$G")" = "$pre" ]'
rm "$R2/SharedControl.dll"; S="$W/s8b"; G=$(new_game "$S" x64)
( export SC_SELF="$R2/Install-SharedControl.bat" SC_YES=1 SC_TEST_NO_FIREWALL=1 SC_TEST_BEPINEX_ZIP="$ZIP" SC_TEST_STEAM_ROOT="$S" SC_ACTION=install; "$PWSH" -NoLogo -NoProfile -Command 'Invoke-Expression ([IO.File]::ReadAllText($env:SC_SELF))' ) > "$W/out.txt" 2>&1; rc=$?
ok "SharedControl.dll missing next to the installer: says so, nothing changed" '[ $rc -ne 0 ] && grep -q "is not next to this installer" "$W/out.txt" && [ ! -e "$G/BepInEx" ]'
S="$W/s9"; mkdir -p "$S/steamapps"; run "SC_TEST_STEAM_ROOT=$S" "SC_ACTION=install"
ok "game not found: stops and says how to point at it" '[ $rc -ne 0 ] && grep -q "SC_GAMEDIR" "$W/out.txt"'

# explicit folder, awkward name, trailing slash
S="$W/s10"; mkdir -p "$S"; G="$S/Bob's games (old)/PoE II"; mkdir -p "$G/PillarsOfEternityII_Data/Managed"; fake_exe "$G/PillarsOfEternityII.exe" x64; echo c > "$G/PillarsOfEternityII_Data/Managed/Assembly-CSharp.dll"; pre=$(tree "$G")
run "SC_TEST_STEAM_ROOT=$S" "SC_GAMEDIR=$G/" "SC_ACTION=install"
ok "explicit folder with an apostrophe, brackets and a trailing slash" '[ $rc -eq 0 ] && [ -f "$G/BepInEx/plugins/SharedControl/SharedControl.dll" ]'
run "SC_TEST_STEAM_ROOT=$S" "SC_GAMEDIR=$G/" "SC_ACTION=uninstall"
ok "... and uninstall restores it exactly" '[ $rc -eq 0 ] && [ "$(tree "$G")" = "$pre" ]'
run "SC_TEST_STEAM_ROOT=$S" "SC_GAMEDIR=$S/nowhere" "SC_ACTION=install"
ok "explicit folder that is wrong: refused" '[ $rc -ne 0 ] && grep -q "does not contain" "$W/out.txt"'
ok "a log file was written next to the installer" '[ -s "$REL/SharedControl-install.log" ]'
echo "$pass passed, $fail failed"; [ $fail -eq 0 ] || { echo "--- last output:"; cat "$W/out.txt"; }
rm -rf "$W"; exit $fail
