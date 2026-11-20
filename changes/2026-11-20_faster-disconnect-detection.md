# 2026-11-20 — ตรวจจับ PLC / Keyence หลุดให้เร็วขึ้น + ต่อใหม่เอง

## ปัญหาเดิม
- **Keyence:** เปิด KeepAlive แต่ใช้ค่า Default ของ Windows (เริ่มตรวจหลังเงียบ 2 ชั่วโมง) → สาย LAN หลุด / Scanner ดับ ต้องรอ ~2 ชั่วโมงถึงรู้, หลุดแล้วไม่ต่อใหม่เอง
- **PLC:** Polling วนตราบที่ `tcpClient.Connected` เป็น true แต่ Read Timeout ไม่ทำให้ `Connected` เป็น false → สายหลุดต้องรอ TCP ส่งซ้ำจนครบ (~20–30 วิ) และระหว่างนั้นอ่าน MN ทีละตัว Timeout ตัวละ 2 วิ
- **PLC:** Polling หลุดแล้ว → ไฟ MN เป็นเทาอย่างเดียว ไฟสถานะ PLC ยังเขียว ปุ่มยังเป็น "Disconnect", `isPolling` ค้างเป็น true (ต่อใหม่แล้ว Polling ไม่เริ่ม), ไม่ต่อใหม่เอง
- **PLC:** `tcpClient.Connect` ไม่มี Timeout (IP ที่ไม่มีเครื่องรอ ~21 วิ)

## สิ่งที่จะแก้
- `KeyenceScanner.ConnectAsync`: ตั้ง KeepAlive เอง — เริ่มตรวจหลังเงียบ 2 วิ, ตรวจซ้ำทุก 1 วิ, 3 ครั้ง (`TCP_KEEPCNT`, Windows 10 1703+; ถ้าไม่รองรับใช้ 10 ครั้งของ Windows) → หลุดรู้ใน ~5 วิ (สูงสุด ~12 วิ)
- PLC Polling: อ่าน M3031 ไม่สำเร็จติดกัน 2 ครั้ง (~4 วิ) → ถือว่าหลุด; รอบที่อ่าน M3031 ไม่ได้ข้ามการอ่าน MN
- PLC หลุด (ไม่ได้กด Disconnect) → `HandlePlcConnectionLost`: หยุด Sequence ที่ค้าง, ปิด Connection, `isPolling = false`, ไฟสถานะแดง, ปุ่มกลับเป็น "Connect"
- `ConnectPlcAsync`: Connect Timeout 3 วิ + กันเรียกซ้อน (`isPlcConnecting`)
- Timer `connectionWatchTimer` ทุก 3 วิ: PLC / Keyence ไม่ได้เชื่อมต่อ และผู้ใช้ไม่ได้กด Disconnect เอง → ต่อใหม่แบบเงียบ (เหมือน DMM)
  - `isPlcConnectWanted` / `isKeyenceConnectWanted` = true ตอนเปิดโปรแกรมและเมื่อกด Connect, false เมื่อกด Disconnect
  - ต่อใหม่แบบเงียบของ Keyence ไม่เปลี่ยนข้อความปุ่มเป็น "Connecting..." (ไม่ให้กะพริบ)

## เวลาที่จะรู้ว่าหลุด (หลังแก้)
| อุปกรณ์ | ก่อน | หลัง |
|---|---|---|
| PLC (สายหลุด / ดับ) | ~20–30 วิ, ไม่ต่อใหม่ | ~4 วิ, ต่อใหม่ทุก 3 วิ |
| Keyence (สายหลุด / ดับ) | ~2 ชั่วโมง, ไม่ต่อใหม่ | ~5 วิ, ต่อใหม่ทุก 3 วิ |
| DMM | ≤ 2 วิ | ไม่เปลี่ยน |

## ไฟล์ที่แก้
- `Themister_Real/KeyenceScanner.cs`
- `Themister_Real/Form2.cs` — Polling, `ConnectPlcAsync`, ปุ่ม Connect PLC / Keyence, Timer ต่อใหม่
- `CLAUDE.md`, `README.md`
