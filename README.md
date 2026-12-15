# Legion Control (`legionctl` & `legionctl-gui` — WinUI 3)

Bộ công cụ điều khiển phần cứng gọn nhẹ sử dụng **Microsoft WinUI 3 (Windows App SDK 1.8)** chính chủ cho Windows 11 (Mica Backdrop, Tall Custom TitleBar, System Accent & Dark/Light Theme, `ThemeShadow`, Per-Monitor V2 DPI), tối ưu riêng cho **Lenovo Legion 5 15ACH6H (`82JU` · BIOS `GKCN65WW` · Ryzen 5 5600H · RTX 3060 Laptop GPU)**.

Phát hành làm **2 phiên bản độc lập**:
- **`legionctl-gui.exe` (~9.8 MB — WinUI 3 Single-File)**: Bản giao diện đầy đủ **Microsoft WinUI 3** + bộ công cụ **Chụp màn hình & chú thích nhanh (`Ctrl + Shift + A`)** + **Auto Start**.
- **`legionctl.exe` (~1.8 MB — Bản CLI thuần)**: Chỉ chứa bộ điều khiển phần cứng qua dòng lệnh, không kèm thư viện UI hay công cụ chụp ảnh.

## Tính năng phần cứng (Cả CLI & UI)

- **Chế độ hiệu năng (Power Mode)**: Im lặng (`Quiet`) / Cân bằng (`Balance`) / Hiệu năng (`Performance`) qua WMI `LENOVO_GAMEZONE_DATA` (kèm xử lý lỗi chuyển trực tiếp `Quiet -> Performance` của EC).
- **Chế độ sạc pin (Battery Charge Mode)**: Bảo vệ pin 55–60% (`Conservation`) / Thường (`Normal`) / Sạc nhanh (`Rapid`) qua `\\.\EnergyDrv` (`0x831020F8`).
- **FnLock**: Bật/tắt trực tiếp qua `\\.\EnergyDrv` (`0x831020E8`, đảo bit 10 chuẩn Legion Gen 6).
- **Microphone**: Bật / tắt tiếng toàn bộ thiết bị thu âm đang hoạt động qua Windows CoreAudio WASAPI COM.
- **Camera**: Nhận diện trực tiếp trạng thái công tắc vật lý **E-Shutter** cạnh máy (USB PnP) kết hợp bật/chặn quyền Camera hệ thống Windows 11 (`ConsentStore\webcam` + PnP).
- **Điều khiển quạt tản nhiệt (`EC FE_D5`)**:
  - Đọc trực tiếp tốc độ Quạt 1 / Quạt 2 (`RPM`) và nhiệt độ CPU/GPU thời gian thực.
  - Biểu đồ đường quạt 5 điểm kéo-thả trực quan theo từng chế độ (`Quiet` / `Balance` / `Performance`), hỗ trợ **Zero-RPM khi mát**, độ trễ nhiệt (`Hysteresis`) và gia tốc quạt, khóa trực tiếp trên EC (`0xFE00D5F4`) không tốn CPU nền.
  - Chế độ **Max Fan**, **Khóa RPM hiện tại** (`EC 0xAB`) và **Khôi phục quạt BIOS gốc**.
- **Ép xung GPU (RTX 3060 Ampere)**: Điều chỉnh `Core Offset` và `Memory Offset` trực tiếp qua bảng đường cong điện áp–xung nhịp `ClockBoostTable` V2 (`255` điểm Ampere) + mở khóa `SetBIOSOC`.

## Tính năng trên `legionctl-gui.exe` (WinUI 3)

- **Chụp màn hình & Chú thích nhanh (`Ctrl + Shift + A`)**:
  - Có thể **bật / tắt hoàn toàn** ngay trong ứng dụng (tự giải phóng phím tắt toàn cục và khay hệ thống khi tắt).
  - 4 chế độ chụp: **Vùng chọn / Cửa sổ thông minh (`Ctrl + Shift + A`)**, **Chụp cửa sổ nhanh**, **Chụp toàn màn hình**, **Chụp hẹn giờ 3 giây**.
  - Kính lúp điểm ảnh kèm sao chép mã màu `#HEX` (phím `C`), thanh công cụ vẽ trực tiếp (Khung chữ nhật, Elip, Mũi tên, Bút vẽ, **Đánh số bước `1, 2, 3...`**, Chèn chữ, **Che mờ `Mosaic`**, Hoàn tác `Ctrl+Z`), **Ghim ảnh nổi trên màn hình (`Pin` / `Ctrl+P`)**, Lưu PNG (`Ctrl+S`) và Sao chép (`Enter` / Nhấp đúp).
- **Khởi động cùng Windows (Auto Start)**: Đăng ký qua Windows Task Scheduler với quyền `HighestAvailable` (không hỏi lại UAC khi đăng nhập, hỗ trợ chạy trên Pin), khởi động thu gọn dưới System Tray (`--minimized`) và tùy chọn tự nạp lại cấu hình GPU OC & đường quạt EC khi mở máy.

## Build

Yêu cầu `.NET 8.0 SDK` + `Windows App Runtime 1.8` trên Windows 11:

```powershell
powershell -ExecutionPolicy Bypass -File .\build-release.ps1
```

GPL-3.0. Inspired by LenovoLegionToolkit & LegionFanControl.
