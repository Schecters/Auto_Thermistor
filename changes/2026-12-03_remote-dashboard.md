# 2026-12-03 — ตั้งค่า / ดูสถานะ / ส่งผลเทส ผ่าน Automation Dashboard (หน้า Test Config)

## ต้องการ
- ตั้งค่าเครื่องนี้จากหน้าเว็บ Automation Dashboard (หน้า **Test Config** เดียวกับ Chroma 19036) ได้ ไม่ต้องเดินมาที่เครื่อง
- ดูสถานะสดจากเว็บ (PLC / Keyence / DMM, โหมด, พนักงาน, ผลล่าสุด, OK / NG ของกะ, คิว MES)
- เก็บผลเทสทุกชิ้นบน server (SN, PASS / FAIL, ค่าวัดราย step)
- คอมนี้ **เปลี่ยน IP (DHCP) ทุก ~3 เดือน** → โปรแกรมเป็นคนบอก server เองว่า IP / ชื่อ / Line คืออะไร
- heartbeat ตั้งได้ **1-10 นาที**

## วิธีทำ (แบบเดียวกับ Chroma Station)
- server ต่อเข้าเครื่องนี้ผ่าน **HTTPS port 8444** (โปรแกรมเปิดเอง — `TcpListener` + `SslStream` ไม่ต้องตั้ง netsh / ไม่ต้องรันแบบ admin)
  - certificate self-signed สร้างครั้งแรกเก็บที่ `C:\ProgramData\ThermistorStation\station.pfx` (อายุ 10 ปี) — server **pin SHA-256** ของ cert นี้ตอนลงทะเบียน
  - ทุก request ต้องมี `X-Api-Key` (key ที่ Dashboard ให้ตอนลงทะเบียน, เก็บเข้ารหัส DPAPI)
  - `GET /api/v1/status`, `GET /api/v1/config`, `PUT /api/v1/config` (กำลังทดสอบ = ตอบ 409)
- โปรแกรมส่งขึ้น server (`https://10.204.206.1:5173`):
  - `POST /api/chroma/heartbeat` ทุก 1-10 นาที (สุ่ม ±20%) + ทันทีตอนเปิดโปรแกรม / IP เปลี่ยน / บันทึกค่าตั้ง
    `{ kind: "thermistor", ip, port, name, line, heartbeatSec, version, mode, state, outboxPending }` → server อัปเดต IP / ชื่อ / Line ตาม
    `ip` = IP ของการ์ดที่ใช้ต่อ server (ไม่ใช่การ์ดแลนไป PLC 192.168.1.x)
  - `POST /api/chroma/ingest` — `test_run` (ผลเทสทุกชิ้น) และ `config_change` (แก้ค่าจากเว็บ) เก็บลงไฟล์ `outbox.jsonl` ก่อนส่ง (server ล่ม / เน็ตหลุด = ส่งทีหลัง ไม่หาย)
  - certificate ของ server: pin SHA-256 / เว้นว่าง = ดึงจาก server เองแบบตรวจลายเซ็น HMAC (`/api/chroma/server-cert/signed`) เหมือน Chroma
- ค่าที่แก้จากเว็บได้: PLC IP / Port / Slave, ที่อยู่ MN1-12, Keyence IP / Port, DMM (USB), MES / No MES, Line / Station / MO, Delay ส่ง MES, Manual / Auto, Popup, Step (recipe)
  - ทำบน UI thread แล้วเรียก `Save*Settings()` เดิม → ไฟล์ `.cfg` เดิมเปลี่ยนเหมือนตั้งที่หน้าเครื่อง
  - เปลี่ยน PLC / Keyence / DMM → ต่อใหม่ให้เอง · เปลี่ยน Line = พนักงานต้องตรวจสิทธิ์ใหม่ (เหมือนเปลี่ยนที่หน้าเครื่อง)
  - MES / Manual-Auto / Popup / MO ไม่ได้จำข้ามการปิดโปรแกรม (เหมือนเดิม)
- หน้าตั้งค่าการเชื่อม Dashboard: ปุ่ม **Dashboard** บนแถบหัว (ต้องปลดล็อก Setting + Login ME / ADMIN ก่อน)
  Station ID, API key, Server URL, Server cert SHA-256 (เว้นว่างได้), ชื่อเครื่อง, Line, heartbeat (นาที), port, IP อัตโนมัติ, SHA-256 ของเครื่องนี้

## ไฟล์
- ใหม่ `Themister_Real/Remote/*.cs` (RemoteSettings, StationCert, MiniHttpsServer, ServerLink, RemoteAgent, RemoteSettingsForm), `Themister_Real/Form2.Remote.cs` (ส่วนของ Form2 ที่ต่อกับ Dashboard)
- `Themister_Real/Form2.cs` — เรียกเริ่ม / ปิด agent + ส่งผลเทสตอนจบ (แก้น้อยที่สุด)
- `Themister_Real/Themister_Real.csproj` — เพิ่มไฟล์ + reference `System.Security`
- `CLAUDE.md`, `README.md`

## ต้องทำที่เครื่องครั้งเดียว
- เปิด Windows Firewall ขาเข้า TCP 8444 (รันใน PowerShell แบบ Administrator):
  `netsh advfirewall firewall add rule name="Themister Dashboard 8444" dir=in action=allow protocol=TCP localport=8444`
- ลงทะเบียนที่ Dashboard (Test Config → + เพิ่ม → ชนิด Thermistor → IP เครื่องนี้ port 8444 → ตรวจเครื่อง → เทียบ SHA-256 กับหน้า Dashboard ของโปรแกรม) แล้วใส่ Station ID + API key ในโปรแกรม
