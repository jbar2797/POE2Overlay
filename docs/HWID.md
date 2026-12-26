# HWID spoofer

A hardware ID spoofer for this project. `src/POE2Overlay.Hwid` (exe: `POE2Overlay.Hwid.exe`).

## What it spoofs

Every hardware ID PoE2's server reads off this machine, all in the registry — no game
memory, no injection, so it spoofs *before* the game ever starts:

| ID | Where it lives | How it's randomized |
| --- | --- | --- |
| BIOS serial | `HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System` / `SerialNumber` | New serial, same length and case pattern |
| Motherboard / BIOS-version serial | `HARDWARE\DESCRIPTION\System` / `SystemBiosVersion` | Same |
| Disk serials | `SYSTEM\CurrentControlSet\Services\<driver>\Enum` / `0` (each disk service) | New device-path, same `SCSI\` / `STORAGE\` prefix |
| Primary disk serial | `SYSTEM\CurrentControlSet\Control\ID` / `DeviceSerialNumber` | Same length as the original |
| Machine UUID | `SOFTWARE\Microsoft\Cryptography` / `MachineGuid` | Fresh GUID |
| Adapter MACs | `SYSTEM\CurrentControlSet\Services\<adapter>` / `NetworkAddress` | New MAC, same `-` / `:` separators |

## Use

```
POE2Overlay.Hwid.exe --spoof      # randomize, then launch Path of Exile 2 yourself
POE2Overlay.Hwid.exe --launch     # randomize, then launch PathOfExile_x64.exe
POE2Overlay.Hwid.exe --show       # show the current hardware IDs
POE2Overlay.Hwid.exe --restore    # put the backed-up originals back
```

Then run `POE2Overlay.exe` for the overlay, as usual.

`--launch` finds the game from `POE2_GAME_PATH`, then the Steam install
(`C:\Program Files (x86)\Steam\steamapps\common\Path of Exile 2`), then
`C:\Program Files\Path of Exile 2`. Pass a path to override:
`POE2Overlay.Hwid.exe --launch C:\...\PathOfExile_x64.exe`.

`--seed N` makes the random IDs repeatable (for tests). `--force` spoofs again even
when already spoofed.

## Safety

The originals are backed up first, to `config/hwid_backup.json` next to the exe (like
`config/radar_settings.json`). Spoofing while a backup exists is refused — use
`--restore` to undo, or `--force` to spoof again. Close the game before spoofing; the
server only reads these IDs at login.

## Why

PoE2 ties an account to the hardware it first logged in on. A fresh set of IDs looks
like a fresh machine, so the server treats it as a new install — the same trick every
PoE HWID spoofer uses, but done from the registry instead of injected into the game.

## Tests

`tests/POE2Overlay.Tests/HwidTests.cs` (26 tests) pins the randomizers: every new ID
keeps its original's length, separators and case pattern. `Hwid.cs` is linked into the
test project verbatim, like Research links the trade lookup.
