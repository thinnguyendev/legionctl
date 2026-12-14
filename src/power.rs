use anyhow::{bail, Context, Result};
use std::collections::HashMap;
use wmi::{COMLibrary, Variant, WMIConnection};

// LENOVO_GAMEZONE_DATA values match LenovoLegionToolkit:
// Quiet=1, Balance=2, Performance=3
fn mode_to_data(mode: &str) -> Result<i32> {
    match mode.to_ascii_lowercase().as_str() {
        "quiet" => Ok(1),
        "balance" | "balanced" => Ok(2),
        "performance" | "perf" => Ok(3),
        other => bail!("unknown power mode '{other}' (use quiet|balance|performance)"),
    }
}

fn data_to_mode(data: i32) -> &'static str {
    match data {
        1 => "quiet",
        2 => "balance",
        3 => "performance",
        255 => "godmode",
        _ => "unknown",
    }
}

fn wmi_con() -> Result<WMIConnection> {
    let com = COMLibrary::new().context("COM init failed")?;
    WMIConnection::with_namespace_path("root\\WMI", com).context("WMI connect failed")
}

fn instance_path(wmi: &WMIConnection) -> Result<String> {
    let results = wmi
        .exec_query_native_wrapper("SELECT * FROM LENOVO_GAMEZONE_DATA")
        .context("query LENOVO_GAMEZONE_DATA failed")?;
    let first = results.into_iter().next().context("no LENOVO_GAMEZONE_DATA instance")??;
    let path = first
        .get_property("__PATH")
        .context("no __PATH on instance")?;
    match path {
        Variant::String(s) => Ok(s),
        other => bail!("unexpected __PATH variant: {other:?}"),
    }
}

fn call_method(method: &str, params: HashMap<String, Variant>) -> Result<HashMap<String, Variant>> {
    let wmi = wmi_con()?;
    let path = instance_path(&wmi)?;
    let out = wmi
        .exec_method_native_wrapper("LENOVO_GAMEZONE_DATA", &path, method, params)
        .with_context(|| format!("WMI LENOVO_GAMEZONE_DATA::{method} failed"))?
        .context("no output from WMI method")?;
    let mut map = HashMap::new();
    for key in ["Data", "ReturnValue"] {
        if let Ok(v) = out.get_property(key) {
            map.insert(key.to_string(), v);
        }
    }
    Ok(map)
}

fn variant_to_i32(v: &Variant) -> Result<i32> {
    match v {
        Variant::I2(v) => Ok(*v as i32),
        Variant::I4(v) => Ok(*v),
        Variant::UI2(v) => Ok(*v as i32),
        Variant::UI4(v) => Ok(*v as i32),
        other => bail!("unexpected variant: {other:?}"),
    }
}

pub fn get() -> Result<String> {
    let out = call_method("GetSmartFanMode", HashMap::new())?;
    let data = out
        .get("Data")
        .ok_or_else(|| anyhow::anyhow!("no Data in output"))
        .and_then(variant_to_i32)?;
    Ok(data_to_mode(data).to_string())
}

pub fn set(mode: &str) -> Result<()> {
    let data = mode_to_data(mode)?;
    let mut params = HashMap::new();
    params.insert("Data".to_string(), Variant::I4(data));
    call_method("SetSmartFanMode", params)?;
    let now = get()?;
    println!("power mode set: {now}");
    Ok(())
}
