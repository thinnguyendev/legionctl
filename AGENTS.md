# AGENTS.md — Legion Control (`legionctl`)

## Target Hardware
- **Device**: Lenovo Legion 5 15ACH6H (`82JU`), BIOS `GKCN65WW` (AMD Ryzen 5 5600H + NVIDIA GeForce RTX 3060 Laptop GPU)
- **OS**: Windows 11 25H2 (Build 26200)

## Build & Verification Commands
- **Build**: `dotnet build LegionCtl.csproj -c Release`
- **Publish single-file executable**: `dotnet publish LegionCtl.csproj -c Release -r win-x64 -o dist`
- **CLI status check**: `.\dist\legionctl.exe status`
- **GUI preview without UAC prompt**: `.\dist\legionctl.exe --no-elevate --allow-multi`

## Hardware Implementation Notes
- **WMI (`root\WMI`)**: `LENOVO_GAMEZONE_DATA` (`GetSmartFanMode` / `SetSmartFanMode`) and `LENOVO_FAN_METHOD` (`Fan_GetCurrentFanSpeed`, `Fan_GetCurrentSensorTemperature`, `Fan_Set_FullSpeed`) require Administrator privileges (`0x80041003` Access Denied when non-elevated).
- **Energy Driver (`\\.\EnergyDrv`)**: Battery mode (`0x831020F8`) and FnLock (`0x831020E8`, bit 10 inverted on Gen 6 Legion: `0x0F` = On, `0x0E` = Off) work both elevated and non-elevated.
- **GPU Overclock (`nvapi64.dll`)**: Ampere RTX 3060 Laptop GPU uses V/F curve boost tables (`GetClockBoostRanges` `0x64B43A6A` + `GetClockBoostTable` `0x23F1B133` / `SetClockBoostTable` `0x0733E009`, struct V2 size `9248` bytes = 255 `GPUDelta` entries; Graphics indices `0..126`, Memory indices `127..130`). Setting clocks requires Administrator privileges.
- **EC Fan Control (`FE_D5`)**: EC RAM `0xC500` maps to physical MMIO `0xFE00D500` via existing kernel service `LFCRW` (`RwDrv.sys`). Curve slots `0..9` reside at `0xFE00D540` (Fan2), `0xFE00D550` (Fan1), `0xFE00D580/90` (CPU Up/Down), `0xFE00D5C0` (`0x7F` disables IC idle spin), locked via bit 0 of `0xFE00D5F4`.
- **Camera**: Physical right-side E-Shutter switch cuts USB power to `USB\VID_174F&PID_2459`; software toggle controls Windows `ConsentStore\webcam` + PnP state.
