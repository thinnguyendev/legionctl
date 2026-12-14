# legionctl

Minimal, lightweight Lenovo Legion controller written in Rust — a stripped-down
reimplementation of select features from [LenovoLegionToolkit](https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit),
targeting the Lenovo Legion 5 (2021, Ryzen 5 5600H + RTX 3060).

Single small binary, no background service, no telemetry.

## Features

- **Power mode**: quiet / balance / performance (via `LENOVO_GAMEZONE_DATA` WMI)
- **Battery charge mode**: conservation / normal / rapid (via `\\.\EnergyDrv` IOCTL)
- **GPU overclock**: core/memory clock offsets in MHz (via NVAPI, RTX 3060)

## Usage

```
legionctl status                  # show everything
legionctl power                   # get current power mode
legionctl power performance       # set power mode (quiet|balance|performance)
legionctl battery conservation    # set battery mode (conservation|normal|rapid)
legionctl gpu oc --core 100 --memory 200   # apply +100/+200 MHz offsets
legionctl gpu reset               # reset overclock
legionctl gpu info                # GPU clocks, usage, temperature
```

## Build

Requires Windows + Rust:

```
cargo build --release
```

## Notes

- Must run on a Lenovo Legion laptop with Lenovo's WMI interface and energy driver present.
- GPU overclock uses overclocked P-states (P0 clock offsets), same mechanism as LLT's legacy path.
- Run as administrator if driver/WMI access is denied.

GPL-3.0. Not affiliated with Lenovo. Inspired by LenovoLegionToolkit (GPL-3.0).
