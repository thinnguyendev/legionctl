#![windows_subsystem = "windows"]

use legionctl::{battery, gpu, power};
use native_windows_derive::NwgUi;
use native_windows_gui as nwg;
use nwg::NativeUi;

#[derive(Default, NwgUi)]
pub struct LegionApp {
    #[nwg_control(size: (380, 560), position: (300, 200), title: "legionctl", flags: "WINDOW|VISIBLE")]
    #[nwg_events(OnInit: [LegionApp::on_init], OnWindowClose: [LegionApp::on_close])]
    window: nwg::Window,

    #[nwg_layout(parent: window, spacing: 8, margin: [16, 16, 16, 16])]
    layout: nwg::GridLayout,

    // --- Power mode ---
    #[nwg_control(text: "Power mode", size: (200, 24))]
    #[nwg_layout_item(layout: layout, row: 0, col: 0, col_span: 3)]
    power_label: nwg::Label,

    #[nwg_control(text: "Quiet", size: (100, 26))]
    #[nwg_layout_item(layout: layout, row: 1, col: 0)]
    #[nwg_events(OnButtonClick: [LegionApp::apply_power(SELF, CTRL)])]
    power_quiet: nwg::RadioButton,

    #[nwg_control(text: "Balance", size: (100, 26))]
    #[nwg_layout_item(layout: layout, row: 1, col: 1)]
    #[nwg_events(OnButtonClick: [LegionApp::apply_power(SELF, CTRL)])]
    power_balance: nwg::RadioButton,

    #[nwg_control(text: "Performance", size: (110, 26))]
    #[nwg_layout_item(layout: layout, row: 1, col: 2)]
    #[nwg_events(OnButtonClick: [LegionApp::apply_power(SELF, CTRL)])]
    power_perf: nwg::RadioButton,

    // --- Battery ---
    #[nwg_control(text: "Battery charge mode", size: (220, 24))]
    #[nwg_layout_item(layout: layout, row: 2, col: 0, col_span: 3)]
    battery_label: nwg::Label,

    #[nwg_control(text: "Conservation", size: (120, 26))]
    #[nwg_layout_item(layout: layout, row: 3, col: 0)]
    #[nwg_events(OnButtonClick: [LegionApp::apply_battery(SELF, CTRL)])]
    batt_conservation: nwg::RadioButton,

    #[nwg_control(text: "Normal", size: (100, 26))]
    #[nwg_layout_item(layout: layout, row: 3, col: 1)]
    #[nwg_events(OnButtonClick: [LegionApp::apply_battery(SELF, CTRL)])]
    batt_normal: nwg::RadioButton,

    #[nwg_control(text: "Rapid charge", size: (110, 26))]
    #[nwg_layout_item(layout: layout, row: 3, col: 2)]
    #[nwg_events(OnButtonClick: [LegionApp::apply_battery(SELF, CTRL)])]
    batt_rapid: nwg::RadioButton,

    // --- GPU overclock ---
    #[nwg_control(text: "GPU overclock (RTX 3060)", size: (220, 24))]
    #[nwg_layout_item(layout: layout, row: 4, col: 0, col_span: 3)]
    gpu_label: nwg::Label,

    #[nwg_control(text: "Core offset (MHz):", size: (130, 24))]
    #[nwg_layout_item(layout: layout, row: 5, col: 0)]
    core_label: nwg::Label,

    #[nwg_control(text: "0", size: (80, 24), flags: "VISIBLE|TAB_STOP")]
    #[nwg_layout_item(layout: layout, row: 5, col: 1)]
    core_input: nwg::TextInput,

    #[nwg_control(text: "Memory offset (MHz):", size: (140, 24))]
    #[nwg_layout_item(layout: layout, row: 6, col: 0)]
    mem_label: nwg::Label,

    #[nwg_control(text: "0", size: (80, 24), flags: "VISIBLE|TAB_STOP")]
    #[nwg_layout_item(layout: layout, row: 6, col: 1)]
    mem_input: nwg::TextInput,

    #[nwg_control(text: "Apply OC", size: (100, 30))]
    #[nwg_layout_item(layout: layout, row: 7, col: 0)]
    #[nwg_events(OnButtonClick: [LegionApp::apply_oc])]
    oc_apply: nwg::Button,

    #[nwg_control(text: "Reset OC", size: (100, 30))]
    #[nwg_layout_item(layout: layout, row: 7, col: 1)]
    #[nwg_events(OnButtonClick: [LegionApp::reset_oc])]
    oc_reset: nwg::Button,

    #[nwg_control(text: "Refresh", size: (100, 30))]
    #[nwg_layout_item(layout: layout, row: 7, col: 2)]
    #[nwg_events(OnButtonClick: [LegionApp::refresh_status])]
    refresh_btn: nwg::Button,

    // --- Status ---
    #[nwg_control(text: "", size: (340, 120), readonly: true, flags: "VISIBLE|VSCROLL")]
    #[nwg_layout_item(layout: layout, row: 8, col: 0, col_span: 3)]
    status_box: nwg::TextBox,
}

impl LegionApp {
    fn on_init(&self) {
        self.load_state();
        self.refresh_status();
    }

    fn load_state(&self) {
        if let Ok(mode) = power::get() {
            match mode.as_str() {
                "quiet" => self.power_quiet.set_check_state(nwg::RadioButtonState::Checked),
                "balance" => self.power_balance.set_check_state(nwg::RadioButtonState::Checked),
                "performance" => self.power_perf.set_check_state(nwg::RadioButtonState::Checked),
                _ => {}
            }
        }
        if let Ok(mode) = battery::get() {
            match mode.as_str() {
                "conservation" => self.batt_conservation.set_check_state(nwg::RadioButtonState::Checked),
                "normal" => self.batt_normal.set_check_state(nwg::RadioButtonState::Checked),
                "rapid" => self.batt_rapid.set_check_state(nwg::RadioButtonState::Checked),
                _ => {}
            }
        }
    }

    fn set_status(&self, text: &str) {
        self.status_box.set_text(text);
    }

    fn refresh_status(&self) {
        let mut lines = String::new();
        lines.push_str(&format!(
            "power mode:   {}\r\n",
            power::get().unwrap_or_else(|e| format!("error: {e}"))
        ));
        lines.push_str(&format!(
            "battery mode: {}\r\n",
            battery::get().unwrap_or_else(|e| format!("error: {e}"))
        ));
        if let Ok(g) = gpu_info_string() {
            lines.push_str(&g);
        } else {
            lines.push_str("gpu: unavailable\r\n");
        }
        self.set_status(&lines);
    }

    fn apply_power(&self, ctrl: &nwg::RadioButton) {
        let mode = match ctrl {
            c if c == &self.power_quiet => "quiet",
            c if c == &self.power_balance => "balance",
            _ => "performance",
        };
        match power::set(mode) {
            Ok(()) => self.refresh_status(),
            Err(e) => self.set_status(&format!("power error: {e}")),
        }
    }

    fn apply_battery(&self, ctrl: &nwg::RadioButton) {
        let mode = match ctrl {
            c if c == &self.batt_conservation => "conservation",
            c if c == &self.batt_normal => "normal",
            _ => "rapid",
        };
        match battery::set(mode) {
            Ok(()) => self.refresh_status(),
            Err(e) => self.set_status(&format!("battery error: {e}")),
        }
    }

    fn apply_oc(&self) {
        let core = self.core_input.text().trim().parse::<i32>().unwrap_or(0);
        let mem = self.mem_input.text().trim().parse::<i32>().unwrap_or(0);
        match gpu::overclock(core, mem) {
            Ok(()) => self.refresh_status(),
            Err(e) => self.set_status(&format!("gpu oc error: {e}")),
        }
    }

    fn reset_oc(&self) {
        self.core_input.set_text("0");
        self.mem_input.set_text("0");
        match gpu::overclock(0, 0) {
            Ok(()) => self.refresh_status(),
            Err(e) => self.set_status(&format!("gpu oc error: {e}")),
        }
    }

    fn on_close(&self) {
        nwg::stop_thread_dispatch();
    }
}

fn gpu_info_string() -> anyhow::Result<String> {
    use nvapi::{ClockFrequencyType, PhysicalGpu};
    nvapi::initialize()?;
    let gpu = PhysicalGpu::enumerate()?
        .into_iter()
        .next()
        .ok_or_else(|| anyhow::anyhow!("no NVIDIA gpu"))?;
    let mut s = format!("gpu: {}\r\n", gpu.full_name().unwrap_or_else(|_| "?".into()));
    if let Ok(freqs) = gpu.clock_frequencies(ClockFrequencyType::Current) {
        for (domain, khz) in freqs.iter() {
            if khz.0 > 0 {
                s.push_str(&format!("  {:?}: {} MHz\r\n", domain, khz.0 / 1000));
            }
        }
    }
    if let Ok(sensors) = gpu.thermal_settings(None) {
        if let Some(first) = sensors.first() {
            s.push_str(&format!("  temp: {}C\r\n", first.current_temperature.0));
        }
    }
    Ok(s)
}

fn main() {
    nwg::init().expect("failed to init native-windows-gui");
    nwg::Font::set_global_family("Segoe UI Variable Text").ok();
    let _app = LegionApp::build_ui(Default::default()).expect("failed to build UI");
    nwg::dispatch_thread_events();
}
