<# : batch portion
@echo off
setlocal
set "SC_SELF=%~f0"
powershell -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "Invoke-Expression ([IO.File]::ReadAllText($env:SC_SELF))"
set "SC_EXIT=%errorlevel%"
if not defined SC_YES pause
exit /b %SC_EXIT%
#>

# Shared Control installer for Pillars of Eternity II: Deadfire (host PC only).
#
# Keep this file in the same folder as SharedControl.dll and double-click it.
# What it does:
#   - finds the game (Steam, GOG, or a folder you give it)
#   - installs the BepInEx mod loader if it is missing: one pinned official
#     release, checked against a known SHA-256 before anything is unpacked
#   - copies SharedControl.dll into the game, keeping a backup of any older copy
#   - optionally adds one Windows Firewall rule so guests can connect
#   - can undo all of it (choose Uninstall)
# It writes only inside the game folder, plus a log file next to itself.
# It never touches your saves.
#
# Optional environment variables: SC_ACTION=install|uninstall, SC_GAMEDIR=<folder>,
# SC_YES=1 (answer yes to every question, no pause at the end).

$ErrorActionPreference = 'Stop'

$ModVersion     = '0.3.0'
$ModFile        = 'SharedControl.dll'
$ModHash        = 'd53583a70b4c29a1fb18033df4653d92bd882cdfe16bced52664f2988d70d89d'
$GameExe        = 'PillarsOfEternityII.exe'
$GameData       = 'PillarsOfEternityII_Data'
$SteamAppId     = '560130'
$ReferenceBuild = '70c1d7020947973cf7199bbbae5aa732643193f2b1b8f49b97ba5102950210c3'
$BepInExVersion = '5.4.23.5'
$BepInExUrl     = 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.5/BepInEx_win_x64_5.4.23.5.zip'
$BepInExHash    = '82f9878551030f54657792c0740d9d51a09500eeae1fba21106b0c441e6732c4'
$BepInExRootFiles = @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt')
$FirewallRule   = 'Shared Control (Deadfire)'
$DefaultPort    = 47584
$Marker         = 'installed-by-shared-control.txt'

$Self = $env:SC_SELF
if (-not $Self) { throw 'Start this file by double-clicking it (SC_SELF is not set).' }
$Here    = Split-Path -Parent $Self
$LogFile = Join-Path $Here 'SharedControl-install.log'
$Yes     = ($env:SC_YES -eq '1')
$script:ExitCode = 0

function Log([string]$text) {
    try { Add-Content -Path $LogFile -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '  ' + $text) -Encoding UTF8 } catch { }
}
function Say([string]$text) { Write-Host $text; Log $text }
function Fail([string]$what, [string]$todo) {
    Write-Host ''
    Write-Host '  ---------------------------------------------------------------'
    Write-Host ('  Stopped: ' + $what)
    Write-Host ('  What to do: ' + $todo)
    Write-Host ('  Nothing further was changed. Details: ' + $LogFile)
    Write-Host '  ---------------------------------------------------------------'
    Log ('STOPPED: ' + $what + ' | ' + $todo)
    $script:ExitCode = 1
    throw 'SC_STOP'
}
function Confirm([string]$question) {
    if ($Yes) { Log ($question + ' -> yes (SC_YES)'); return $true }
    $answer = Read-Host ($question + ' [Y/n]')
    Log ($question + ' -> ' + $answer)
    return ($answer -eq '' -or $answer -match '^[Yy]')
}
function Hash([string]$path) { return (Get-FileHash -Algorithm SHA256 -Path $path).Hash.ToLowerInvariant() }

function Test-GameDir([string]$dir) {
    if (-not $dir) { return $false }
    return (Test-Path -LiteralPath (Join-Path $dir $GameExe) -PathType Leaf)
}

function Find-SteamRoots {
    $roots = @()
    if ($env:SC_TEST_STEAM_ROOT) { return @($env:SC_TEST_STEAM_ROOT) }
    try { $p = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -Name SteamPath -ErrorAction Stop).SteamPath; if ($p) { $roots += $p } } catch { }
    try { $p = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam' -Name InstallPath -ErrorAction Stop).InstallPath; if ($p) { $roots += $p } } catch { }
    try { $p = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Valve\Steam' -Name InstallPath -ErrorAction Stop).InstallPath; if ($p) { $roots += $p } } catch { }
    return $roots
}

function Find-SteamGame {
    foreach ($root in (Find-SteamRoots)) {
        $libraries = @($root)
        $vdf = Join-Path (Join-Path $root 'steamapps') 'libraryfolders.vdf'
        if (Test-Path -LiteralPath $vdf) {
            foreach ($m in [regex]::Matches((Get-Content -Raw -LiteralPath $vdf), '"path"\s+"([^"]+)"')) {
                $libraries += $m.Groups[1].Value.Replace('\\', '\')
            }
        }
        foreach ($library in $libraries) {
            $apps = Join-Path $library 'steamapps'
            $manifest = Join-Path $apps ('appmanifest_' + $SteamAppId + '.acf')
            if (-not (Test-Path -LiteralPath $manifest)) { continue }
            $m = [regex]::Match((Get-Content -Raw -LiteralPath $manifest), '"installdir"\s+"([^"]+)"')
            if (-not $m.Success) { continue }
            $dir = Join-Path (Join-Path $apps 'common') $m.Groups[1].Value
            if (Test-GameDir $dir) { return $dir }
        }
    }
    return $null
}

function Find-GogGame {
    if ($env:SC_TEST_STEAM_ROOT) { return $null }
    foreach ($key in @('HKLM:\SOFTWARE\WOW6432Node\GOG.com\Games', 'HKLM:\SOFTWARE\GOG.com\Games')) {
        try {
            foreach ($game in (Get-ChildItem -Path $key -ErrorAction Stop)) {
                $props = Get-ItemProperty -Path $game.PSPath
                if ($props.path -and (Test-GameDir $props.path)) { return $props.path }
            }
        } catch { }
    }
    return $null
}

function Find-Game {
    $dir = Find-GameRaw
    # no trailing slash, so later path comparisons are exact
    return $dir.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
}

function Find-GameRaw {
    if ($env:SC_GAMEDIR) {
        if (Test-GameDir $env:SC_GAMEDIR) { return $env:SC_GAMEDIR }
        Fail ('SC_GAMEDIR does not contain ' + $GameExe + ': ' + $env:SC_GAMEDIR) 'Point SC_GAMEDIR at the folder that holds the game''s exe.'
    }
    $dir = Find-SteamGame
    if ($dir) { Say ('Found the game (Steam): ' + $dir); return $dir }
    $dir = Find-GogGame
    if ($dir) { Say ('Found the game (GOG): ' + $dir); return $dir }
    if ($Yes) { Fail 'Could not find the game by itself.' 'Set SC_GAMEDIR to the game folder and run again.' }
    Write-Host 'Could not find the game by itself.'
    Write-Host ('Open the folder that holds ' + $GameExe + ', copy its path from the address bar, and paste it here.')
    for ($try = 0; $try -lt 3; $try++) {
        $typed = (Read-Host 'Game folder').Trim().Trim('"')
        if (Test-GameDir $typed) { Log ('Game folder typed: ' + $typed); return $typed }
        Write-Host ('  ' + $GameExe + ' is not in that folder.')
    }
    Fail 'No valid game folder was given.' ('Find the folder that holds ' + $GameExe + ' and run this again.')
}

function Test-GameRunning {
    if ($env:SC_TEST_GAME_RUNNING -eq '1') { return $true }
    if ($env:SC_TEST_STEAM_ROOT) { return $false }
    return [bool](Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($GameExe)) -ErrorAction SilentlyContinue)
}

# 64-bit check: the pinned BepInEx build is x64 and does not load into a 32-bit game.
function Test-Exe64([string]$exe) {
    $stream = [IO.File]::Open($exe, 'Open', 'Read', 'ReadWrite')
    try {
        $reader = New-Object IO.BinaryReader($stream)
        if ($stream.Length -lt 0x40 -or $reader.ReadUInt16() -ne 0x5A4D) { return $false }
        $stream.Position = 0x3C
        $pe = $reader.ReadInt32()
        if ($pe -le 0 -or ($pe + 6) -gt $stream.Length) { return $false }
        $stream.Position = $pe
        if ($reader.ReadUInt32() -ne 0x00004550) { return $false }
        return ($reader.ReadUInt16() -eq 0x8664)
    } finally { $stream.Dispose() }
}

function Get-ConfiguredPort([string]$game) {
    $cfg = Join-Path (Join-Path (Join-Path $game 'BepInEx') 'config') 'sharedcontrol.deadfire.cfg'
    if (Test-Path -LiteralPath $cfg) {
        $m = [regex]::Match((Get-Content -Raw -LiteralPath $cfg), '(?m)^\s*Port\s*=\s*(\d{4,5})\s*$')
        if ($m.Success) { return [int]$m.Groups[1].Value }
    }
    return $DefaultPort
}

function Invoke-Elevated([string]$command) {
    # Encoded so that folder names with spaces or quotes cannot break the command.
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $process = Start-Process -FilePath 'powershell' -Verb RunAs -Wait -PassThru -WindowStyle Hidden `
        -ArgumentList @('-NoLogo', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $encoded)
    return $process.ExitCode
}

function Install-BepInEx([string]$game) {
    $core = Join-Path (Join-Path (Join-Path $game 'BepInEx') 'core') 'BepInEx.dll'
    if (Test-Path -LiteralPath $core) {
        $version = ''
        try { $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($core).FileVersion } catch { }
        if ($version -and -not $version.StartsWith('5.')) {
            Fail ('The game already has BepInEx ' + $version + ', and this mod needs BepInEx 5.') 'Remove that BepInEx (or use a clean copy of the game) and run this again.'
        }
        Say ('BepInEx is already installed' + $(if ($version) { ' (version ' + $version + ')' } else { '' }) + '. Leaving it as it is.')
        return
    }
    foreach ($name in $BepInExRootFiles) {
        if (Test-Path -LiteralPath (Join-Path $game $name)) {
            Fail ('The game folder already has ' + $name + ' from another mod loader, but no BepInEx.') 'Remove the other loader first, or install BepInEx 5 (x64) by hand, then run this again.'
        }
    }
    if (Test-Path -LiteralPath (Join-Path $game 'BepInEx')) {
        Fail 'The game folder has a BepInEx folder without BepInEx in it.' 'Delete or rename that folder, then run this again.'
    }

    Say ('The BepInEx mod loader is needed (version ' + $BepInExVersion + ', about 0.6 MB).')
    Say ('Source: ' + $BepInExUrl)
    if (-not (Confirm 'Download and install it?')) {
        Fail 'BepInEx was not installed.' 'Install BepInEx 5 (x64) yourself, or run this again and answer yes.'
    }

    $temp = Join-Path ([IO.Path]::GetTempPath()) ('SharedControl-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $temp | Out-Null
    try {
        $zip = Join-Path $temp 'bepinex.zip'
        if ($env:SC_TEST_BEPINEX_ZIP) {
            Copy-Item -LiteralPath $env:SC_TEST_BEPINEX_ZIP -Destination $zip
        } else {
            try {
                [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
                Invoke-WebRequest -Uri $BepInExUrl -OutFile $zip -UseBasicParsing
            } catch {
                Fail ('The download failed: ' + $_.Exception.Message) 'Check your internet connection and run this again, or install BepInEx 5 (x64) by hand.'
            }
        }
        $actual = Hash $zip
        if ($actual -ne $BepInExHash) {
            Fail ('The downloaded BepInEx file is not the expected one (SHA-256 ' + $actual + ').') 'Do not use it. Run this again later; if it keeps happening, install BepInEx 5 (x64) by hand from its GitHub releases page.'
        }
        Say 'Download checked: it is the expected file.'
        $unpacked = Join-Path $temp 'unpacked'
        Expand-Archive -LiteralPath $zip -DestinationPath $unpacked
        if (-not (Test-Path -LiteralPath (Join-Path (Join-Path (Join-Path $unpacked 'BepInEx') 'core') 'BepInEx.dll'))) {
            Fail 'The BepInEx archive does not have the expected contents.' 'Install BepInEx 5 (x64) by hand.'
        }
        Copy-Item -Path (Join-Path $unpacked '*') -Destination $game -Recurse -Force
        Set-Content -LiteralPath (Join-Path (Join-Path $game 'BepInEx') $Marker) -Encoding ASCII `
            -Value ('BepInEx ' + $BepInExVersion + ' was installed by the Shared Control installer on ' + (Get-Date -Format 'yyyy-MM-dd') + '.')
        Say ('Installed BepInEx ' + $BepInExVersion + '.')
    } finally {
        Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Backup-File([string]$game, [string]$path, [string]$stamp) {
    $backup = Join-Path (Join-Path (Join-Path $game 'BepInEx') 'SharedControl-backup') $stamp
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    Move-Item -LiteralPath $path -Destination (Join-Path $backup (Split-Path -Leaf $path)) -Force
    return $backup
}

function Test-ModFile {
    $source = Join-Path $Here $ModFile
    if (-not (Test-Path -LiteralPath $source)) {
        Fail ($ModFile + ' is not next to this installer.') ('Put ' + $ModFile + ' in the same folder as this file and run it again.')
    }
    if ((Hash $source) -ne $ModHash) {
        Fail ($ModFile + ' is damaged or from a different release than this installer.') 'Download the release again and keep its files together.'
    }
}

function Install-Mod([string]$game) {
    $source = Join-Path $Here $ModFile
    $plugins = Join-Path (Join-Path $game 'BepInEx') 'plugins'
    $folder  = Join-Path $plugins 'SharedControl'
    $target  = Join-Path $folder $ModFile
    $loose   = Join-Path $plugins $ModFile       # where versions 0.1 and 0.2 were copied by hand
    $stamp   = Get-Date -Format 'yyyyMMdd-HHmmss'

    if (Test-Path -LiteralPath $loose) {
        $where = Backup-File $game $loose $stamp
        Say ('Moved an older hand-installed copy out of the way (kept in ' + $where + ').')
    }
    if ((Test-Path -LiteralPath $target) -and ((Hash $target) -eq $ModHash)) {
        Say ('Shared Control ' + $ModVersion + ' is already installed. Nothing to copy.')
        return
    }
    if (Test-Path -LiteralPath $target) {
        $where = Backup-File $game $target $stamp
        Say ('Kept the previous version in ' + $where + '.')
    }
    New-Item -ItemType Directory -Path $folder -Force | Out-Null
    Copy-Item -LiteralPath $source -Destination $target -Force
    if ((Hash $target) -ne $ModHash) { Fail 'The copied file does not match the original.' 'Check the disk and run this again.' }
    Say ('Installed Shared Control ' + $ModVersion + '.')
}

function Install-Firewall([string]$game) {
    if ($env:SC_TEST_NO_FIREWALL -eq '1') { Say 'Firewall step skipped (test mode).'; return }
    $exe  = Join-Path $game $GameExe
    $port = Get-ConfiguredPort $game
    try {
        $blocks = @(Get-NetFirewallApplicationFilter -Program $exe -ErrorAction Stop | Get-NetFirewallRule |
            Where-Object { $_.Direction -eq 'Inbound' -and $_.Action -eq 'Block' -and $_.Enabled -eq 'True' })
        if ($blocks.Count -gt 0) {
            Say 'Windows Firewall has a BLOCK rule for the game (it appears when the firewall question is cancelled).'
            Say 'Guests cannot connect while it exists. Remove it in: Windows Security > Firewall & network protection > Allow an app through firewall.'
        }
    } catch { Log ('Could not read firewall rules: ' + $_.Exception.Message) }

    Say ''
    Say ('Guests connect to this PC on UDP port ' + $port + '. A firewall rule for the game avoids the Windows question that can hide behind the game.')
    if (-not (Confirm ('Add that rule now? Windows will ask for administrator approval.'))) {
        Say 'No firewall rule added. If Windows asks when you tick "Accept guests", choose Allow.'
        return
    }
    $command = "Get-NetFirewallRule -DisplayName '$FirewallRule' -ErrorAction SilentlyContinue | Remove-NetFirewallRule; " +
               "New-NetFirewallRule -DisplayName '$FirewallRule' -Description 'Lets Shared Control guests send their pointer to the game.' " +
               "-Direction Inbound -Action Allow -Protocol UDP -LocalPort $port -Program '" + $exe.Replace("'", "''") + "' | Out-Null"
    try {
        $code = Invoke-Elevated $command
        if ($code -eq 0) { Say 'Firewall rule added.' } else { Say ('The firewall rule was not added (code ' + $code + '). You can still choose Allow when Windows asks.') }
    } catch {
        Say 'The firewall rule was not added (approval was declined). You can still choose Allow when Windows asks.'
    }
}

function Do-Install {
    Test-ModFile          # before anything in the game folder is touched
    $game = Find-Game
    if (Test-GameRunning) { Fail 'The game is running.' 'Close the game, then run this again.' }
    $exe = Join-Path $game $GameExe
    if (-not (Test-Exe64 $exe)) {
        Fail 'This copy of the game is not a 64-bit Windows program.' 'Shared Control supports the 64-bit Windows version only.'
    }
    $assembly = Join-Path (Join-Path (Join-Path $game $GameData) 'Managed') 'Assembly-CSharp.dll'
    if (-not (Test-Path -LiteralPath $assembly)) {
        Fail 'The game folder is incomplete (Assembly-CSharp.dll is missing).' 'Let Steam or GOG verify the game files, then run this again.'
    }
    $build = Hash $assembly
    if ($build -eq $ReferenceBuild) {
        Say 'Game build: the same one the mod was built against.'
    } else {
        Say 'Game build: different from the one the mod was built against. That is often fine: the mod checks'
        Say 'the game when it starts and switches itself off, changing nothing, if it cannot work with it.'
    }
    Log ('Assembly-CSharp SHA-256 ' + $build)

    Install-BepInEx $game
    Install-Mod $game
    Install-Firewall $game

    Say ''
    Say 'Done. Next:'
    Say '  1. Start the game, load a save and press F7.'
    Say '  2. Tick "Accept guests", then press "Run self-test" (outside combat).'
    Say '  3. Use "Copy invite" for each friend and send them SharedPointer.exe.'
    Say 'To remove everything, run this file again and choose Uninstall.'
}

function Do-Uninstall {
    $game = Find-Game
    if (Test-GameRunning) { Fail 'The game is running.' 'Close the game, then run this again.' }
    $bepinex = Join-Path $game 'BepInEx'
    $plugins = Join-Path $bepinex 'plugins'
    $removed = $false
    foreach ($path in @((Join-Path $plugins 'SharedControl'), (Join-Path $plugins $ModFile))) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force; $removed = $true }
    }
    if ($removed) { Say 'Removed Shared Control from the game.' } else { Say 'Shared Control was not installed in this game folder.' }

    $cfg = Join-Path (Join-Path $bepinex 'config') 'sharedcontrol.deadfire.cfg'
    if ((Test-Path -LiteralPath $cfg) -and (Confirm 'Also delete its settings (player names, who owns which character, hotkeys)?')) {
        Remove-Item -LiteralPath $cfg -Force
        Say 'Settings deleted.'
    }
    $backups = Join-Path $bepinex 'SharedControl-backup'
    if ((Test-Path -LiteralPath $backups) -and (Confirm 'Also delete the backups of older versions?')) {
        Remove-Item -LiteralPath $backups -Recurse -Force
        Say 'Backups deleted.'
    }

    if ($env:SC_TEST_NO_FIREWALL -ne '1') {
        $hasRule = $false
        try { $hasRule = [bool](Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue) } catch { }
        if ($hasRule -and (Confirm 'Remove the firewall rule too? Windows will ask for administrator approval.')) {
            try {
                $code = Invoke-Elevated "Get-NetFirewallRule -DisplayName '$FirewallRule' -ErrorAction SilentlyContinue | Remove-NetFirewallRule"
                if ($code -eq 0) { Say 'Firewall rule removed.' } else { Say 'The firewall rule could not be removed.' }
            } catch { Say 'The firewall rule was left in place (approval was declined).' }
        }
    }

    # BepInEx goes only if this installer put it there and nothing else uses it.
    $marker = Join-Path $bepinex $Marker
    if (Test-Path -LiteralPath $marker) {
        $others = @()
        if (Test-Path -LiteralPath $plugins) { $others = @(Get-ChildItem -LiteralPath $plugins -Force) }
        if ($others.Count -gt 0) {
            Say 'BepInEx was left in place because other mods are installed in it.'
        } elseif ((Split-Path -Leaf $bepinex) -eq 'BepInEx' -and (Split-Path -Parent $bepinex) -eq $game -and
                  (Confirm 'This installer also installed the BepInEx mod loader. Remove it as well?')) {
            Remove-Item -LiteralPath $bepinex -Recurse -Force
            foreach ($name in $BepInExRootFiles) {
                $file = Join-Path $game $name
                if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file -Force }
            }
            Say 'BepInEx removed. The game folder is as it was before.'
        }
    } elseif (Test-Path -LiteralPath $bepinex) {
        Say 'BepInEx was left in place (it was there before this installer ran).'
    }
    Say 'Uninstall finished. Your saves were not touched.'
}

try {
    Log ('---- Shared Control installer ' + $ModVersion + ' started ----')
    Write-Host ('Shared Control ' + $ModVersion + ' for Pillars of Eternity II: Deadfire')
    Write-Host ''
    $action = $env:SC_ACTION
    if (-not $action) {
        if ($Yes) { $action = 'install' }
        else {
            Write-Host '  1  Install or update'
            Write-Host '  2  Uninstall'
            Write-Host '  3  Quit'
            $choice = (Read-Host 'Choose 1, 2 or 3').Trim()
            if ($choice -eq '1') { $action = 'install' } elseif ($choice -eq '2') { $action = 'uninstall' } else { $action = 'quit' }
        }
    }
    if ($action -eq 'install') { Do-Install }
    elseif ($action -eq 'uninstall') { Do-Uninstall }
    elseif ($action -eq 'quit') { Write-Host 'Nothing was changed.' }
    else { Fail ('Unknown SC_ACTION: ' + $action) 'Use install or uninstall.' }
} catch {
    if ($_.Exception.Message -ne 'SC_STOP') {
        $script:ExitCode = 1
        Write-Host ''
        Write-Host ('Something unexpected went wrong: ' + $_.Exception.Message)
        Write-Host ('Details are in ' + $LogFile + '. Send that file if you ask for help.')
        Log ('ERROR: ' + $_.Exception.ToString())
        Log ('AT: ' + $_.ScriptStackTrace)
    }
}
exit $script:ExitCode
