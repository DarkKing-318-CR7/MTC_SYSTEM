# MTC Device Simulator (DEV4 Realtime & Heartbeat)

Mô phỏng thiết bị phần cứng đầu cuối (IoT/Smart Speaker/Android Device) trong hệ thống MTC System, giao tiếp realtime với backend qua SignalR Hub `/hubs/device` và REST Device Auth API `/api/device-auth`.

## Tính năng chính

1. **Xác thực thiết bị (Device Authentication)**:
   - Kích hoạt thiết bị bằng OTP 6 chữ số (`POST /api/device-auth/activate`).
   - Kích hoạt thiết bị bằng QR Token (`POST /api/device-auth/activate`).
   - Tự động làm mới Device JWT Access Token trước khi hết hạn (`POST /api/device-auth/refresh`).
   - Hỗ trợ truyền AccessToken hoặc RefreshToken trực tiếp qua cấu hình.
2. **Giao tiếp Realtime SignalR**:
   - Kết nối tới SignalR Hub: `/hubs/device`.
   - Cung cấp JWT Bearer qua `AccessTokenProvider`.
   - Tự động kết nối lại (`AutomaticReconnect`) với cơ chế exponential backoff: `0s, 2s, 5s, 10s, 30s`.
3. **Heartbeat định kỳ & Telemetry**:
   - Gửi heartbeat ngay khi kết nối thành công (`SendHeartbeat`).
   - Gửi heartbeat định kỳ (mặc định 20 giây < ngưỡng timeout 90 giây của backend).
   - Truyền tải telemetry: Mức âm lượng (`Volume`), vị trí GPS (`Latitude`, `Longitude`), địa chỉ IP, trạng thái phát bản tin (`PlayStatus`), dung lượng bộ nhớ trống.
4. **Nhận lệnh Realtime & Xác nhận (Command ACK)**:
   - Lắng nghe sự kiện `ReceiveCommand` từ máy chủ.
   - **`SetVolume`**: Kiểm tra giá trị âm lượng (0–100), cập nhật âm lượng nội bộ, gửi ACK `Success`, gửi heartbeat cập nhật ngay lập tức.
   - **`Reboot`**: Gửi ACK `Success`, mô phỏng tắt phần cứng (ngắt kết nối vận chuyển SignalR 3 giây), sau đó tự khởi động lại và kết nối lại hub, phát heartbeat trực tiếp.
   - **Lệnh không hỗ trợ**: Gửi ACK `Rejected` kèm thông báo lỗi ngắn gọn, không làm crash simulator.
5. **Bảo mật**:
   - Che mật khẩu, token, OTP khi in log ra console (chỉ in 6 ký tự đầu + `...` + 4 ký tự cuối).

## Hướng dẫn sử dụng

### 1. Chạy với Biến môi trường

```powershell
$env:MTC_SIM_BASE_URL = "http://localhost:5006"
$env:MTC_SIM_DEVICE_CODE = "DEV-001"
$env:MTC_SIM_OTP = "123456"
dotnet run --project D:\Download_E\HKDN\MTC_SYSTEM-dev4-device-realtime\MTC_DeviceSimulator\MTC_DeviceSimulator.csproj
```

### 2. Chạy với Tham số dòng lệnh (CLI Arguments)

```powershell
dotnet run --project D:\Download_E\HKDN\MTC_SYSTEM-dev4-device-realtime\MTC_DeviceSimulator\MTC_DeviceSimulator.csproj -- --device-code DEV-001 --otp 123456 --heartbeat-seconds 20
```

### 3. Bảng cấu hình

| Tham số CLI | Biến môi trường | Mặc định | Ý nghĩa |
|---|---|---|---|
| `--base-url` | `MTC_SIM_BASE_URL` | `http://localhost:5006` | URL gốc của backend API |
| `--device-code` | `MTC_SIM_DEVICE_CODE` | *(bắt buộc)* | Mã thiết bị đăng ký trong hệ thống |
| `--otp` | `MTC_SIM_OTP` | | OTP 6 chữ số để kích hoạt |
| `--qr-token` | `MTC_SIM_QR_TOKEN` | | Token QR để kích hoạt |
| `--access-token` | `MTC_SIM_ACCESS_TOKEN` | | Device JWT có sẵn |
| `--refresh-token`| `MTC_SIM_REFRESH_TOKEN`| | Refresh token có sẵn |
| `--heartbeat-seconds`| `MTC_SIM_HEARTBEAT_SECONDS` | `20` | Chu kỳ gửi heartbeat (giây) |
| `--volume` | `MTC_SIM_VOLUME` | `50` | Âm lượng ban đầu (0-100) |
| `--lat` | `MTC_SIM_LATITUDE` | `10.762622` | Tọa độ vĩ độ |
| `--lng` | `MTC_SIM_LONGITUDE` | `106.660172` | Tọa độ kinh độ |
| `--ip` | `MTC_SIM_IP_ADDRESS` | `127.0.0.1` | Địa chỉ IP mô phỏng |
