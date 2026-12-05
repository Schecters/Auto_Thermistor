# 2026-12-05 — แก้โปรแกรม crash เองระหว่างเทส (window / GDI handle รั่ว จากปุ่ม Dashboard)

## อาการ
หลังเพิ่มการเชื่อม Dashboard (12-03) โปรแกรมเทสไปได้สักพักแล้วปิดตัวเอง (crash) ไม่มี error ให้เห็น

## สาเหตุ
`UpdateDashboardButton` (Form2.Remote.cs) สร้าง `new ToolTip()` ใหม่ทุกครั้งที่สถานะการเชื่อม server เปลี่ยน และไม่ Dispose
สถานะเปลี่ยนหลายครั้งต่อชิ้นงาน (ผลเทสเข้าคิว → ส่ง → server รับ) + ทุก heartbeat → ToolTip สะสมไปเรื่อย ๆ
ToolTip แต่ละตัวกิน window handle (USER) + GDI → ชนเพดาน 10,000 ต่อโปรแกรมของ Windows → WinForms crash ("Error creating window handle")

วัดจริง (ส่งค่าตั้งจากเว็บ 150 ครั้ง): USER 88 → 540, GDI 78 → 976 (GDI +6 ต่อครั้ง) → เทสไม่กี่พันชิ้น (ภายใน 1-2 กะ) ก็ชนเพดาน

## แก้
- ใช้ `ToolTip` ตัวเดียวตลอดอายุโปรแกรม ตั้งข้อความใหม่เฉพาะตอนข้อความเปลี่ยน, สีปุ่มตั้งเฉพาะตอนเปลี่ยน
- รวมเหตุการณ์ที่มาถี่ ๆ เป็นงาน UI ครั้งเดียว (`QueueDashboardButtonUpdate`) ไม่ BeginInvoke ทุกครั้ง
- ปิดโปรแกรม: ถอด event + Dispose ToolTip
- เพิ่ม **crash log** (`Program.cs` → `CrashLog`): error ที่ไม่มีใครจับจะถูกบันทึกที่ `D:\Thermistor\crash_log.txt`
  (เขียนไม่ได้ → `C:\ProgramData\ThermistorStation\logs\crash_log.txt`) พร้อมจำนวน handle / USER / GDI / หน่วยความจำ / เวลาที่เปิดมา
  - error บน UI thread: บันทึกแล้วทำงานต่อ (ไลน์ไม่หยุด) · error บน thread อื่น: บันทึกก่อน Windows ปิดโปรแกรม

หลังแก้ (ทดสอบเดิม 150 ครั้ง): USER 86 → 89, GDI 74 → 74 — ไม่รั่วแล้ว

## ไฟล์
- `Themister_Real/Form2.Remote.cs`, `Themister_Real/Program.cs`, `CLAUDE.md`, `README.md`
