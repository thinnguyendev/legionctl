use legionctl::battery;
use legionctl::gpu;
use legionctl::power;

use anyhow::Result;
use clap::{Parser, Subcommand};

#[derive(Parser)]
#[command(name = "legionctl", about = "Minimal Lenovo Legion controller")]
struct Cli {
    #[command(subcommand)]
    cmd: Cmd,
}

#[derive(Subcommand)]
enum Cmd {
    /// Get or set power mode (quiet / balance / performance)
    Power {
        #[arg(value_name = "MODE")]
        mode: Option<String>,
    },
    /// Get or set battery charge mode (conservation / normal / rapid)
    Battery {
        #[arg(value_name = "MODE")]
        mode: Option<String>,
    },
    /// GPU overclock control
    Gpu {
        #[command(subcommand)]
        cmd: GpuCmd,
    },
    /// Show status of everything
    Status,
}

#[derive(Subcommand)]
enum GpuCmd {
    /// Apply overclock offsets in MHz (core / memory)
    Oc {
        #[arg(long, default_value_t = 0)]
        core: i32,
        #[arg(long, default_value_t = 0)]
        memory: i32,
    },
    /// Reset overclock to stock
    Reset,
    /// Show current GPU clocks
    Info,
}

fn main() -> Result<()> {
    let cli = Cli::parse();
    match cli.cmd {
        Cmd::Power { mode } => match mode {
            None => println!("power mode: {}", power::get()?),
            Some(m) => power::set(&m)?,
        },
        Cmd::Battery { mode } => match mode {
            None => println!("battery mode: {}", battery::get()?),
            Some(m) => battery::set(&m)?,
        },
        Cmd::Gpu { cmd } => match cmd {
            GpuCmd::Oc { core, memory } => gpu::overclock(core, memory)?,
            GpuCmd::Reset => gpu::overclock(0, 0)?,
            GpuCmd::Info => gpu::info()?,
        },
        Cmd::Status => {
            println!("power mode:   {}", power::get().unwrap_or_else(|e| format!("error: {e}")));
            println!("battery mode: {}", battery::get().unwrap_or_else(|e| format!("error: {e}")));
            let _ = gpu::info();
        }
    }
    Ok(())
}
