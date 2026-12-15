# Legion Control (`legionctl` & `legionctl-gui`)

Bộ công cụ điều khiển phần cứng gọn nhẹ, chuẩn **Microsoft Fluent Design 2** (Windows 11 Mica, Dark/Light System Theme, Segoe UI Variable, Per-Monitor V2 DPI), tối ưu riêng cho **Lenovo Legion 5 15ACH6H (`82JU` · BIOS `GKCN65WW` · Ryzen 5 5600H · RTX 3060 Laptop GPU)**.

Phát hành làm **2 phiên bản độc lập**:
- **`legionctl-gui.exe`**: Bản giao diện đầy đủ chuẩn **Fluent Design 2** + tích hợp bộ công cụ **Chụp màn hình & chú thích nhanh (`Ctrl + Shift + A`)** (có thể bật/tắt tùy ý).
- **`legionctl.exe`**: Bản dòng lệnh (**CLI thuần**, ~1.7 MB, không kèm thư viện UI hay công cụ chụp ảnh).

## Tính năng phần cứng (Cả CLI & UI)

- **Chế độ hiệu năng (Power Mode)**: Im lặng (`Quiet`) / Cân bằng (`Balance`) / Hiệu năng (`Performance`) qua WMI `LENOVO_GAMEZONE_DATA` (kèm xử lý lỗi chuyển trực tiếp `Quiet -> Performance` của EC).
- **Chế độ sạc pin (Battery Charge Mode)**: Bảo vệ pin 55–60% (`Conservation`) / Thường (`Normal`) / Sạc nhanh (`Rapid`) qua `\\.\EnergyDrv` (`0x831020F8`).
- **FnLock**: Bật/tắt trực tiếp qua `\\.\EnergyDrv` (`0x831020E8`, đảo bit 10 chuẩn Legion Gen 6).
- **Microphone**: Bật / tắt tiếng toàn bộ thiết bị thu âm đang hoạt động qua Windows CoreAudio WASAPI COM.
- **Camera**: Nhận diện trực tiếp trạng thái công tắc vật lý **E-Shutter** cạnh máy (USB PnP) kết hợp bật/chặn quyền Camera hệ thống Windows 11 (`ConsentStore\webcam` + PnP).
- **Điều khiển quạt tản nhiệt (`EC FE_D5` — tích hợp từ LegionFanControl v2)**:
  - Đọc trực tiếp tốc độ Quạt 1 / Quạt 2 (`RPM`) và nhiệt độ CPU/GPU thời gian thực.
  - Biểu đồ đường quạt 5 điểm kéo-thả trực quan theo từng chế độ (`Quiet` / `Balance` / `Performance`), hỗ trợ **Zero-RPM khi mát**, độ trễ nhiệt (`Hysteresis`) và gia tốc quạt, khóa trực tiếp trên EC (`0xFE00D5F4`) không tốn CPU nền.
  - Chế độ **Max Fan**, **Khóa RPM hiện tại** (`EC 0xAB`) và **Khôi phục quạt BIOS gốc**.
- **Ép xung GPU (RTX 3060 Ampere)**: Điều chỉnh `Core Offset` và `Memory Offset` trực tiếp qua bảng đường cong điện áp–xung nhịp `ClockBoostTable` V2 (`255` điểm Ampere) + mở khóa `SetBIOSOC`.

## Tính năng Chụp màn hình & Chú thích nhanh (Chỉ có trên `legionctl-gui.exe`)

- **Bật / Tắt hoàn toàn** ngay trong ứng dụng (khi tắt sẽ giải phóng hoàn toàn phím tắt `Ctrl + Shift + A` và khay hệ thống).
- **4 kiểu chụp**:
  1. **Vùng chọn / Cửa sổ thông minh (`Ctrl + Shift + A`)**: Tự bắt khung cửa sổ khi rê chuột hoặc kéo chọn tự do, kèm **Kính lúp điểm ảnh & lấy mã màu `#HEX` (phím `C`)**.
  2. **Chụp cửa sổ nhanh**
  3. **Chụp toàn màn hình** (tự chép Clipboard & lưu `Pictures\Screenshots`)
  4. **Chụp hẹn giờ 3 giây**
- **Thanh công cụ chú thích trực tiếp**: Khung chữ nhật, Elip, Mũi tên, Bút vẽ, **Đánh số bước (`1, 2, 3...`)**, Chèn chữ, **Che mờ thông tin nhạy cảm (`Mosaic`)**, Hoàn tác (`Ctrl+Z`), **Ghim ảnh nổi trên màn hình (`Pin` / `Ctrl+P`)**, Lưu PNG (`Ctrl+S`) và Sao chép (`Enter` / Nhấp đúp).
- **Khởi động cùng Windows (Auto Start)**: Đăng ký qua Windows Task Scheduler với quyền `HighestAvailable` (không hiện hộp thoại UAC khi mở máy, hoạt động cả khi dùng pin), hỗ trợ khởi động ngầm dưới System Tray (`--minimized`) và tùy chọn tự nạp lại cấu hình GPU OC & đường quạt EC khi đăng nhập.

## Sử dụng CLI (`legionctl.exe`)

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

## Build

Yêu cầu `.NET 8.0 SDK` trên Windows:

```powershell
# Build bản CLI thuần (legionctl.exe)
dotnet publish LegionCtl.Cli/LegionCtl.Cli.csproj -c Release -r win-x64 -o dist/cli

# Build bản Fluent Design 2 UI (legionctl-gui.exe)
dotnet publish LegionCtl.csproj -c Release -r win-x64 -o dist/gui
```

GPL-3.0. Inspired by LenovoLegionToolkit & LegionFanControl.
