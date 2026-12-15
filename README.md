# Legion Control (`legionctl` & `legionctl-gui`)

**[English](#english) | [Tiếng Việt](#tiếng-việt)**

---

## English

Lightweight, native **Microsoft WinUI 3 (Windows App SDK 1.8)** hardware controller and screen capture utility tailored specifically for the **Lenovo Legion 5 15ACH6H (`82JU` · BIOS `GKCN65WW` · AMD Ryzen 5 5600H · NVIDIA GeForce RTX 3060 Laptop GPU)** on Windows 11.

Built with native Windows 11 **Mica** backdrop, custom tall `AppWindowTitleBar`, system Dark/Light & Accent theme synchronization, `PerMonitorV2` high-DPI scaling, and instant **English / Vietnamese (`EN` / `VI`)** live language switching.

### Editions

- **`legionctl-gui.exe` (~9.8 MB — Native WinUI 3 Single-File)**: Full Windows 11 WinUI 3 interface + built-in **Quick Screen Capture & Annotation Suite (`Ctrl + Shift + A`)** + **UAC-free Auto Start**.
- **`legionctl.exe` (~1.8 MB — Pure CLI)**: Lightweight command-line hardware controller with zero UI or screen capture dependencies.

### Hardware Features (CLI & GUI)

- **Thermal & Power Mode**: `Quiet` / `Balance` / `Performance` via `LENOVO_GAMEZONE_DATA` WMI (includes EC workaround for direct `Quiet -> Performance` transitions).
- **Battery Charge Mode**: `Conservation` (55–60% limit) / `Normal` / `Rapid Charge` via `\\.\EnergyDrv` (`0x831020F8`), with live battery `%` and AC adapter status.
- **FnLock**: Direct hardware toggle via `\\.\EnergyDrv` (`0x831020E8`, Gen 6 inverted bit-10 handling).
- **Microphone Privacy**: System-wide capture mute/unmute across all active audio endpoints via Windows CoreAudio WASAPI COM.
- **Camera Privacy & E-Shutter**: Live detection of the physical right-side **E-Shutter** hardware USB cut-off switch combined with Windows 11 Camera consent & PnP control.
- **EC Fan Control (`FE_D5`)**:
  - Real-time Fan 1 / Fan 2 RPM and CPU/GPU temperature telemetry.
  - Interactive 5-point drag-and-drop fan curve per profile (`Quiet` / `Balance` / `Performance`), **Zero-RPM idle** (`0x7F` IC sensor override), hysteresis & acceleration tuning, locked directly onto EC RAM (`0xFE00D5F4`) with zero background CPU polling.
  - **Max Fan** boost, **Lock Current RPM** (`EC 0xAB`), and **Restore Stock BIOS Curve**.
- **RTX 3060 Ampere GPU Overclock**: Core & Memory clock offsets applied directly to NVIDIA's 255-point V/F `ClockBoostTable` V2 + automatic `SetBIOSOC` unlock.

### GUI-Exclusive Features (`legionctl-gui.exe`)

- **Quick Screen Capture & Annotation (`Ctrl + Shift + A`)**:
  - Can be **enabled or disabled** anytime inside the app (completely releases the global `Ctrl + Shift + A` shortcut and System Tray icon when disabled).
  - 4 capture modes: **Region / Smart Window Snip (`Ctrl + Shift + A`)**, **Window Snip**, **Full Screen**, and **3-Second Delayed Capture**.
  - Pixel magnifier loupe with `#HEX` color copy (press `C`), inline annotation toolbar (Rectangle, Ellipse, Arrow, Freehand Pen, **Step Counter `1, 2, 3...`**, Text, **Mosaic Pixelate Blur**, Undo `Ctrl+Z`), **Pin to Screen (`Ctrl+P` — scrollable zoom Always-on-Top window)**, Save PNG (`Ctrl+S`), and Copy (`Enter` / Double-click).
- **Start with Windows (Auto Start)**: Registers a `HighestAvailable` Windows Scheduled Task so the app starts at logon **without UAC prompts** (works on battery power), supports silent **Start Minimized to System Tray (`--minimized`)**, and optionally restores saved GPU OC & EC fan curves on boot.
- **Bilingual UI (`EN` / `VI`)**: Switch between English and Vietnamese instantly from the title bar.

### CLI Usage (`legionctl.exe`)

```powershell
.\legionctl.exe status
.\legionctl.exe power performance
.\legionctl.exe battery conservation
.\legionctl.exe fnlock on
.\legionctl.exe mic off
.\legionctl.exe camera on
.\legionctl.exe gpu oc --core 100 --memory 200
.\legionctl.exe gpu reset
.\legionctl.exe fan curve
.\legionctl.exe fan auto
```

---

## Tiếng Việt

Bộ công cụ điều khiển phần cứng gọn nhẹ sử dụng **Microsoft WinUI 3 (Windows App SDK 1.8)** chính chủ cho Windows 11 (nền Mica, thanh tiêu đề cao chuẩn Windows 11, tự động đồng bộ màu Accent & giao diện Sáng/Tối, chuẩn độ phân giải cao `PerMonitorV2` DPI, chuyển đổi ngôn ngữ trực tiếp **Tiếng Việt / English** ngay trên thanh tiêu đề), tối ưu riêng cho **Lenovo Legion 5 15ACH6H (`82JU` · BIOS `GKCN65WW` · Ryzen 5 5600H · RTX 3060 Laptop GPU)**.

### Hai phiên bản phát hành độc lập

- **`legionctl-gui.exe` (~9.8 MB — WinUI 3 Single-File)**: Bản giao diện đầy đủ **Microsoft WinUI 3** + bộ công cụ **Chụp màn hình & chú thích nhanh (`Ctrl + Shift + A`)** + **Khởi động cùng Windows (`Auto Start`)**.
- **`legionctl.exe` (~1.8 MB — Bản CLI thuần)**: Chỉ chứa bộ điều khiển phần cứng qua dòng lệnh, không kèm thư viện giao diện hay công cụ chụp ảnh.

### Tính năng phần cứng (Cả CLI & UI)

- **Chế độ hiệu năng (Power Mode)**: Im lặng (`Quiet`) / Cân bằng (`Balance`) / Hiệu năng (`Performance`) qua WMI `LENOVO_GAMEZONE_DATA` (kèm xử lý lỗi chuyển trực tiếp `Quiet -> Performance` của EC).
- **Chế độ sạc pin (Battery Charge Mode)**: Bảo vệ pin 55–60% (`Conservation`) / Thường (`Normal`) / Sạc nhanh (`Rapid`) qua `\\.\EnergyDrv` (`0x831020F8`).
- **FnLock**: Bật/tắt trực tiếp qua `\\.\EnergyDrv` (`0x831020E8`, đảo bit 10 chuẩn Legion Gen 6).
- **Microphone**: Bật / tắt tiếng toàn bộ thiết bị thu âm đang hoạt động qua Windows CoreAudio WASAPI COM.
- **Camera**: Nhận diện trực tiếp trạng thái công tắc vật lý **E-Shutter** cạnh phải máy (USB PnP) kết hợp bật/chặn quyền Camera hệ thống Windows 11 (`ConsentStore\webcam` + PnP).
- **Điều khiển quạt tản nhiệt (`EC FE_D5`)**:
  - Đọc trực tiếp tốc độ Quạt 1 / Quạt 2 (`RPM`) và nhiệt độ CPU/GPU thời gian thực.
  - Biểu đồ đường quạt 5 điểm kéo-thả trực quan theo từng chế độ (`Quiet` / `Balance` / `Performance`), hỗ trợ **Zero-RPM khi mát**, độ trễ nhiệt (`Hysteresis`) và gia tốc quạt, khóa trực tiếp trên thanh ghi EC (`0xFE00D5F4`) không tốn CPU nền.
  - Chế độ **Max Fan**, **Khóa RPM hiện tại** (`EC 0xAB`) và **Khôi phục quạt BIOS gốc**.
- **Ép xung GPU (RTX 3060 Ampere)**: Điều chỉnh `Core Offset` và `Memory Offset` trực tiếp qua bảng đường cong điện áp–xung nhịp `ClockBoostTable` V2 (`255` điểm Ampere) + tự mở khóa `SetBIOSOC`.

### Tính năng riêng trên bản giao diện (`legionctl-gui.exe`)

- **Chụp màn hình & Chú thích nhanh (`Ctrl + Shift + A`)**:
  - **Bật / Tắt chủ động** ngay trong ứng dụng (tự giải phóng phím tắt toàn cục và khay hệ thống khi tắt).
  - 4 chế độ chụp: **Vùng chọn / Cửa sổ thông minh (`Ctrl + Shift + A`)**, **Chụp cửa sổ nhanh**, **Chụp toàn màn hình**, **Chụp hẹn giờ 3 giây**.
  - Kính lúp điểm ảnh kèm sao chép mã màu `#HEX` (phím `C`), thanh công cụ vẽ trực tiếp (Khung chữ nhật, Elip, Mũi tên, Bút vẽ, **Đánh số bước `1, 2, 3...`**, Chèn chữ, **Che mờ `Mosaic`**, Hoàn tác `Ctrl+Z`), **Ghim ảnh nổi trên màn hình (`Pin` / `Ctrl+P`)**, Lưu PNG (`Ctrl+S`) và Sao chép (`Enter` / Nhấp đúp).
- **Khởi động cùng Windows (Auto Start)**: Đăng ký qua Windows Task Scheduler với quyền `HighestAvailable` (không hỏi lại UAC khi mở máy, hoạt động cả khi dùng pin), hỗ trợ khởi động thu gọn dưới System Tray (`--minimized`) và tự nạp lại cấu hình GPU OC & đường quạt EC khi đăng nhập.
- **Song ngữ Việt – Anh (`VI` / `EN`)**: Chuyển đổi tức thì ngay góc trên thanh tiêu đề mà không cần khởi động lại ứng dụng.

---

## Build

Requires `.NET 8.0 SDK` + `Windows App Runtime 1.8` on Windows 10/11 x64:

```powershell
powershell -ExecutionPolicy Bypass -File .\build-release.ps1
```

GPL-3.0. Inspired by LenovoLegionToolkit & LegionFanControl.
