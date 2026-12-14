use anyhow::{bail, Context, Result};
use windows::core::PCWSTR;
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Storage::FileSystem::{
    CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING,
};
use windows::Win32::System::IO::DeviceIoControl;

// From LenovoLegionToolkit: \\.\EnergyDrv, IOCTL_ENERGY_BATTERY_CHARGE_MODE
const IOCTL_ENERGY_BATTERY_CHARGE_MODE: u32 = 0x831020F8;
const GENERIC_READ_WRITE: u32 = 0xC0000000;

fn open_energy_drv() -> Result<HANDLE> {
    let path: Vec<u16> = r"\\.\EnergyDrv".encode_utf16().chain(std::iter::once(0)).collect();
    let handle = unsafe {
        CreateFileW(
            PCWSTR(path.as_ptr()),
            GENERIC_READ_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            None,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            None,
        )
    }
    .context("open \\\\.\\EnergyDrv failed (Lenovo energy driver not present?)")?;
    Ok(handle)
}

fn send_code(code: u32) -> Result<u32> {
    let handle = open_energy_drv()?;
    let in_buf = code.to_le_bytes();
    let mut out_buf = [0u8; 4];
    let mut returned = 0u32;
    let result = unsafe {
        DeviceIoControl(
            handle,
            IOCTL_ENERGY_BATTERY_CHARGE_MODE,
            Some(in_buf.as_ptr() as _),
            in_buf.len() as u32,
            Some(out_buf.as_mut_ptr() as _),
            out_buf.len() as u32,
            Some(&mut returned),
            None,
        )
    };
    unsafe {
        let _ = CloseHandle(handle);
    }
    result.context("DeviceIoControl failed")?;
    Ok(u32::from_le_bytes(out_buf))
}

pub fn get() -> Result<String> {
    let state = send_code(0xFF)?;
    // bits per LLT: 0x20 = conservation(Storage), 0x04 = rapid(Express)
    if state & 0x20 != 0 {
        Ok("conservation".into())
    } else if state & 0x04 != 0 {
        Ok("rapid".into())
    } else {
        Ok("normal".into())
    }
}

pub fn set(mode: &str) -> Result<()> {
    // pairs per LLT BatteryFeature
    let codes: [u32; 2] = match mode.to_ascii_lowercase().as_str() {
        "conservation" | "storage" => [0x08, 0x03],
        "normal" => [0x05, 0x08],
        "rapid" | "quick" => [0x05, 0x07],
        other => bail!("unknown battery mode '{other}' (use conservation|normal|rapid)"),
    };
    for c in codes {
        send_code(c)?;
    }
    let now = get()?;
    println!("battery mode set: {now}");
    Ok(())
}
