# Auto_Thermistor

โปรแกรม Themister_Real (WinForms .NET Framework) สำหรับทดสอบ Thermistor ผ่าน PLC (Modbus TCP), DMM Picotest M352xA (USB) และ MES

## โครงสร้าง
- `Themister_Real.slnx` — Solution (เปิดด้วย Visual Studio)
- `Themister_Real/` — Source code (`Form1` = Login, `Form2` = หน้าทดสอบหลัก)
- `changes/` — บันทึกแผนการแก้ไข (เขียนก่อนแก้โค้ดทุกครั้ง)

## Build
1. เปิด `Themister_Real.slnx` ใน Visual Studio
2. Restore NuGet packages (NModbus, System.Text.Json ฯลฯ)
3. ไฟล์ `.pfx` ไม่ได้อยู่ใน repo — ถ้า build ไม่ผ่านเรื่อง signing ให้สร้าง test certificate ใหม่ใน Project Properties > Signing

## Change log
- [2026-10-15 — Form2: ปรับหน้าตา UI ให้สวยขึ้น](changes/2026-10-15_form2-ui-theme.md)
- [2026-10-15 — Form2: อ่านบาร์โค้ดจาก Keyence Scanner ผ่าน LAN](changes/2026-10-15_keyence-scanner.md)
- [2026-10-15 — Keyence SR-X100W: เชื่อมต่อ TCP ตรง (เลิกใช้ SDK)](changes/2026-10-15_keyence-tcp-direct.md)
- [2026-10-15 — ป้าย PASS/FAIL ตัดคำ + แก้จุดเสี่ยงจากการตรวจโค้ด](changes/2026-10-15_passfail-label-and-fixes.md)
- [2026-10-16 — Thermistor: เลือกอุปกรณ์ USB จาก Dropdown + เลิก Popup แจ้งหลุด](changes/2026-10-16_thermistor-usb-dropdown.md)
- [2026-10-16 — รองรับ Chroma 12061 ผ่าน USB (ยังใช้กับ Picotest ได้)](changes/2026-10-16_chroma-12061-support.md)
- [2026-10-26 — เปิด Form2 ทันที, ล็อก Line/Station/MO/MES, ตรวจสิทธิ์พนักงานผ่าน API](changes/2026-10-26_open-form2-direct-operator-check.md)
- [2026-10-27 — โหมด Manual / Auto: เลือกแหล่งสแกน + รอ M30 ก่อนส่ง MES](changes/2026-10-27_manual-auto-scanner-mode.md)
- [2026-10-27 — โหมด Auto: รอ M3031 (แทน M30) ก่อนส่ง API แล้วสั่ง M3030](changes/2026-10-27_auto-wait-m3031.md)
- [2026-10-27 — Routing ไม่ผ่าน → สั่ง M3030 ปล่อยชิ้นงาน](changes/2026-10-27_routing-fail-release-m3030.md)
- [2026-10-27 — แก้บั๊ก: ตรวจพนักงานผ่านแล้ว สแกนชิ้นงานด้วย Scanner USB ไม่ได้](changes/2026-10-27_empid-focus-bug.md)
- [2026-10-27 — แก้บั๊ก: Station ที่ไม่มีข้อสอบบังคับ ตรวจพนักงานแล้วขึ้น FAIL](changes/2026-10-27_operator-no-exam-pass.md)
- [2026-10-27 — โหมด Manual: รับบาร์โค้ดจาก Keyence ได้ด้วย](changes/2026-10-27_manual-allow-keyence.md)
- [2026-10-29 — สแกนแล้วรอ M3031 ก่อน Check Routing + สั่ง M3030 ทุกกรณีที่ไม่ผ่าน](changes/2026-10-29_m3031-triggers-routing-check.md)
- [2026-10-29 — เลิกยิง API routing-check ก่อนทดสอบ](changes/2026-10-29_remove-routing-check.md)
- [2026-10-29 — เขียน Log สิ่งที่ส่งไป MES แยกไฟล์ (mes_log.txt)](changes/2026-10-29_mes-send-log.md)
- [2026-11-02 — ส่ง MES ไม่สำเร็จ ไม่ต้องมี Popup (Popup FAIL คงไว้)](changes/2026-11-02_mes-error-no-popup.md)
- [2026-11-03 — Form2: ปรับ UI ให้ทันสมัย โทนสี Delta Electronics](changes/2026-11-03_delta-modern-ui.md)
- [2026-11-03 — นับ OK / NG ต่อกะ ตามการส่ง MES](changes/2026-11-03_shift-ok-ng-count.md)
- [2026-11-09 — โหมด Manual: รับเฉพาะ Scanner USB + ทดสอบทันทีไม่รอ M3031](changes/2026-11-09_manual-usb-only-no-m3031.md)
- [2026-11-10 — โหมด Auto: ไม่รับ SN ซ้ำของชิ้นที่เพิ่งทดสอบเสร็จ](changes/2026-11-10_ignore-duplicate-finished-sn.md)
- [2026-11-10 — โหมด Auto: M3031 มาแล้วทดสอบทันที รอ Barcode ก่อนส่ง MES + ส่ง MES ซ้ำ](changes/2026-11-10_auto-test-on-m3031-wait-barcode.md)
- [2026-11-10 — ตั้ง Delay ก่อนส่ง MES นับจากตอนได้รับ QR Code](changes/2026-11-10_mes-send-delay.md)
- [2026-11-10 — โหมด Auto: PASS สั่ง M3030 ทันที ส่ง MES ทีหลังตาม Delay (คิว) + ตารางคิว](changes/2026-11-10_auto-mes-queue.md)
- [2026-11-10 — โหมด Auto: FAIL + Popup กด OK / Cancel แล้วสั่ง M3030](changes/2026-11-10_auto-fail-popup-m3030.md)
- [2026-11-10 — โหมด Auto: FAIL แบบ No Popup ก็สั่ง M3030](changes/2026-11-10_auto-fail-nopopup-m3030.md)
- [2026-11-20 — ตรวจจับ PLC / Keyence หลุดให้เร็วขึ้น + ต่อใหม่เอง](changes/2026-11-20_faster-disconnect-detection.md)
- [2026-12-03 — ตั้งค่า / ดูสถานะ / ส่งผลเทส ผ่าน Automation Dashboard (Test Config)](changes/2026-12-03_remote-dashboard.md)
- [2026-12-05 — แก้โปรแกรม crash เองระหว่างเทส (handle รั่วจากปุ่ม Dashboard) + crash log](changes/2026-12-05_fix-crash-handle-leak.md)
