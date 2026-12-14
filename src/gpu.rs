use anyhow::{bail, Context, Result};
use nvapi::{ClockDomain, ClockFrequencyType, KilohertzDelta, PhysicalGpu, UtilizationDomain};

fn gpu() -> Result<PhysicalGpu> {
    nvapi::initialize().context("NVAPI init failed (NVIDIA driver present?)")?;
    let gpus = PhysicalGpu::enumerate().context("enumerate GPUs failed")?;
    gpus.into_iter().next().context("no NVIDIA GPU found")
}

pub fn info() -> Result<()> {
    let gpu = gpu()?;
    let name = gpu.full_name().unwrap_or_else(|_| "unknown".into());
    println!("gpu: {name}");
    match gpu.clock_frequencies(ClockFrequencyType::Current) {
        Ok(freqs) => {
            for (domain, khz) in freqs.iter() {
                if khz.0 > 0 {
                    println!("  {domain:?}: {} MHz", khz.0 / 1000);
                }
            }
        }
        Err(e) => println!("  clocks: error: {e}"),
    }
    if let Ok(usages) = gpu.usages() {
        if let Some(u) = usages.get(&UtilizationDomain::Graphics) {
            println!("  gpu usage: {}%", u.0);
        }
    }
    if let Ok(sensors) = gpu.thermal_settings(None) {
        for s in sensors.iter() {
            println!("  temp: {}C", s.current_temperature.0);
        }
    }
    Ok(())
}

/// Apply core/memory clock offsets (MHz) via overclocked P-states,
/// mirroring LenovoLegionToolkit's legacy performance-state path.
pub fn overclock(core_mhz: i32, memory_mhz: i32) -> Result<()> {
    if !(-500..=500).contains(&core_mhz) || !(-3000..=3000).contains(&memory_mhz) {
        bail!("offsets out of range (core +-500 MHz, memory +-3000 MHz)");
    }
    let gpu = gpu()?;
    let core_delta = KilohertzDelta::from(core_mhz * 1000);
    let mem_delta = KilohertzDelta::from(memory_mhz * 1000);
    gpu.set_pstates(
        [
            (nvapi::PState::P0, ClockDomain::Graphics, core_delta),
            (nvapi::PState::P0, ClockDomain::Memory, mem_delta),
        ]
        .into_iter(),
    )
    .context("set_pstates failed")?;
    println!("gpu oc applied: core {core_mhz:+} MHz, memory {memory_mhz:+} MHz");
    Ok(())
}
