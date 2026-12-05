# CLAUDE.md

โปรแกรม Themister_Real (WinForms .NET Framework) ทดสอบ Thermistor ผ่าน PLC (Modbus TCP / NModbus), DMM USB (Picotest M352xA / Chroma 12061), Barcode Scanner (USB Keyboard Wedge + Keyence SR-X100W ผ่าน LAN) และส่งผลไป MES

## โครงสร้าง / กติกา
- `Themister_Real/Form2.cs` — หน้าทดสอบหลัก (เกือบทุก Logic อยู่ที่นี่), `Form1.cs` — Login (ME/ADMIN) เปิดเป็น Popup จาก `btSetting`, `KeyenceScanner.cs` — TCP Client ของ Keyence
- เขียนแผนใน `changes/YYYY-MM-DD_<ชื่อ>.md` **ก่อน** แก้โค้ดทุกครั้ง แล้วเพิ่มลิงก์ใน Change log ของ `README.md`
- เลี่ยงการแก้ `Form2.Designer.cs` (Visual Studio Designer เขียนทับ) — ปรับสี/สไตล์ใน `ApplyTheme()` ของ `Form2.cs` แทน แก้ Designer เฉพาะตอนเพิ่ม Control ใหม่
- แก้เสร็จ (Build ผ่าน) ทุกครั้ง → `git commit` แล้ว `git push` ขึ้น remote ทันที ไม่ต้องรอให้สั่ง
- `Form2.cs` ใช้ Line ending แบบ CRLF
- Build: `MSBuild Themister_Real\Themister_Real.csproj /p:Configuration=Debug` (ไฟล์ `.pfx` ไม่อยู่ใน repo — ถ้า Signing พังให้สร้าง Test Certificate ใหม่)

## Flow ชิ้นงานปัจจุบัน (ตั้งแต่ 2026-11-10)
```
[Auto] PLC: M3031 = 1 (ชิ้นงานพร้อมที่ Station) → เริ่มทันที ไม่รอ Barcode
  → SN ที่สแกนมาก่อน (_pendingBarcode) = "ERROR"? → FAIL + M3030
  → (โหมด MES) ยังไม่เลือก Line / Station / MO → Popup + M3030 (ไม่ยิง routing-check แล้ว)
  → ทดสอบตาม Step (Keyence สแกนมาระหว่างนี้ → เป็น SN ของชิ้นนี้)
  → ยังไม่มี SN → "Waiting Barcode..." รอสูงสุด 10 วิ (ไม่มา → FAIL "No Barcode", ได้ "ERROR" → FAIL — ไม่ส่ง MES + M3030)
  → PASS: M3030 ทันที + (โหมด MES) เข้าคิวส่ง MES (dgvMesQueue ใต้ "Delay :")
  → FAIL: cbPopup = Popup → OK = เข้าคิวส่ง FAIL, Cancel = ไม่ส่ง → ทั้งสองกรณีสั่ง M3030
          cbPopup = No Popup → M3030 ทันที + เข้าคิวส่ง FAIL
  → คิวส่ง MES ทำงานขนาน (Timer 200 ms): ส่งเมื่อครบ "เวลาได้รับ SN + Delay", ไม่สำเร็จ → 0.5 วิ ส่งซ้ำ 1 ครั้ง; ชิ้นถัดไปทดสอบได้ทันที
  → PLC ดีดชิ้นงานออก → M3031 = 0 → รับชิ้นถัดไป (1 รอบ M3031 ON = 1 ชิ้น)

[Manual / ปุ่ม Start] ทดสอบ → รอ Delay (นับจากตอนสแกน/กด Start) → ส่ง MES (ส่งซ้ำ 1 ครั้ง) → M3030 (FAIL ก็สั่ง M3030)
```
- **M3031** (Coil 3031, `PlcPartReadyAddress`) = PLC แจ้งชิ้นงานพร้อม → สัญญาณเริ่มทดสอบ
- **M3030** (Coil 3030, `PlcReleaseAddress`) = สั่ง PLC ดีดชิ้นงานออกจาก Station — ต้องส่งทุกครั้งที่ไม่ผ่าน/ผิดพลาด ยกเว้น: ผู้ใช้กด Stop, ยังไม่ผ่านการตรวจพนักงาน, PLC ไม่ได้เชื่อมต่อ- โหมด Manual / Auto (`cbManualAuto`): **Manual** = Scanner USB เท่านั้น สแกนแล้วทดสอบทันที ไม่รอ M3031 (สแกนระหว่างทดสอบ → "Busy - Scan Again" ไม่เก็บไว้รอ), **Auto** = Keyence เท่านั้น ใช้ Flow ด้านบน (ตั้งแต่ 2026-11-09)
- ปุ่ม Start บนหน้าจอ = ทดสอบ SN ใน `txtBarcode` ทันที (ไม่รอ M3031)
- ต้องผ่านการตรวจพนักงาน (`txtEMPID` + Enter → API `operator-data`) ก่อนจึงสแกน/Start ได้

## ปัญหาที่แก้แล้ว
รายละเอียดแต่ละเรื่องอยู่ใน `changes/`

| วันที่ | ปัญหา | สาเหตุ | แก้อย่างไร |
|---|---|---|---|
| 10-15 | ป้าย PASS/FAIL แสดงแค่ "REA" แทน "READY" | ธีมใหม่ปิด AutoSize + ฟอนต์ Segoe UI ตัวหนากว้างกว่ากล่อง | คำนวณขนาดฟอนต์ให้พอดีกล่องทุกครั้งที่ข้อความ/ขนาดหน้าต่างเปลี่ยน (`FitPassFailFont`) |
| 10-15 | ป้ายค้างที่ "TEST" เมื่อ Sequence ไม่ครบ / กด Stop แล้วขึ้น "Execution Error" | ไม่ Reset ป้ายใน `finally` / ดักแค่ `TaskCanceledException` | Reset เป็น READY เมื่อไม่มีผล, ดัก `OperationCanceledException` |
| 10-15 | JSON พังถ้า SN/รหัสผ่านมี `"` หรือ `\` | ต่อ JSON ด้วย string | ใช้ `JsonSerializer` ทั้ง Login และ Update Route |
| 10-15 | Keyence ต้องใช้ SDK + DLL 3 ตัว + บังคับ x86 | — | เลิกใช้ SDK อ่าน TCP Data Port 9004 ตรง (ASCII ปิดท้าย CR) ด้วย `TcpClient`, KeepAlive, Event `Disconnected` (Port นี้ไม่ใช่ Modbus) |
| 10-15 | Keyence ส่ง "ERROR" แล้วไลน์ค้างรอ PLC | แค่แสดง "Scan Error" | ทำเหมือน Scanner USB: FAIL + M3030 |
| 10-16 | Chroma 12061 Connect ได้แต่วัดค่าไม่ได้ | เลือก Interrupt-IN แทน Bulk-IN, Timeout 1.5 s สั้นไป, `SYST:REM` ทำให้ Chroma error, ไม่ส่ง USB488 `REN_CONTROL` | เลือก Bulk Endpoint ตัวแรก, Timeout 3 s, ส่ง `REN_CONTROL` + `*IDN?`, ส่ง `SYST:REM` เฉพาะ Picotest, เพิ่มปุ่ม Test |
| 10-16 | เลือก DMM เองไม่ได้ + Popup "USB DMM Disconnected" วนซ้ำ | หาอุปกรณ์จาก VID/PID ตายตัว | Dropdown `cbThermistorUsb` จาก SetupAPI, จำค่าใน `thermistor_config.cfg`, ลบ Popup ใช้ไฟสถานะแทน, Monitor ต่อใหม่เองแบบเงียบ (ยกเว้นกด Disconnect) |
| 10-20 | ผู้ใช้ทั่วไปเปลี่ยน Popup / No Popup ได้ง่าย | `cbPopup` แสดงตลอด | ซ่อนไว้ คลิก "Modbus TCP" (`label15`) 3 ครั้งเพื่อแสดง (นับด้วย `MouseDown`) |
| 10-26 | ต้อง Login ME/ADMIN ก่อนเข้าหน้าทดสอบ, ไม่ได้ตรวจสิทธิ์พนักงาน | — | เปิด Form2 ทันที, ล็อก Line/Station/MO/MES (ปลดด้วย `btSetting` + Login), ตรวจพนักงานผ่าน API `operator-data` (Station THM) |
| 10-27 | ตรวจพนักงานผ่านแล้ว สแกนด้วย USB ไม่ได้ บาร์โค้ดไปต่อท้ายใน `txtEMPID` | Focus ค้างใน `txtEMPID` ตัวดักบาร์โค้ดจึงข้าม | ตรวจผ่านแล้วย้าย Focus ไป `txtBarcode` / `ActiveControl = null` |
| 10-27 | Station ที่ไม่มีข้อสอบบังคับ ตรวจพนักงานแล้วขึ้น FAIL | API ไม่ส่ง `summary` มา | ไม่มี `summary` → ตัดสินจาก `status == "pass"` |
| 10-27 | Routing ไม่ผ่าน ชิ้นงานค้างบนเครื่อง | ขึ้น Popup แล้วจบ ไม่สั่ง M3030 | Routing ไม่ผ่าน / MES ล่ม / ยังไม่เลือก Line-Station-MO → M3030 |
| 10-27 | รับบาร์โค้ดทั้งสองแหล่งพร้อมกัน, ส่ง MES ทันทีไม่รอ PLC | — | เพิ่ม `cbManualAuto` เลือกแหล่งสแกน; Auto รอ M30 → เปลี่ยนเป็น M3031 ก่อนส่ง MES; Manual รับ Keyence ได้ด้วย *(ส่วน "รอ M3031 ก่อนส่ง MES" ถูกแทนที่ในรอบ 10-29)* |
| 10-29 | สแกนแล้ว Check Routing ทันที ไม่รอชิ้นงานพร้อม | Flow เริ่มจากการสแกน | สแกนแค่เก็บ SN → รอ M3031 = 1 แล้วค่อย Check Routing → ทดสอบ (ทั้ง Manual/Auto), เลิกรอ M3031 ก่อนส่ง MES |
| 10-29 | ไม่ได้เลือก Step / Recipe ว่าง / Error ระหว่างทดสอบ ชิ้นงานค้าง | Popup แล้ว return ไม่สั่ง M3030 | เพิ่ม M3030 ทุกจุดนี้ (แยก `btPLCStart_Click` → `RunSequenceAsync`) |
| 10-29 | ไม่ต้องการยิง API routing-check ก่อนทดสอบ | — | ลบ `CheckRoutingAndShowWarningAsync`; โหมด MES เหลือแค่ตรวจว่าเลือก Line/Station/MO ครบ (`IsMesSelectionComplete`) ไม่ครบ → Popup + M3030; ยังส่ง routing-update หลังทดสอบเหมือนเดิม |
| 10-29 | ไม่รู้ว่าส่งอะไรไป MES / MES ตอบอะไร | ไม่มี Log | `SaveMesLog` เขียน `D:\Thermistor\yyyy\MM\dd\mes_log.txt` ทุกครั้งที่ส่ง routing-update (เวลา, URL, Payload, HTTP Status + Response หรือ Exception) |
| 11-02 | SN ที่ส่ง MES ไม่ตรงกับที่สแกน เมื่อส่ง MES ไม่สำเร็จ | Popup "MES Update/Connection Error" เป็น Modal → Flow ค้าง ไม่สั่ง M3030, บาร์โค้ด/M3031 ระหว่างนั้นเลื่อน, Enter ของ USB Scanner กด OK | ลบ Popup ใน `SendRoutingUpdateAsync` → ป้ายสถานะ "MES Send Failed" + `mes_log.txt` แทน (Popup "Test Result: FAIL" คงไว้) |
| 11-03 | UI ดูเก่า, Tab ซ้อนกัน, ไฟสถานะไม่มีสีตอนเปิดโปรแกรม | ใช้สไตล์ระบบ WinForms | ธีม Delta (Blue `#005EB8` / Navy `#002D5A`) ใน `ApplyTheme()`: แถบหัว `pnHeader` (สร้างตอน Runtime) + ย้ายไฟสถานะ PLC/Thermistor ขึ้นไป (วงกลม, เริ่มเป็นแดง), GroupBox วาดเป็นการ์ด, Tab แบบ OwnerDraw |
| 11-03 | ไม่รู้ยอด OK/NG ต่อกะ | — | นับเมื่อ routing-update สำเร็จ (HTTP 2xx) แสดงกลางแถบหัว, กะเช้า 07:40–19:10 / กะดึก 19:40–07:10 (ช่วงพักนับเข้ากะที่เพิ่งจบ), เก็บใน `shift_count.cfg` (`yyyy-MM-dd\|D/N\|OK\|NG`), ข้ามกะเริ่ม 0 |
| 11-09 | Manual ต้องรอ M3031 และรับ Keyence ด้วย | Manual / Auto ใช้ Flow เดียวกัน | Manual รับเฉพาะ USB และทดสอบทันที (`StartPartAsync`) ไม่รอ M3031; Keyence ใน Manual ถูกทิ้ง; Auto เหมือนเดิม |
| 11-10 | Auto บางครั้งใช้ SN ของชิ้นก่อนหน้า แล้วเหลื่อมไปเรื่อย ๆ | Keyence ส่งค่าซ้ำมาหลังทดสอบเสร็จ (MES Bridge relay ถือ QR ไว้) จึงเข้า `_pendingBarcode` | จำ `_lastFinishedBarcode` ทิ้งค่าซ้ำของชิ้นที่เพิ่งเสร็จ (ยกเว้น "ERROR") |
| 11-10 | Auto รอ Barcode ก่อนทดสอบ เสียเวลา / ส่ง MES พลาดครั้งเดียวก็จบ | ต้องมี SN + M3031 ครบก่อนเริ่ม | M3031 = 1 → ทดสอบทันที แล้วรอ SN หลังทดสอบ (`WaitForPartBarcodeAsync`, 10 วิ); ส่ง MES ไม่สำเร็จ → รอ 0.5 วิ ส่งซ้ำ 1 ครั้ง (`SendRoutingUpdateWithRetryAsync`) แล้วจึง M3030 |
| 11-10 | ต้องการรอช่วงหนึ่งหลังได้ QR ก่อนส่ง MES | — | `numMesDelay` ("Delay :" ใต้ `cbMES`, วินาที 0–60, ล็อกเหมือน `cbMES`, จำใน `mes_delay.cfg`); `WaitMesDelayAsync` รอจนครบ "เวลาได้รับ SN + Delay" ก่อนทุกจุดที่ส่ง MES (Start นับจากตอนกด) |
| 11-10 | Auto รอส่ง MES ก่อนปล่อยชิ้นงาน ชิ้นถัดไปเข้าไม่ได้ | ส่ง MES → M3030 แบบเรียงลำดับ | Auto: PASS → M3030 ทันที แล้วเข้าคิวส่ง MES ตาม Delay (`EnqueueMesSend`, `MesQueueTimer_Tick`, ตาราง `dgvMesQueue`); FAIL ไม่สั่ง M3030; ถามก่อนปิดโปรแกรมถ้ายังมีคิวค้าง |
| 11-10 | Auto FAIL กด Popup แล้วชิ้นงานไม่ถูกดีดออก | FAIL ไม่สั่ง M3030 ทุกกรณี | FAIL + Popup → กด OK / Cancel แล้วสั่ง M3030 |
| 11-10 | Auto FAIL แบบ No Popup ชิ้นงานค้าง ทดสอบชิ้นถัดไปไม่ได้ | No Popup ไม่สั่ง M3030 | FAIL + No Popup → M3030 ทันที + เข้าคิวส่ง FAIL (Auto สั่ง M3030 ทุกผลทดสอบแล้ว) |
| 11-20 | สาย LAN หลุด: PLC รู้ช้า ~20–30 วิ (ไฟยังเขียว, ไม่ต่อใหม่), Keyence รู้ช้า ~2 ชั่วโมง | Read Timeout ไม่ทำให้ `tcpClient.Connected` เป็น false, KeepAlive ใช้ค่า Default ของ Windows (2 ชม.) | PLC: อ่าน M3031 พลาดติดกัน 2 ครั้ง (~4 วิ) = หลุด → `HandlePlcConnectionLost` (ไฟแดง, ปุ่ม Connect, หยุด Sequence), Connect Timeout 3 วิ; Keyence: KeepAlive 2 วิ/1 วิ/3 ครั้ง (~5 วิ); `connectionWatchTimer` (3 วิ) ต่อ PLC/Keyence ใหม่แบบเงียบ ยกเว้นผู้ใช้กด Disconnect เอง |
| 12-03 | ตั้งค่าได้แค่ที่หน้าเครื่อง, IP คอมเปลี่ยนบ่อย | — | เชื่อม Dashboard หน้า Test Config: HTTPS 8444 (status / config) + heartbeat 1-10 นาที บอก IP / ชื่อ / Line + ส่งผลเทสทุกชิ้น (หัวข้อ Dashboard ด้านบน) |
| 12-05 | โปรแกรม crash เองระหว่างเทส (หลังต่อ Dashboard) | ปุ่ม Dashboard สร้าง `new ToolTip()` ใหม่ทุกครั้งที่สถานะเปลี่ยน ไม่ Dispose → window / GDI handle รั่วจนชนเพดาน 10,000 | ToolTip ตัวเดียว + รวมการอัปเดตปุ่ม + crash log `D:\Thermistor\crash_log.txt` (`Program.cs`) |

## Dashboard (Test Config) — ตั้งค่า / สถานะ / ผลเทส จากเว็บ (ตั้งแต่ 2026-12-03)
หน้า **Test Config** ของ Automation Dashboard (`https://10.204.206.1:5173/chroma`, admin / me) ใช้ร่วมกับ Chroma 19036 — โค้ดอยู่ `Remote/*.cs` + `Form2.Remote.cs`
- เครื่องนี้เปิด **HTTPS port 8444** ให้ server ต่อเข้ามา (`MiniHttpsServer`: TcpListener + SslStream — ไม่ต้อง netsh / admin) · ต้องเปิด Firewall ขาเข้า TCP 8444 ครั้งเดียว
  - cert self-signed `C:\ProgramData\ThermistorStation\station.pfx` (10 ปี) — server pin SHA-256 ตอนลงทะเบียน · ทุก request ต้องมี `X-Api-Key`
  - `GET /api/v1/status` → `{ kind, mode, state, busy, connected{plc,keyence,dmm,server}, operator, mes{mode,line,station,mo,model,queue}, recipe, lastRun{at,sn,result,steps[{name,spec,measured,ok}]}, shift{name,ok,ng}, ip, port, name, line, heartbeatSec, outboxPending }`
  - `GET /api/v1/config` → `{ values, options, busy }` · `PUT /api/v1/config` `{ <key>: value }` (เฉพาะที่เปลี่ยน) → `{ ok, applied[], errors[{key,error}], values }` · กำลังทดสอบ = 409
    key: `plcIp plcPort plcSlave mn[12] keyenceIp keyencePort dmmDevice mesMode line station mo mesDelaySec scanMode popup recipeId`
    ทำบน UI thread (`OnUiAsync`) ใช้ `Save*Settings()` เดิม → เปลี่ยน PLC / Keyence / DMM ต่อใหม่เอง · Line เปลี่ยน = โหลด MO ใหม่ + พนักงานตรวจใหม่
- ส่งขึ้น server (`ServerLink`): heartbeat `/api/chroma/heartbeat` ทุก **1-10 นาที** (ตั้งที่ปุ่ม Dashboard, สุ่ม ±20%) + ทันทีตอนเปิด / IP เปลี่ยน / บันทึกค่าตั้ง
  — **คอมนี้เป็นผู้บอก IP / ชื่อ / Line** (DHCP เปลี่ยน IP ทุก ~3 เดือน server ตามเอง) `ip` = การ์ดที่ route ไป server
  — ผลเทส (`test_run`, เรียก `ReportRemoteTestRun` ใน `RunSequenceAsync`) และการแก้ค่าจากเว็บ (`config_change`) เข้า `outbox.jsonl` ก่อนส่ง `/api/chroma/ingest`
  — cert ของ server: pin SHA-256 / ว่าง = ดึงเองจาก `/api/chroma/server-cert/signed` (ตรวจ HMAC ด้วย API key)
- ค่าตั้ง: ปุ่ม **Dashboard** บนแถบหัว (ต้องปลดล็อก Setting ก่อน) → `remote.json` (Station ID, API key DPAPI, Server URL, ชื่อ, Line, heartbeat, port)
  สีปุ่ม: เขียว = ติดต่อ server ได้, ส้ม = ตั้งแล้วแต่ยังติดต่อไม่ได้, แดง = เปิด port ไม่ได้, เทา = ยังไม่ตั้ง / ปิด · log: `C:\ProgramData\ThermistorStation\logs\remote-YYYYMMDD.log`
- ทดสอบโดยไม่ต่อเครื่องจริง: ฝั่ง Dashboard มี `tools/chroma-mock/mock-thermistor.mjs` (สัญญาเดียวกัน) — แก้สัญญา API ต้องแก้ทั้ง 2 ฝั่ง

## ยังไม่ได้ทำ / ข้อควรรู้
- PLC ต้องเคลียร์ M3031 เป็น 0 หลังดีดชิ้นงานออก ไม่งั้นโปรแกรมจะไม่รับชิ้นถัดไป
- Flow M3031 → M3030 แบบใหม่ (10-29) Build ผ่านแล้ว แต่ยังไม่ได้ทดสอบกับ PLC จริง
- Dashboard (12-03): ทดสอบกับ Dashboard dev แล้ว (status / config / heartbeat / เปลี่ยน Line) แต่การส่งผลเทสจริงยังไม่ได้ลองกับ PLC จริง
- ตรวจหลุด/ต่อใหม่ของ PLC / Keyence (11-20) Build ผ่านแล้ว แต่ยังไม่ได้ลองถอดสายกับเครื่องจริง
- Flow Auto "M3031 แล้วทดสอบทันที รอ SN ทีหลัง + ส่ง MES ซ้ำ" และคิวส่ง MES (11-10) Build ผ่านแล้ว แต่ยังไม่ได้ทดสอบกับ PLC / Keyence จริง
- คิวส่ง MES อยู่ในหน่วยความจำ ปิดโปรแกรม/โปรแกรมล่ม → รายการที่ยังไม่ส่งหาย (มีถามยืนยันตอนปิด); Payload สร้างตอนทดสอบเสร็จ เปลี่ยน Line/Station/MO ทีหลังไม่กระทบรายการในคิว
- Popup "Test Result: FAIL" ยังเป็น Modal — ถ้าสแกนด้วย USB ตอน Popup เปิด Enter ของ Scanner จะกด OK (ส่ง FAIL ไป MES) และบาร์โค้ดนั้นหาย
- ข้อเสนอค้างจาก 10-15:
  - ใช้ `HttpClient` ตัวเดียวร่วมกัน
  - ใส่ Log ใน `catch { }` เงียบหลายจุด
