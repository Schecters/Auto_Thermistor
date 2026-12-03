using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using NModbus;

namespace Themister_Real
{
    public partial class Form2 : Form
    {
        // ---------------- Barcode Scanner Interceptor (Keyboard Wedge) ----------------
        private readonly StringBuilder _barcodeBuffer = new StringBuilder();
        private DateTime _lastKeystrokeTime = DateTime.MinValue;

        // ---------------- PLC Modbus TCP ----------------
        private TcpClient tcpClient = null;
        private IModbusMaster modbusMaster = null;
        private byte currentSlaveId = 1;

        // ควบคุม Loop Real-time Polling
        private CancellationTokenSource ctsPolling = null;
        private bool isPolling = false;

        // ควบคุม Loop Execution ของ Sequence Step
        private CancellationTokenSource ctsSequence = null;
        private bool isSequenceRunning = false;

        // Lock ป้องกันคำสั่งชนกันบน TCP Stream
        private readonly SemaphoreSlim modbusLock = new SemaphoreSlim(1, 1);
        private readonly string[] cachedMnAddresses = new string[12];
        // สถานะ M3031 ล่าสุดที่ Thread Polling อ่านได้ (ใช้หาขอบขาขึ้น/ขาลง)
        private bool _prevM3031State = false;

        // ---------------- Flow ชิ้นงาน: สแกน → รอ M3031 → ทดสอบ → ส่ง MES → M3030 ----------------
        // ทุกตัวแปรด้านล่างใช้บน UI Thread เท่านั้น
        // SN ที่สแกนแล้ว รอ M3031 = 1 ก่อนเริ่มทดสอบ (null = ยังไม่มี)
        private string _pendingBarcode = null;
        // สถานะ M3031 ฝั่ง UI (อัปเดตผ่าน OnM3031Changed)
        private bool _isM3031On = false;
        // M3031 รอบ ON นี้ถูกใช้ไปแล้ว — 1 รอบ ON = 1 ชิ้นงาน ต้องรอ M3031 ลงเป็น 0 ก่อนรับชิ้นถัดไป
        private bool _m3031CycleUsed = false;
        // กำลังทดสอบชิ้นงานที่เริ่มจาก M3031
        private bool _isProcessingPart = false;
        private string _processingBarcode = null;
        // SN ของชิ้นที่ทดสอบเสร็จล่าสุด — Keyence อาจส่งค่าซ้ำของชิ้นนี้มาหลังทดสอบเสร็จ
        // (MES Bridge relay ถือ QR ไว้จนส่ง MES เสร็จ) ถ้าไม่กันไว้ SN นี้จะถูกใช้กับชิ้นถัดไป
        private string _lastFinishedBarcode = null;
        // Auto: M3031 มาก่อน Barcode → ทดสอบไปก่อน แล้วรอ SN ของชิ้นนี้ผ่านตัวนี้ก่อนส่ง MES
        private TaskCompletionSource<string> _partBarcodeWaiter = null;
        // รอ Barcode หลังทดสอบเสร็จได้นานสุดเท่านี้ ไม่มา → FAIL + M3030 ไม่ให้ไลน์ค้าง
        private const int PartBarcodeTimeoutMs = 10000;
        // ส่ง MES ไม่สำเร็จ → รอเท่านี้แล้วส่งซ้ำอีก 1 ครั้ง
        private const int MesRetryDelayMs = 500;
        // เวลาที่ได้รับ SN — ใช้นับ Delay ก่อนส่ง MES (numMesDelay)
        // _pendingBarcodeReceivedAt คู่กับ _pendingBarcode / _currentSnReceivedAt ของชิ้นที่กำลังทดสอบ (null = ไม่ต้องรอ)
        private DateTime? _pendingBarcodeReceivedAt = null;
        private DateTime? _currentSnReceivedAt = null;

        // ---------------- คิวส่ง MES (เฉพาะ Auto): PASS สั่ง M3030 ทันที แล้วส่ง MES เมื่อครบ "ได้รับ QR + Delay" ----------------
        // ชิ้นถัดไปทดสอบได้เลยไม่ต้องรอคิว / แสดงใน dgvMesQueue / อยู่ในหน่วยความจำ ปิดโปรแกรมแล้วหาย
        private class PendingMesItem
        {
            public string Sn;
            public bool IsPass;
            public string JsonPayload;
            public DateTime DueAt;
            public DataGridViewRow Row;
            public bool IsSending;
            public bool IsDone;
        }
        private readonly List<PendingMesItem> _mesQueue = new List<PendingMesItem>();
        private readonly System.Windows.Forms.Timer _mesQueueTimer = new System.Windows.Forms.Timer { Interval = 200 };
        // เก็บแถวในตารางคิวไม่เกินเท่านี้ (ลบแถวที่ส่งเสร็จแล้วเก่าสุดก่อน)
        private const int MesQueueMaxRows = 50;

        // ---------------- USB SCPI DMM (Picotest M3521A / M3522A, Chroma 12061) ----------------
        private SafeFileHandle usbDeviceHandle = null;
        private IntPtr winUsbHandle = IntPtr.Zero;
        private byte inPipeId = 0x81;
        private byte outPipeId = 0x02;
        private ushort usbInterfaceNumber = 0;
        private bool isUsb488Interface = false;
        // คำตอบ *IDN? ของเครื่องที่ต่ออยู่ / Chroma ไม่ใช้ SYST:REM
        private volatile string dmmIdn = string.Empty;
        private volatile bool dmmUsesSystRemote = true;
        private byte usbTmcBTag = 1;
        private readonly SemaphoreSlim dmmLock = new SemaphoreSlim(1, 1);
        private CancellationTokenSource ctsDmmMonitor = null;
        private bool isDmmMonitoring = false;
        // กันการเปิด/ปิด Handle ชนกันระหว่าง Monitor Thread กับปุ่ม Connect
        private readonly object dmmConnectSync = new object();
        // Device Path ของอุปกรณ์ที่เลือกใน cbThermistorUsb (อ่านจาก Thread เบื้องหลัง)
        private volatile string selectedDmmDevicePath = null;
        // false เมื่อผู้ใช้กด Disconnect — หยุดต่อใหม่อัตโนมัติจนกว่าจะกด Connect
        private volatile bool isDmmConnectWanted = true;

        // Hardware IDs สำหรับ PICOTEST M3521A / M3522A (ใช้เลือกอุปกรณ์ Default)
        private const ushort TARGET_VID = 0x5710;
        private const ushort TARGET_PID = 0x3520;

        private readonly string configFilePath = Path.Combine(Application.StartupPath, "modbus_config.cfg");
        private readonly string mnConfigFilePath = Path.Combine(Application.StartupPath, "mn_address_config.cfg");
        private readonly string lineStationConfigFilePath = Path.Combine(Application.StartupPath, "line_station_config.cfg");
        private readonly string keyenceConfigFilePath = Path.Combine(Application.StartupPath, "keyence_config.cfg");
        private readonly string thermistorConfigFilePath = Path.Combine(Application.StartupPath, "thermistor_config.cfg");
        private readonly string mesDelayConfigFilePath = Path.Combine(Application.StartupPath, "mes_delay.cfg");

        // ---------------- Keyence Barcode Scanner (SR-X100W / TCP Data Port) ----------------
        private KeyenceScanner keyenceScanner = null;
        private bool isKeyenceConnecting = false;
        // false เมื่อผู้ใช้กด Disconnect เอง — ไม่ต้องต่อใหม่ให้
        private bool isKeyenceConnectWanted = true;

        // ---------------- ต่อ PLC / Keyence ใหม่เองเมื่อหลุด ----------------
        private readonly System.Windows.Forms.Timer connectionWatchTimer = new System.Windows.Forms.Timer { Interval = 3000 };
        private bool isPlcConnecting = false;
        private bool isPlcConnectWanted = true;
        private const int PlcConnectTimeoutMs = 3000;
        // อ่าน M3031 ไม่สำเร็จติดกันกี่ครั้งถึงถือว่า PLC หลุด (Timeout ครั้งละ 2 วิ)
        private const int PlcMaxConsecutiveReadFailures = 2;

        // ---------------- cbManualAuto: Manual = Scanner USB เท่านั้น ทดสอบทันที / Auto = Keyence เท่านั้น รอ M3031 ----------------
        // M3031 = PLC แจ้งว่าชิ้นงานพร้อมที่ Station (สัญญาณเริ่มทดสอบ) / M3030 = สั่ง PLC ดีดชิ้นงานออก
        private const ushort PlcPartReadyAddress = 3031;
        private const ushort PlcReleaseAddress = 3030;
        private bool IsAutoMode => string.Equals(cbManualAuto.SelectedItem?.ToString(), "Auto", StringComparison.OrdinalIgnoreCase);

        // ---------------- cbPopup ซ่อนไว้ คลิก "Modbus TCP" (label15) 3 ครั้งติดกันเพื่อแสดง ----------------
        private const int PopupUnlockClickCount = 3;
        private static readonly TimeSpan PopupUnlockClickInterval = TimeSpan.FromMilliseconds(1500);
        private int popupUnlockClicks = 0;
        private DateTime lastPopupUnlockClick = DateTime.MinValue;

        // ---------------- Setting Lock (cbLines / cbStations / cbMO / cbMES) & ตรวจสิทธิ์พนักงาน ----------------
        // ปลดล็อกได้ด้วยการ Login (ME/ADMIN) ผ่าน btSetting เท่านั้น
        private bool isSettingUnlocked = false;
        // รหัสพนักงานที่ผ่านการตรวจ operator-data แล้ว (ว่าง = ยังไม่อนุญาตให้ทำงาน)
        private string verifiedOperatorId = "";
        private bool isVerifyingOperator = false;

        // ตัวแปรเก็บ Mapping ระหว่าง Line -> รายชื่อ Station ทั้งหมด
        private readonly Dictionary<string, List<string>> lineStationMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // Model และ Dictionary เก็บข้อมูล Station -> Section & Group
        public class StationDetailModel
        {
            public string LineName { get; set; }
            public string SectionName { get; set; }
            public string GroupName { get; set; }
            public string StationName { get; set; }
        }

        private readonly Dictionary<string, StationDetailModel> stationInfoMap = new Dictionary<string, StationDetailModel>(StringComparer.OrdinalIgnoreCase);

        // Mapping: MO_NUMBER -> MODEL_NAME ของ Line ที่เลือกปัจจุบัน
        private readonly Dictionary<string, string> moModelMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // URL สำหรับ API Backend
        private const string API_PLC_SEQUENCE_URL = "http://10.204.206.1:5000/api/plc/sequence";
        private const string API_MES_BASE_URL = "http://10.204.212.22:5207/api/mes";
        private const string API_OPERATOR_DATA_URL = "http://10.204.206.1:5000/api/operator-data";
        private const string OPERATOR_STATION = "THM";
        // API lineinfo / molist ต้องมี empNo เสมอ ใช้ค่านี้เมื่อยังไม่มีใคร Login
        private const string DEFAULT_MES_EMP_NO = "86727533";

        public Form2()
        {
            InitializeComponent();

            this.KeyPreview = true;
            this.KeyPress += Form2_BarcodeKeyPress;

            this.FormClosed += Form2_FormClosed;
            InitControls();
            ApplyTheme();
            InitShiftCounter();
        }

        #region Barcode Scanner Trap Logic & Routing Check (Global ReadOnly Interceptor)

        private async void Form2_BarcodeKeyPress(object sender, KeyPressEventArgs e)
        {
            // กำลังกรอก/สแกนรหัสพนักงาน → ให้ตัวอักษรลง txtEMPID ตามปกติ
            if (txtEMPID.Focused) return;

            // โหมด Auto รับบาร์โค้ดจาก Keyence เท่านั้น
            if (IsAutoMode) return;

            TimeSpan elapsed = DateTime.Now - _lastKeystrokeTime;
            _lastKeystrokeTime = DateTime.Now;

            // หากตัวอักษรเว้นช่วงนานเกิน 60 ms แสดงว่าเริ่มชุดใหม่ ให้เคลียร์บัฟเฟอร์
            if (elapsed.TotalMilliseconds > 60)
            {
                _barcodeBuffer.Clear();
            }

            // ============================================================
            // 1. ตรวจจับปุ่ม ENTER (สัญลักษณ์ปิดท้ายจาก Auto Keyboard)
            // ============================================================
            if (e.KeyChar == (char)Keys.Return || e.KeyChar == (char)Keys.Enter)
            {
                if (_barcodeBuffer.Length > 0)
                {
                    string scannedBarcode = _barcodeBuffer.ToString().Trim();
                    _barcodeBuffer.Clear();

                    e.Handled = true;

                    await ProcessScannedBarcodeAsync(scannedBarcode);
                }
                return;
            }

            // ============================================================
            // 2. ดักเก็บตัวอักษรเข้าบัฟเฟอร์ และป้องกันข้อความหลุดไปช่องอื่น
            // ============================================================
            if (!char.IsControl(e.KeyChar))
            {
                _barcodeBuffer.Append(e.KeyChar);

                // หากตัวอักษรยิงเข้ามาด้วยความเร็วระดับเครื่องสแกน ให้ระงับไม่ให้พิมพ์ลง Control อื่น
                if (elapsed.TotalMilliseconds <= 60 && _barcodeBuffer.Length > 1)
                {
                    e.Handled = true;
                }
            }
        }

        // ใช้ร่วมกันทั้ง Keyboard Wedge Scanner (Manual) และ Keyence Scanner (Auto)
        // Manual: สแกนแล้วทดสอบทันที / Auto: เก็บ SN ไว้รอ M3031 = 1 (ชิ้นงานพร้อมที่ Station) ก่อน
        private async Task ProcessScannedBarcodeAsync(string scannedBarcode)
        {
            if (string.IsNullOrWhiteSpace(scannedBarcode)) return;
            scannedBarcode = scannedBarcode.Trim();

            if (!IsAutoMode)
            {
                if (_isProcessingPart || isSequenceRunning)
                {
                    // ไม่มี M3031 มาเริ่มรอบถัดไป → ไม่เก็บไว้รอ ให้สแกนใหม่หลังทดสอบเสร็จ
                    if (!string.Equals(scannedBarcode, _processingBarcode, StringComparison.OrdinalIgnoreCase))
                    {
                        UpdateSensorLabel("Busy - Scan Again", Color.Orange);
                    }
                    return;
                }

                SetBarcodeText(scannedBarcode);
                if (!EnsureOperatorVerified()) return;

                await StartPartAsync(scannedBarcode, DateTime.Now);
                return;
            }

            // ค่าซ้ำของชิ้นที่เพิ่งทดสอบเสร็จ (Keyence อ่านซ้ำแต่ค่ามาถึงหลังทดสอบเสร็จ) → ทิ้ง
            // ไม่งั้นจะถูกเก็บใน _pendingBarcode แล้วไปใช้กับชิ้นถัดไป ทำให้ SN เหลื่อมไปเรื่อย ๆ
            // "ERROR" ไม่กัน เพราะต้อง FAIL + M3030 ทุกครั้ง
            if (!string.Equals(scannedBarcode, "ERROR", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(scannedBarcode, _lastFinishedBarcode, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // ชิ้นที่กำลังทดสอบ (เริ่มจาก M3031) ยังไม่มี SN → ค่านี้คือ SN ของชิ้นนี้
            if (_isProcessingPart && _processingBarcode == null)
            {
                _processingBarcode = scannedBarcode;
                _currentSnReceivedAt = DateTime.Now;
                SetBarcodeText(scannedBarcode);
                _partBarcodeWaiter?.TrySetResult(scannedBarcode);
                return;
            }

            if (_isProcessingPart || isSequenceRunning)
            {
                // สแกนซ้ำชิ้นที่กำลังทำอยู่ → ไม่สนใจ / ชิ้นอื่น → เก็บไว้รอ M3031 รอบถัดไป
                if (!string.Equals(scannedBarcode, _processingBarcode, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingBarcode = scannedBarcode;
                    _pendingBarcodeReceivedAt = DateTime.Now;
                }
                return;
            }

            SetBarcodeText(scannedBarcode);

            if (!EnsureOperatorVerified()) return;

            _pendingBarcode = scannedBarcode;
            _pendingBarcodeReceivedAt = DateTime.Now;
            await TryStartPendingPartAsync();
        }

        // M3031 เปลี่ยนสถานะ (เรียกบน UI Thread จาก RealtimePollingLoopAsync)
        private async void OnM3031Changed(bool isOn)
        {
            _isM3031On = isOn;

            if (!isOn)
            {
                // ชิ้นงานเดิมออกไปแล้ว → พร้อมรับชิ้นถัดไป
                _m3031CycleUsed = false;
                return;
            }

            // โหมด Manual ไม่ใช้ M3031 เริ่มทดสอบ
            if (!IsAutoMode) return;

            await TryStartPendingPartAsync();
        }

        // เริ่ม Flow ชิ้นงานทันทีเมื่อ M3031 = 1 — ยังไม่มี SN ก็ทดสอบไปก่อน แล้วรอ SN ก่อนส่ง MES
        private async Task TryStartPendingPartAsync()
        {
            if (_isProcessingPart || isSequenceRunning) return;

            if (!_isM3031On || _m3031CycleUsed)
            {
                if (_pendingBarcode != null) UpdateSensorLabel("Waiting M3031...", Color.Orange);
                return;
            }

            // null = Barcode ยังไม่มา → RunSequenceAsync จะรอ SN หลังทดสอบเสร็จ
            string sn = _pendingBarcode;
            DateTime? snReceivedAt = _pendingBarcodeReceivedAt;
            _pendingBarcode = null;
            _pendingBarcodeReceivedAt = null;
            _m3031CycleUsed = true;
            await StartPartAsync(sn, snReceivedAt);
        }

        // snReceivedAt = เวลาที่ได้รับ SN (null = ยังไม่มี SN) ใช้นับ Delay ก่อนส่ง MES
        private async Task StartPartAsync(string sn, DateTime? snReceivedAt)
        {
            _isProcessingPart = true;
            _processingBarcode = sn;
            _currentSnReceivedAt = snReceivedAt;
            try
            {
                await RunPartFlowAsync(sn);
            }
            finally
            {
                // จำ SN ที่เพิ่งเสร็จไว้กันค่าซ้ำจาก Keyence ที่มาช้า (ดู ProcessScannedBarcodeAsync)
                // ใช้ _processingBarcode เพราะ SN อาจมาถึงระหว่างทดสอบ (sn ตอนเริ่มเป็น null)
                _lastFinishedBarcode = _processingBarcode;
                _isProcessingPart = false;
                _processingBarcode = null;
                _partBarcodeWaiter = null;
                _currentSnReceivedAt = null;
            }
        }

        // ส่ง MES ได้เมื่อเลยเวลา "ได้รับ SN + Delay (numMesDelay)" แล้ว — ทดสอบนานกว่า Delay → ไม่ต้องรอเพิ่ม
        // กด Stop ระหว่างรอ → OperationCanceledException (ไม่สั่ง M3030 ตามกติกา)
        private async Task WaitMesDelayAsync(CancellationToken token)
        {
            if (_currentSnReceivedAt == null) return;

            TimeSpan remaining = _currentSnReceivedAt.Value.AddSeconds((double)numMesDelay.Value) - DateTime.Now;
            if (remaining <= TimeSpan.Zero) return;

            UpdateSensorLabel("MES Delay...", Color.Orange);
            await Task.Delay(remaining, token);
        }

        // รอ SN ของชิ้นที่ทดสอบเสร็จแล้ว (Auto ที่เริ่มจาก M3031 ก่อน Barcode มา)
        // คืน null เมื่อหมดเวลา / กด Stop → OperationCanceledException
        private async Task<string> WaitForPartBarcodeAsync(CancellationToken token)
        {
            if (_processingBarcode != null) return _processingBarcode;

            UpdateSensorLabel("Waiting Barcode...", Color.Orange);
            var waiter = new TaskCompletionSource<string>();
            _partBarcodeWaiter = waiter;
            try
            {
                Task finished = await Task.WhenAny(waiter.Task, Task.Delay(PartBarcodeTimeoutMs, token));
                token.ThrowIfCancellationRequested();
                return finished == waiter.Task ? waiter.Task.Result : null;
            }
            finally
            {
                _partBarcodeWaiter = null;
            }
        }

        // Auto: M3031 = 1 แล้ว / Manual: สแกนแล้ว → ทดสอบ → ส่ง MES → M3030
        // ทุกทางที่ไม่ได้ทดสอบ (บาร์โค้ด ERROR / ยังไม่เลือก Line, Station, MO) ต้องสั่ง M3030 ดีดชิ้นงานออก
        private async Task RunPartFlowAsync(string sn)
        {
            SetBarcodeText(sn);

            if (!EnsureOperatorVerified())
            {
                // คืนรอบ M3031 ให้ — ผ่านการตรวจพนักงานแล้วสแกนใหม่ได้ ชิ้นงานไม่ต้องถูกดีดออก
                _m3031CycleUsed = false;
                return;
            }

            // sn = null (M3031 มาก่อน Barcode) → เช็ก "ERROR" หลังทดสอบเสร็จใน RunSequenceAsync แทน
            if (string.Equals(sn, "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                UpdatePassFailLabel(false);
                UpdateSensorLabel("Barcode Error", Color.Red);
                await TriggerPlcM3030Async();
                return;
            }

            // ตรวจสอบโหมด MES / No MES จาก ComboBox cbMES โดยตรง
            string mesMode = cbMES.SelectedItem?.ToString() ?? "MES";
            if (!string.Equals(mesMode, "No MES", StringComparison.OrdinalIgnoreCase) && !IsMesSelectionComplete())
            {
                // routing-update ต้องใช้ Line / Station / MO → ยังไม่เลือก ไม่ทดสอบ แต่สั่ง M3030 ปล่อยชิ้นงานไม่ให้ค้างบนเครื่อง
                await TriggerPlcM3030Async();
                return;
            }

            // Auto: PASS สั่ง M3030 ทันที แล้วเข้าคิวส่ง MES ตาม Delay / Manual: แบบเดิม
            await RunSequenceAsync(sn, waitForBarcode: sn == null, useMesQueue: IsAutoMode);
        }

        private void SetBarcodeText(string barcode)
        {
            Control[] foundBarcode = this.Controls.Find("txtBarcode", true);
            if (foundBarcode.Length > 0 && foundBarcode[0] is TextBox txtBarcode)
            {
                txtBarcode.Text = barcode;
            }
        }

        // โหมด MES ต้องเลือก Line, Station และ MO ให้ครบก่อน (ใช้ใน routing-update)
        private bool IsMesSelectionComplete()
        {
            string mo = cbMO.SelectedItem?.ToString() ?? "";
            string line = cbLines.SelectedItem?.ToString() ?? "";
            string station = cbStations.SelectedItem?.ToString() ?? "";

            if (!string.IsNullOrEmpty(line) && !string.IsNullOrEmpty(station) && !string.IsNullOrEmpty(mo)) return true;

            UpdateSensorLabel("No Line / Station / MO", Color.Red);
            MessageBox.Show("กรุณาเลือก Line, Station และ MO ให้เรียบร้อยก่อนทำการสแกนบาร์โค้ด",
                            "MES Warning", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }

        private string BuildUpdateRouteJson(string currentSn, bool isPass)
        {
            string sn = string.IsNullOrEmpty(currentSn) ? "" : currentSn.Trim();
            string mo = cbMO.SelectedItem?.ToString() ?? "";
            string model = string.IsNullOrEmpty(txtModel.Text.Trim()) ? "" : txtModel.Text.Trim();
            string line = cbLines.SelectedItem?.ToString() ?? "";
            string station = cbStations.SelectedItem?.ToString() ?? "";
            string section = string.IsNullOrEmpty(txtSection.Text.Trim()) ? "" : txtSection.Text.Trim();
            string group = string.IsNullOrEmpty(txtGroup.Text.Trim()) ? "" : txtGroup.Text.Trim();
            string empNo = !string.IsNullOrEmpty(verifiedOperatorId) ? verifiedOperatorId : UserSession.EmployeeId;
            string resultStr = isPass ? "PASS" : "FAIL";

            string routingString = $"{sn}}}{mo}}}{model}}}{line}}}{section}}}{group}}}{station}}}}}{resultStr}}}{empNo}}}1";

            string startTimeStr = DateTime.Now.ToString("yyMMdd_HH:mm:ss:ff");
            string endTimeStr = DateTime.Now.ToString("yyMMdd_HH:mm:ss:ff");
            List<string> stepResults = new List<string>();

            if (dgvSensorResults != null && dgvSensorResults.Rows.Count > 0)
            {
                var firstRow = dgvSensorResults.Rows[0];
                var lastRow = dgvSensorResults.Rows[dgvSensorResults.Rows.Count - 1];

                if (firstRow.Cells["colTimeStart"].Value != null)
                {
                    string tStart = firstRow.Cells["colTimeStart"].Value.ToString();
                    startTimeStr = $"{DateTime.Now:yyMMdd}_{tStart.Replace('.', ':')}";
                }

                if (lastRow.Cells["colTimeEnd"].Value != null)
                {
                    string tEnd = lastRow.Cells["colTimeEnd"].Value.ToString();
                    endTimeStr = $"{DateTime.Now:yyMMdd}_{tEnd.Replace('.', ':')}";
                }

                foreach (DataGridViewRow row in dgvSensorResults.Rows)
                {
                    string stepName = row.Cells["colStep"].Value?.ToString() ?? "";
                    string measured = row.Cells["colMeasured"].Value?.ToString() ?? "";
                    string stepStart = row.Cells["colTimeStart"].Value?.ToString() ?? "";
                    string stepEnd = row.Cells["colTimeEnd"].Value?.ToString() ?? "";

                    measured = measured.Replace("Ω", "").Replace("Ohm", "").Replace("ohm", "")
                                       .Replace("Word", "").Replace("word", "").Trim();
                    stepStart = stepStart.Replace('.', ':');
                    stepEnd = stepEnd.Replace('.', ':');

                    stepResults.Add($"{stepName},{measured},{stepStart},{stepEnd}");
                }
            }

            string stepsSummary = stepResults.Count > 0
                ? string.Join(";", stepResults)
                : $"MAIN_RESIST,0.0000,{DateTime.Now:HH:mm:ss:ff},{DateTime.Now:HH:mm:ss:ff}";

            string testDataFormatted = $"START_{startTimeStr};{sn};{stepsSummary};END_{endTimeStr};{resultStr}";

            return JsonSerializer.Serialize(new
            {
                routingData = new[] { routingString },
                testData = testDataFormatted
            }, new JsonSerializerOptions { WriteIndented = true });
        }

        #endregion

        private void InitControls()
        {
            cbLines.DropDownStyle = ComboBoxStyle.DropDownList;
            cbStations.DropDownStyle = ComboBoxStyle.DropDownList;

            cbLines.Items.Clear();
            cbStations.Items.Clear();
            cbStations.Enabled = false;

            cbLines.SelectedIndexChanged += cbLines_SelectedIndexChanged;
            cbStations.SelectedIndexChanged += cbStations_SelectedIndexChanged;

            Control[] foundBarcode = this.Controls.Find("txtBarcode", true);
            if (foundBarcode.Length > 0 && foundBarcode[0] is TextBox txtBarcode)
            {
                txtBarcode.ReadOnly = true;
                txtBarcode.BackColor = SystemColors.Window;
            }

            Control[] foundCbPopup = this.Controls.Find("cbPopup", true);
            if (foundCbPopup.Length > 0 && foundCbPopup[0] is ComboBox cbPopup)
            {
                cbPopup.DropDownStyle = ComboBoxStyle.DropDownList;
                cbPopup.Items.Clear();
                cbPopup.Items.AddRange(new object[] { "Popup", "No Popup" });
                cbPopup.SelectedIndex = 0;
                cbPopup.Visible = false;
                cbPopup.DropDownClosed += (s, ev) => BeginInvoke(new Action(() => cbPopup.Visible = false));

                label15.MouseDown += (s, ev) =>
                {
                    DateTime now = DateTime.Now;
                    popupUnlockClicks = (now - lastPopupUnlockClick <= PopupUnlockClickInterval) ? popupUnlockClicks + 1 : 1;
                    lastPopupUnlockClick = now;
                    if (popupUnlockClicks < PopupUnlockClickCount) return;

                    popupUnlockClicks = 0;
                    cbPopup.Visible = true;
                    cbPopup.BringToFront();
                    cbPopup.Focus();
                    cbPopup.DroppedDown = true;
                };
            }

            cbMES.DropDownStyle = ComboBoxStyle.DropDownList;
            cbMES.Items.Clear();
            cbMES.Items.AddRange(new object[] { "MES", "No MES" });
            cbMES.SelectedIndex = 1;
            cbMES.SelectedIndexChanged += (s, e) =>
            {
                if (foundBarcode.Length > 0 && foundBarcode[0] is TextBox txt)
                {
                    txt.Clear();
                }
            };

            cbManualAuto.DropDownStyle = ComboBoxStyle.DropDownList;
            cbManualAuto.Items.Clear();
            cbManualAuto.Items.AddRange(new object[] { "Manual", "Auto" });
            cbManualAuto.SelectedIndex = 0;
            cbManualAuto.SelectedIndexChanged += (s, e) =>
            {
                _barcodeBuffer.Clear();
                _pendingBarcode = null;
            };

            if (this.Controls.Find("cbMO", true).Length > 0 && this.Controls.Find("cbMO", true)[0] is ComboBox cbMoControl)
            {
                cbMoControl.DropDownStyle = ComboBoxStyle.DropDownList;
                cbMoControl.SelectedIndexChanged += cbMO_SelectedIndexChanged;
            }

            if (cbSlave.Items.Count == 0)
            {
                cbSlave.Items.AddRange(new object[] { "1", "2", "3", "4", "5" });
                cbSlave.SelectedIndex = 0;
            }

            if (cbStep != null)
            {
                cbStep.DropDownStyle = ComboBoxStyle.DropDownList;
            }

            if (btPLCStart != null) btPLCStart.Click += btPLCStart_Click;
            if (btPLCStop != null) btPLCStop.Click += btPLCStop_Click;
            if (btStepRefresh != null) btStepRefresh.Click += btStepRefresh_Click;
            if (btConnectKeynce != null) btConnectKeynce.Click += btConnectKeynce_Click;
            if (btRefreshThermistorUsb != null) btRefreshThermistorUsb.Click += btRefreshThermistorUsb_Click;
            if (btConnectThermistor != null) btConnectThermistor.Click += btConnectThermistor_Click;
            if (btTestThermistor != null) btTestThermistor.Click += btTestThermistor_Click;
            btSetting.Click += btSetting_Click;

            txtEMPID.KeyDown += txtEMPID_KeyDown;
            txtEMPID.TextChanged += (s, e) =>
            {
                if (!isVerifyingOperator) ResetOperatorVerification();
            };
            ResetOperatorVerification();
            ApplySettingLock();

            Control[] foundApiTxt = this.Controls.Find("txtAPI", true);
            if (foundApiTxt.Length > 0 && foundApiTxt[0] is TextBox txtApi)
            {
                txtApi.Multiline = true;
                txtApi.ScrollBars = ScrollBars.Vertical;
                txtApi.WordWrap = true;
            }

            for (int i = 1; i <= 12; i++)
            {
                int index = i - 1;
                Control[] foundTxt = this.Controls.Find($"txtMN{i}", true);
                if (foundTxt.Length > 0 && foundTxt[0] is TextBox txt)
                {
                    txt.Leave += (s, e) => SaveMNAddresses();
                    txt.TextChanged += (s, e) =>
                    {
                        cachedMnAddresses[index] = txt.Text.Trim();
                        SaveMNAddresses();
                    };
                }

                Control[] foundBtnOn = this.Controls.Find($"btONMN{i}", true);
                if (foundBtnOn.Length > 0 && foundBtnOn[0] is Button btnOn)
                {
                    btnOn.Click += BtnONMN_Click;
                }

                Control[] foundBtnOff = this.Controls.Find($"btOFFMN{i}", true);
                if (foundBtnOff.Length > 0 && foundBtnOff[0] is Button btnOff)
                {
                    btnOff.Click += BtnOFFMN_Click;
                }
            }

            if (dgvSensorResults != null)
            {
                dgvSensorResults.Columns.Clear();
                dgvSensorResults.ReadOnly = true;
                dgvSensorResults.AllowUserToAddRows = false;
                dgvSensorResults.AllowUserToDeleteRows = false;
                dgvSensorResults.RowHeadersVisible = false;
                dgvSensorResults.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
                dgvSensorResults.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;

                dgvSensorResults.Columns.Add("colStep", "Step");
                dgvSensorResults.Columns.Add("colSpec", "Spec");
                dgvSensorResults.Columns.Add("colMeasured", "Measured");
                dgvSensorResults.Columns.Add("colResult", "Result");
                dgvSensorResults.Columns.Add("colTimeStart", "Start Time");
                dgvSensorResults.Columns.Add("colTimeEnd", "End Time");
            }

            ResetAllPanelsToGray();
            UpdatePlcStatusIndicator(false);
            UpdateDmmStatusIndicator(false);
            UpdateSensorLabel("0.0000", Color.Gray);

            SetPassFailReady();
        }

        #region UI Theme

        // โทนสี Delta Electronics (ไฟสถานะ PLC/MN ยังใช้ LimeGreen/Crimson เดิม)
        private static readonly Color ThemeBackground = Color.FromArgb(238, 242, 247);
        private static readonly Color ThemeCard = Color.White;
        private static readonly Color ThemeBorder = Color.FromArgb(216, 222, 230);
        private static readonly Color ThemeText = Color.FromArgb(30, 41, 59);
        private static readonly Color ThemeMutedText = Color.FromArgb(71, 85, 105);
        private static readonly Color ThemeHeader = Color.FromArgb(0, 45, 90);        // Delta Navy
        private static readonly Color ThemePrimary = Color.FromArgb(0, 94, 184);      // Delta Blue
        private static readonly Color ThemeSuccess = Color.FromArgb(22, 163, 74);
        private static readonly Color ThemeDanger = Color.FromArgb(220, 38, 38);
        private static readonly Color ThemeNeutral = Color.FromArgb(100, 116, 139);
        private static readonly Color ThemeWarning = Color.FromArgb(217, 119, 6);
        private static readonly Color ThemeGridLine = Color.FromArgb(226, 232, 240);
        private static readonly Color ThemeInputReadOnly = Color.FromArgb(243, 246, 250);
        private static readonly Color ThemeTabIdle = Color.FromArgb(226, 233, 242);
        private const string ThemeFontName = "Segoe UI";

        // ขนาด ClientSize ที่ใช้เป็นฐานของระบบ Resize (ดู Form2_Load)
        private const int ThemeDesignWidth = 1590;
        private const int ThemeHeaderHeight = 48;

        private Panel pnHeader;

        // ต้องเรียกก่อน RecordInitialControlStates() เพื่อให้ระบบ Resize จำฟอนต์ใหม่เป็นค่าตั้งต้น
        private void ApplyTheme()
        {
            this.Text = "Thermistor Test Station — DELTA";
            this.BackColor = ThemeBackground;
            ApplyThemeToChildren(this);
            BuildHeaderBar();

            if (dgvSensorResults != null) StyleDataGrid(dgvSensorResults);
            if (dgvMesQueue != null) StyleDataGrid(dgvMesQueue);

            if (lbSensorValue != null)
            {
                lbSensorValue.Font = new Font(ThemeFontName, lbSensorValue.Font.Size, FontStyle.Bold);
            }

            if (lbPassFail != null)
            {
                lbPassFail.AutoSize = false;
                lbPassFail.TextAlign = ContentAlignment.MiddleCenter;
                lbPassFail.ForeColor = Color.White;
                lbPassFail.TextChanged += (s, e) => FitPassFailFont();
                lbPassFail.SizeChanged += (s, e) => FitPassFailFont();
                FitPassFailFont();
            }
        }

        // หาขนาดฟอนต์ใหญ่สุดที่ข้อความ (READY / TEST / PASS / FAIL) ยังพอดีกล่อง lbPassFail
        private void FitPassFailFont()
        {
            if (lbPassFail == null || string.IsNullOrEmpty(lbPassFail.Text)) return;

            const int padding = 8;
            Size available = new Size(lbPassFail.ClientSize.Width - padding * 2, lbPassFail.ClientSize.Height - padding * 2);
            if (available.Width <= 0 || available.Height <= 0) return;

            float size = 8f;
            for (float candidate = 80f; candidate > 8f; candidate -= 2f)
            {
                using (var test = new Font(ThemeFontName, candidate, FontStyle.Bold))
                {
                    Size measured = TextRenderer.MeasureText(lbPassFail.Text, test, Size.Empty, TextFormatFlags.NoPadding);
                    if (measured.Width <= available.Width && measured.Height <= available.Height)
                    {
                        size = candidate;
                        break;
                    }
                }
            }

            if (Math.Abs(lbPassFail.Font.Size - size) > 0.1f || !lbPassFail.Font.Bold)
            {
                lbPassFail.Font = new Font(ThemeFontName, size, FontStyle.Bold);
            }
        }

        private void SetPassFailReady()
        {
            lbPassFail.Text = "READY";
            lbPassFail.ForeColor = Color.White;
            lbPassFail.BackColor = ThemeNeutral;
        }

        // สไตล์ตารางร่วมกัน (dgvSensorResults, dgvMesQueue)
        private void StyleDataGrid(DataGridView dgv)
        {
            // พื้นที่ว่างใต้แถวสีอ่อนกว่าการ์ดเล็กน้อย ให้เห็นขอบเขตตารางโดยไม่ต้องมีเส้นขอบ
            dgv.BackgroundColor = ThemeBackground;
            dgv.BorderStyle = BorderStyle.None;
            dgv.GridColor = ThemeGridLine;
            dgv.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            dgv.EnableHeadersVisualStyles = false;
            dgv.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            dgv.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            dgv.ColumnHeadersHeight = 36;
            dgv.ColumnHeadersDefaultCellStyle.BackColor = ThemeHeader;
            dgv.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
            dgv.ColumnHeadersDefaultCellStyle.SelectionBackColor = ThemeHeader;
            dgv.ColumnHeadersDefaultCellStyle.Font = new Font(ThemeFontName, dgv.Font.Size, FontStyle.Bold);
            dgv.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            dgv.DefaultCellStyle.ForeColor = ThemeText;
            dgv.DefaultCellStyle.SelectionBackColor = Color.FromArgb(214, 232, 250);
            dgv.DefaultCellStyle.SelectionForeColor = ThemeText;
            dgv.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            dgv.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(247, 250, 253);
        }

        private void ApplyThemeToChildren(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                c.Font = new Font(ThemeFontName, c.Font.Size, c.Font.Style);

                if (c is GroupBox gb)
                {
                    gb.BackColor = ThemeCard;
                    gb.ForeColor = ThemeHeader;
                    gb.Font = new Font(ThemeFontName, gb.Font.Size, FontStyle.Bold);
                    gb.Paint += GroupBoxCard_Paint;
                    gb.SizeChanged += (s, e) => ((Control)s).Invalidate();
                }
                else if (c is TabControl tc)
                {
                    tc.DrawMode = TabDrawMode.OwnerDrawFixed;
                    tc.SizeMode = TabSizeMode.Fixed;
                    tc.ItemSize = new Size(120, 30);
                    tc.DrawItem += TabControl_DrawItem;
                }
                else if (c is TabPage tp)
                {
                    tp.UseVisualStyleBackColor = false;
                    tp.BackColor = ThemeCard;
                }
                else if (c is Button btn)
                {
                    StyleButton(btn, GetButtonColor(btn.Name));
                }
                else if (c is TextBox tb)
                {
                    tb.ForeColor = ThemeText;
                    // ช่อง SN ยังพื้นขาวให้เด่น แม้เป็น ReadOnly
                    tb.BackColor = tb.ReadOnly && tb.Name != "txtBarcode" ? ThemeInputReadOnly : ThemeCard;
                }
                else if (c is ComboBox cb)
                {
                    cb.ForeColor = ThemeText;
                }
                else if (c is Label lbl && lbl.Name != "lbPassFail")
                {
                    // ป้ายชื่อช่อง ("Line :", "SN :" ...) สีรอง ให้ค่าในช่องเด่นกว่า
                    lbl.ForeColor = lbl.Text.TrimEnd().EndsWith(":") ? ThemeMutedText : ThemeText;
                }

                if (c.HasChildren)
                {
                    ApplyThemeToChildren(c);
                }
            }
        }

        private static Color GetButtonColor(string name)
        {
            if (name.StartsWith("btONMN") || name == "btPLCStart") return ThemeSuccess;
            if (name.StartsWith("btOFFMN") || name == "btPLCStop") return ThemeDanger;
            if (name == "btStepRefresh" || name == "btRefreshThermistorUsb") return ThemeNeutral;
            return ThemePrimary;
        }

        private static void StyleButton(Button btn, Color color)
        {
            btn.UseVisualStyleBackColor = false;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 0;
            btn.BackColor = color;
            btn.ForeColor = Color.White;
            btn.Font = new Font(ThemeFontName, btn.Font.Size, FontStyle.Bold);
            btn.Cursor = Cursors.Hand;
        }

        // แถบหัวโปรแกรม: โลโก้ DELTA + ชื่อ Station (วาดใน Paint) และไฟสถานะ PLC / Thermistor ด้านขวา
        private void BuildHeaderBar()
        {
            pnHeader = new Panel
            {
                Name = "pnHeader",
                Dock = DockStyle.Top,
                Height = ThemeHeaderHeight,
                BackColor = ThemeHeader
            };
            pnHeader.Paint += HeaderBar_Paint;
            pnHeader.SizeChanged += (s, e) => pnHeader.Invalidate();
            this.Controls.Add(pnHeader);

            // ย้ายป้าย / ไฟสถานะเดิมขึ้นแถบหัว (ชื่อ Control เดิม ใช้ Controls.Find ได้เหมือนเดิม) เรียงจากขวาไปซ้าย
            const int dot = 16;
            const int gapAfterLabel = 6;
            const int gapBetweenGroups = 28;
            int x = ThemeDesignWidth - 24;

            foreach (var pair in new[] { (label17, pnThermistorConnection), (label16, pnPLCConnection) })
            {
                Label lbl = pair.Item1;
                Panel indicator = pair.Item2;
                if (lbl == null || indicator == null) continue;

                indicator.BackColor = Color.Crimson; // ต่อสำเร็จแล้วค่อยเปลี่ยนเป็นเขียว
                indicator.Size = new Size(dot, dot);
                x -= dot;
                indicator.Location = new Point(x, (ThemeHeaderHeight - dot) / 2);
                indicator.Paint += StatusDot_Paint;
                pnHeader.Controls.Add(indicator);

                lbl.Text = lbl.Text.Replace(":", "").Trim();
                lbl.AutoSize = true;
                lbl.ForeColor = Color.White;
                lbl.Font = new Font(ThemeFontName, 10f, FontStyle.Bold);
                x -= gapAfterLabel + lbl.PreferredWidth;
                lbl.Location = new Point(x, (ThemeHeaderHeight - lbl.PreferredHeight) / 2);
                pnHeader.Controls.Add(lbl);

                x -= gapBetweenGroups;
            }
        }

        private void HeaderBar_Paint(object sender, PaintEventArgs e)
        {
            Panel header = (Panel)sender;
            Graphics g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int h = header.Height;
            float logo = h * 0.5f;
            float left = h * 0.4f;
            float top = (h - logo) / 2f;

            // โลโก้สามเหลี่ยม (Delta)
            PointF[] triangle =
            {
                new PointF(left, top + logo),
                new PointF(left + logo / 2f, top),
                new PointF(left + logo, top + logo)
            };
            using (var fill = new SolidBrush(ThemePrimary))
            using (var outline = new Pen(Color.White, Math.Max(2f, h * 0.05f)))
            {
                g.FillPolygon(fill, triangle);
                g.DrawPolygon(outline, triangle);
            }

            float textX = left + logo + h * 0.25f;
            using (var brand = new Font(ThemeFontName, h * 0.40f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var title = new Font(ThemeFontName, h * 0.32f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var white = new SolidBrush(Color.White))
            using (var subtle = new SolidBrush(Color.FromArgb(190, 210, 235)))
            using (var divider = new Pen(Color.FromArgb(90, 255, 255, 255), 1f))
            {
                SizeF brandSize = g.MeasureString("DELTA", brand);
                g.DrawString("DELTA", brand, white, textX, (h - brandSize.Height) / 2f);

                float dividerX = textX + brandSize.Width + h * 0.2f;
                g.DrawLine(divider, dividerX, h * 0.28f, dividerX, h * 0.72f);

                SizeF titleSize = g.MeasureString("Thermistor Test Station", title);
                g.DrawString("Thermistor Test Station", title, subtle, dividerX + h * 0.25f, (h - titleSize.Height) / 2f);
            }

            DrawShiftCount(g, header);
        }

        // ตัวนับ OK / NG ของกะปัจจุบัน วาดกลางแถบหัว: "DAY SHIFT 07:40–19:10   OK 120   NG 3"
        private void DrawShiftCount(Graphics g, Panel header)
        {
            int h = header.Height;
            string shiftText = _shiftIsDay ? "DAY SHIFT 07:40–19:10" : "NIGHT SHIFT 19:40–07:10";

            using (var label = new Font(ThemeFontName, h * 0.28f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var number = new Font(ThemeFontName, h * 0.40f, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                var parts = new (string Text, Font Font, Color Color)[]
                {
                    (shiftText, label, Color.FromArgb(190, 210, 235)),
                    ("     OK ", label, Color.White),
                    (_shiftOkCount.ToString(), number, Color.FromArgb(74, 222, 128)),
                    ("     NG ", label, Color.White),
                    (_shiftNgCount.ToString(), number, Color.FromArgb(248, 113, 113)),
                };

                const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
                int total = 0;
                foreach (var p in parts) total += TextRenderer.MeasureText(g, p.Text, p.Font, Size.Empty, flags).Width;

                // ชิดขอบล่างร่วมกัน ให้ข้อความเล็กกับตัวเลขใหญ่อยู่บรรทัดเดียวกัน
                int numberHeight = TextRenderer.MeasureText(g, "0", number, Size.Empty, flags).Height;
                int bottom = (h + numberHeight) / 2;

                int x = (header.Width - total) / 2;
                foreach (var p in parts)
                {
                    Size size = TextRenderer.MeasureText(g, p.Text, p.Font, Size.Empty, flags);
                    TextRenderer.DrawText(g, p.Text, p.Font, new Point(x, bottom - size.Height), p.Color, flags);
                    x += size.Width;
                }
            }
        }

        // ไฟสถานะวงกลม: สีจริงอยู่ที่ BackColor ของ Panel (UpdatePlcStatusIndicator / UpdateDmmStatusIndicator เป็นคนตั้ง)
        private void StatusDot_Paint(object sender, PaintEventArgs e)
        {
            Panel pn = (Panel)sender;
            Graphics g = e.Graphics;
            g.Clear(pn.Parent?.BackColor ?? ThemeHeader);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            int side = Math.Min(pn.ClientSize.Width, pn.ClientSize.Height) - 2;
            if (side <= 0) return;
            var rect = new Rectangle((pn.ClientSize.Width - side) / 2, (pn.ClientSize.Height - side) / 2, side, side);
            using (var fill = new SolidBrush(pn.BackColor))
            using (var ring = new Pen(Color.FromArgb(200, 255, 255, 255), 1.5f))
            {
                g.FillEllipse(fill, rect);
                g.DrawEllipse(ring, rect);
            }
        }

        // GroupBox แบบการ์ด: พื้นขาว ขอบบาง หัวข้อสี Navy + ขีดเน้น Delta Blue
        private void GroupBoxCard_Paint(object sender, PaintEventArgs e)
        {
            GroupBox gb = (GroupBox)sender;
            Graphics g = e.Graphics;
            g.Clear(gb.Parent?.BackColor ?? ThemeBackground);

            var card = new Rectangle(0, 0, gb.Width - 1, gb.Height - 1);
            using (var fill = new SolidBrush(ThemeCard))
            using (var border = new Pen(ThemeBorder))
            {
                g.FillRectangle(fill, card);
                g.DrawRectangle(border, card);
            }

            Size textSize = TextRenderer.MeasureText(gb.Text, gb.Font);
            TextRenderer.DrawText(g, gb.Text, gb.Font, new Point(10, 2), ThemeHeader);

            using (var accent = new SolidBrush(ThemePrimary))
            {
                g.FillRectangle(accent, 10, 2 + textSize.Height, Math.Max(28, textSize.Width), 2);
            }
        }

        // Tab แบบแบนขนาดเท่ากัน: Tab ที่เลือกพื้น Delta Blue ตัวขาว
        private void TabControl_DrawItem(object sender, DrawItemEventArgs e)
        {
            TabControl tc = (TabControl)sender;
            bool selected = e.Index == tc.SelectedIndex;
            Rectangle r = tc.GetTabRect(e.Index);

            using (var back = new SolidBrush(selected ? ThemePrimary : ThemeTabIdle))
            {
                e.Graphics.FillRectangle(back, r);
            }

            using (var font = new Font(tc.Font, selected ? FontStyle.Bold : FontStyle.Regular))
            {
                TextRenderer.DrawText(e.Graphics, tc.TabPages[e.Index].Text, font, r,
                    selected ? Color.White : ThemeText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }

        #endregion

        #region Shift OK / NG Counter

        // กะเช้า 07:40–19:10, กะดึก 19:40–07:10 — ช่วงพักนับรวมกะที่เพิ่งจบ เส้นแบ่งกะจึงเป็น 07:40 และ 19:40
        private static readonly TimeSpan DayShiftStart = new TimeSpan(7, 40, 0);
        private static readonly TimeSpan NightShiftStart = new TimeSpan(19, 40, 0);

        private readonly string shiftCountFilePath = Path.Combine(Application.StartupPath, "shift_count.cfg");
        private readonly System.Windows.Forms.Timer shiftTimer = new System.Windows.Forms.Timer { Interval = 30000 };
        private string _shiftKey;
        private bool _shiftIsDay;
        private int _shiftOkCount;
        private int _shiftNgCount;

        // รหัสกะ "yyyy-MM-dd|D" / "yyyy-MM-dd|N" — ก่อน 07:40 เป็นกะดึกของเมื่อวาน
        private static string GetShiftKey(DateTime now, out bool isDay)
        {
            TimeSpan t = now.TimeOfDay;
            isDay = t >= DayShiftStart && t < NightShiftStart;
            DateTime shiftDate = t < DayShiftStart ? now.Date.AddDays(-1) : now.Date;
            return $"{shiftDate:yyyy-MM-dd}|{(isDay ? "D" : "N")}";
        }

        private void InitShiftCounter()
        {
            _shiftKey = GetShiftKey(DateTime.Now, out _shiftIsDay);
            _shiftOkCount = 0;
            _shiftNgCount = 0;

            // รูปแบบไฟล์: yyyy-MM-dd|D|OK|NG — เปิดโปรแกรมใหม่ในกะเดิมให้นับต่อ
            try
            {
                if (File.Exists(shiftCountFilePath))
                {
                    string[] parts = File.ReadAllText(shiftCountFilePath).Trim().Split('|');
                    if (parts.Length == 4 && $"{parts[0]}|{parts[1]}" == _shiftKey)
                    {
                        int.TryParse(parts[2], out _shiftOkCount);
                        int.TryParse(parts[3], out _shiftNgCount);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ไม่สามารถอ่าน {shiftCountFilePath}: {ex.Message}");
            }

            shiftTimer.Tick += (s, e) => CheckShiftRollover();
            shiftTimer.Start();
            pnHeader?.Invalidate();
        }

        // ข้ามกะแล้วเริ่มนับ 0 ใหม่
        private void CheckShiftRollover()
        {
            string key = GetShiftKey(DateTime.Now, out bool isDay);
            if (key == _shiftKey) return;

            _shiftKey = key;
            _shiftIsDay = isDay;
            _shiftOkCount = 0;
            _shiftNgCount = 0;
            SaveShiftCount();
            pnHeader?.Invalidate();
        }

        private void AddShiftCount(bool isPass)
        {
            CheckShiftRollover();
            if (isPass) _shiftOkCount++;
            else _shiftNgCount++;
            SaveShiftCount();
            pnHeader?.Invalidate();
        }

        private void SaveShiftCount()
        {
            try
            {
                File.WriteAllText(shiftCountFilePath, $"{_shiftKey}|{_shiftOkCount}|{_shiftNgCount}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ไม่สามารถบันทึก {shiftCountFilePath}: {ex.Message}");
            }
        }

        #endregion

        private async void Form2_Load(object sender, EventArgs e)
        {
            this.StartPosition = FormStartPosition.CenterScreen;
            this.ClientSize = new Size(1590, 658);

            if (!File.Exists(configFilePath))
            {
                txtIP.Text = "192.168.1.30";
                txtPort.Text = "502";
                cbSlave.SelectedIndex = 0;
                SaveModbusSettings();
            }
            else
            {
                LoadModbusSettings();
            }

            if (!File.Exists(mnConfigFilePath))
            {
                SaveMNAddresses();
            }
            else
            {
                LoadMNAddresses();
            }

            for (int i = 1; i <= 12; i++)
            {
                Control[] found = this.Controls.Find($"txtMN{i}", true);
                if (found.Length > 0 && found[0] is TextBox txt)
                {
                    cachedMnAddresses[i - 1] = txt.Text.Trim();
                }
            }

            try
            {
                if (txtIP != null)
                {
                    txtIP.ReadOnly = false;
                    txtIP.Enabled = true;
                    txtIP.BringToFront();
                }
                if (txtPort != null)
                {
                    txtPort.ReadOnly = false;
                    txtPort.Enabled = true;
                    txtPort.BringToFront();
                }

                for (int i = 1; i <= 12; i++)
                {
                    Control[] foundTxt = this.Controls.Find($"txtMN{i}", true);
                    if (foundTxt.Length > 0 && foundTxt[0] is TextBox txt)
                    {
                        txt.ReadOnly = false;
                        txt.Enabled = true;
                        txt.BringToFront();
                    }
                }
            }
            catch { }

            _ = ConnectPlcAsync(isSilent: true);

            LoadKeyenceSettings();
            _ = ConnectKeyenceAsync(isSilent: true);

            connectionWatchTimer.Tick += ConnectionWatchTimer_Tick;
            connectionWatchTimer.Start();

            LoadThermistorSettings();
            StartDmmRealtimeMonitor();

            LoadMesDelaySettings();
            numMesDelay.ValueChanged += (s, ev) => SaveMesDelaySettings();

            SetupMesQueueGrid();
            _mesQueueTimer.Tick += MesQueueTimer_Tick;
            _mesQueueTimer.Start();
            this.FormClosing += Form2_FormClosing;

            await LoadAllLinesAndStationsAsync();
            RestoreLastSelectedLineAndStation();
            await LoadStepRecipesAsync();

            _originalFormSize = new Size(1590, 658);
            RecordInitialControlStates(this);

            this.Resize += Form2_Resize;

            // เชื่อม Automation Dashboard (หน้า Test Config): ตั้งค่า / สถานะ / ผลเทส — Form2.Remote.cs
            StartRemoteAgent();
        }

        #region Line, Station, Group, Section & MO API Integration

        private async Task LoadAllLinesAndStationsAsync()
        {
            string empNo = !string.IsNullOrEmpty(UserSession.EmployeeId) ? UserSession.EmployeeId : DEFAULT_MES_EMP_NO;
            cbLines.Enabled = false;
            cbStations.Enabled = false;

            try
            {
                lineStationMap.Clear();
                stationInfoMap.Clear();
                cbLines.Items.Clear();
                cbStations.Items.Clear();

                await FetchAllLineDataFromApiAsync(empNo);

                if (lineStationMap.Count > 0)
                {
                    List<string> lines = new List<string>(lineStationMap.Keys);
                    lines.Sort();

                    cbLines.BeginUpdate();
                    foreach (var line in lines)
                    {
                        cbLines.Items.Add(line);
                    }
                    cbLines.EndUpdate();

                    cbLines.SelectedIndex = -1;
                }
                else
                {
                    MessageBox.Show("ไม่พบข้อมูล Line จาก API", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"เกิดข้อผิดพลาดในการโหลด Line/Station (ALL):\n{ex.Message}", "API Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                ApplySettingLock();
            }
        }

        private async Task FetchAllLineDataFromApiAsync(string empNo)
        {
            string url = $"{API_MES_BASE_URL}/query/lineinfo?empNo={empNo}&line=ALL";

            using (HttpClient client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                HttpResponseMessage response = await client.GetAsync(url);

                if (response.IsSuccessStatusCode)
                {
                    string jsonResponse = await response.Content.ReadAsStringAsync();
                    var objectMatches = Regex.Matches(jsonResponse, @"\{[^{}]*\}");

                    foreach (Match objMatch in objectMatches)
                    {
                        string block = objMatch.Value;
                        var lineMatch = Regex.Match(block, "\"LINE(?:_NAME)?\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                        var stationMatch = Regex.Match(block, "\"STATION(?:_NAME)?\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                        var sectionMatch = Regex.Match(block, "\"SECTION(?:_NAME)?\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
                        var groupMatch = Regex.Match(block, "\"GROUP(?:_NAME)?\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);

                        if (lineMatch.Success && stationMatch.Success)
                        {
                            string line = lineMatch.Groups[1].Value.Trim();
                            string station = stationMatch.Groups[1].Value.Trim();
                            string section = sectionMatch.Success ? sectionMatch.Groups[1].Value.Trim() : "";
                            string group = groupMatch.Success ? groupMatch.Groups[1].Value.Trim() : "";

                            if (!string.IsNullOrEmpty(line) && !string.IsNullOrEmpty(station))
                            {
                                if (!lineStationMap.ContainsKey(line))
                                {
                                    lineStationMap[line] = new List<string>();
                                }

                                if (!lineStationMap[line].Contains(station))
                                {
                                    lineStationMap[line].Add(station);
                                }

                                string mapKey = $"{line}_{station}";
                                stationInfoMap[mapKey] = new StationDetailModel
                                {
                                    LineName = line,
                                    StationName = station,
                                    SectionName = section,
                                    GroupName = group
                                };
                            }
                        }
                    }

                    foreach (var key in lineStationMap.Keys)
                    {
                        lineStationMap[key].Sort();
                    }
                }
                else
                {
                    throw new Exception($"Server ตอบกลับด้วยรหัส: {response.StatusCode}");
                }
            }
        }

        private async void cbLines_SelectedIndexChanged(object sender, EventArgs e)
        {
            SetTextControl("txtGroup", "");
            SetTextControl("txtSection", "");

            // ผลตรวจพนักงานผูกกับ Line → เปลี่ยน Line ต้องตรวจใหม่
            ResetOperatorVerification();

            if (cbLines.SelectedItem == null)
            {
                cbStations.Items.Clear();
                ClearMoAndModelControls();
                ApplySettingLock();
                return;
            }

            string selectedLine = cbLines.SelectedItem.ToString();

            cbStations.BeginUpdate();
            cbStations.Items.Clear();

            if (lineStationMap.TryGetValue(selectedLine, out List<string> stations) && stations.Count > 0)
            {
                foreach (var st in stations)
                {
                    cbStations.Items.Add(st);
                }

                cbStations.EndUpdate();
                cbStations.SelectedIndex = -1;
            }
            else
            {
                cbStations.EndUpdate();
            }

            ApplySettingLock();
            await LoadMoListBySelectedLineAsync(selectedLine);
        }

        private void cbStations_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (cbLines.SelectedItem == null || cbStations.SelectedItem == null)
            {
                SetTextControl("txtGroup", "");
                SetTextControl("txtSection", "");
                return;
            }

            string selectedLine = cbLines.SelectedItem.ToString();
            string selectedStation = cbStations.SelectedItem.ToString();
            string mapKey = $"{selectedLine}_{selectedStation}";

            if (stationInfoMap.TryGetValue(mapKey, out StationDetailModel detail))
            {
                SetTextControl("txtGroup", detail.GroupName);
                SetTextControl("txtSection", detail.SectionName);
            }
            else
            {
                SetTextControl("txtGroup", "");
                SetTextControl("txtSection", "");
            }

            SaveLastSelectedLineAndStation();
        }

        private void SetTextControl(string controlName, string value)
        {
            Control[] found = this.Controls.Find(controlName, true);
            if (found.Length > 0 && found[0] is TextBox txt)
            {
                txt.Text = value;
            }
        }

        private async Task LoadMoListBySelectedLineAsync(string targetLineName)
        {
            ClearMoAndModelControls();

            string empNo = !string.IsNullOrEmpty(UserSession.EmployeeId) ? UserSession.EmployeeId : DEFAULT_MES_EMP_NO;
            string url = $"{API_MES_BASE_URL}/query/molist?empNo={empNo}&mode=0&moType=0&line=0";

            try
            {
                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromSeconds(15);
                    HttpResponseMessage response = await client.GetAsync(url);

                    if (response.IsSuccessStatusCode)
                    {
                        string jsonResponse = await response.Content.ReadAsStringAsync();

                        using (JsonDocument doc = JsonDocument.Parse(jsonResponse))
                        {
                            JsonElement root = doc.RootElement;
                            JsonElement dataArray = default;

                            if (root.ValueKind == JsonValueKind.Array)
                            {
                                dataArray = root;
                            }
                            else if (root.ValueKind == JsonValueKind.Object)
                            {
                                foreach (JsonProperty prop in root.EnumerateObject())
                                {
                                    if (prop.Value.ValueKind == JsonValueKind.Array)
                                    {
                                        dataArray = prop.Value;
                                        break;
                                    }
                                }
                            }

                            if (dataArray.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement item in dataArray.EnumerateArray())
                                {
                                    string lineInJson = "";
                                    string moNumber = "";
                                    string modelName = "";

                                    foreach (JsonProperty prop in item.EnumerateObject())
                                    {
                                        string key = prop.Name.ToUpper();
                                        string val = prop.Value.ToString().Trim();

                                        if (key == "LINE" || key == "LINE_NAME" || key == "PDLINE_NAME")
                                            lineInJson = val;
                                        else if (key == "MO_NUMBER" || key == "MO" || key == "MONUMBER")
                                            moNumber = val;
                                        else if (key == "MODEL_NAME" || key == "MODEL" || key == "MODELNAME")
                                            modelName = val;
                                    }

                                    if (string.Equals(lineInJson, targetLineName.Trim(), StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (!string.IsNullOrEmpty(moNumber) && !moModelMap.ContainsKey(moNumber))
                                        {
                                            moModelMap[moNumber] = modelName;
                                        }
                                    }
                                }
                            }
                        }

                        Control[] foundMo = this.Controls.Find("cbMO", true);
                        if (foundMo.Length > 0 && foundMo[0] is ComboBox cbMo)
                        {
                            cbMo.BeginUpdate();
                            cbMo.Items.Clear();

                            foreach (var mo in moModelMap.Keys)
                            {
                                cbMo.Items.Add(mo);
                            }

                            cbMo.EndUpdate();
                            ApplySettingLock();

                            if (cbMo.Items.Count > 0)
                            {
                                cbMo.SelectedIndex = 0;
                            }
                        }
                    }
                    else
                    {
                        MessageBox.Show($"ดึงข้อมูล MO List ล้มเหลว (HTTP Status: {response.StatusCode})", "API Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"เกิดข้อผิดพลาดในการโหลด MO List:\n{ex.Message}", "API Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void cbMO_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (sender is ComboBox cbMo && cbMo.SelectedItem != null)
            {
                string selectedMo = cbMo.SelectedItem.ToString();

                if (moModelMap.TryGetValue(selectedMo, out string modelName))
                {
                    SetTxtModelText(modelName);
                }
                else
                {
                    SetTxtModelText("");
                }
            }
            else
            {
                SetTxtModelText("");
            }
        }

        private void SetTxtModelText(string text)
        {
            Control[] foundModel = this.Controls.Find("txtModel", true);
            if (foundModel.Length > 0 && foundModel[0] is TextBox txtModel)
            {
                txtModel.Text = text;
            }
        }

        private void ClearMoAndModelControls()
        {
            moModelMap.Clear();

            Control[] foundMo = this.Controls.Find("cbMO", true);
            if (foundMo.Length > 0 && foundMo[0] is ComboBox cbMo)
            {
                cbMo.Items.Clear();
                cbMo.SelectedIndex = -1;
            }

            SetTxtModelText("");
        }

        #endregion

        #region Setting Lock & Operator Check (operator-data API)

        // cbLines / cbStations / cbMO / cbMES แก้ได้เฉพาะตอนปลดล็อกผ่าน btSetting
        private void ApplySettingLock()
        {
            cbLines.Enabled = isSettingUnlocked && cbLines.Items.Count > 0;
            cbStations.Enabled = isSettingUnlocked && cbStations.Items.Count > 0;
            cbMO.Enabled = isSettingUnlocked && cbMO.Items.Count > 0;
            cbMES.Enabled = isSettingUnlocked;
            numMesDelay.Enabled = isSettingUnlocked;
            btSetting.Text = isSettingUnlocked ? "Lock" : "Setting";
        }

        private void btSetting_Click(object sender, EventArgs e)
        {
            if (isSettingUnlocked)
            {
                isSettingUnlocked = false;
                ApplySettingLock();
                return;
            }

            using (Login_Form login = new Login_Form())
            {
                login.StartPosition = FormStartPosition.CenterParent;
                if (login.ShowDialog(this) != DialogResult.OK) return;
            }

            isSettingUnlocked = true;
            ApplySettingLock();
        }

        private async void txtEMPID_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;

            e.SuppressKeyPress = true;
            await VerifyOperatorAsync();
        }

        private void ResetOperatorVerification()
        {
            verifiedOperatorId = "";
            txtEMPID.BackColor = SystemColors.Window;
        }

        private bool EnsureOperatorVerified()
        {
            if (!string.IsNullOrEmpty(verifiedOperatorId)) return true;

            MessageBox.Show("กรุณากรอกรหัสพนักงานที่ช่อง Employee ID แล้วกด Enter ให้ผ่านการตรวจสอบก่อนเริ่มงาน",
                            "Operator Check", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            txtEMPID.Focus();
            return false;
        }

        private async Task VerifyOperatorAsync()
        {
            if (isVerifyingOperator) return;

            string empId = txtEMPID.Text.Trim();
            string line = cbLines.SelectedItem?.ToString() ?? "";
            ResetOperatorVerification();

            if (string.IsNullOrEmpty(empId))
            {
                MessageBox.Show("กรุณากรอกรหัสพนักงาน", "Operator Check", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (string.IsNullOrEmpty(line))
            {
                MessageBox.Show("ยังไม่ได้เลือก Line กรุณากด Setting เพื่อเลือก Line ก่อน", "Operator Check", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            isVerifyingOperator = true;
            txtEMPID.ReadOnly = true;
            txtEMPID.BackColor = Color.FromArgb(254, 243, 199);

            string url = $"{API_OPERATOR_DATA_URL}?employee_id={Uri.EscapeDataString(empId)}&lines={Uri.EscapeDataString(line)}&station={OPERATOR_STATION}";

            try
            {
                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromSeconds(10);
                    HttpResponseMessage response = await client.GetAsync(url);
                    string body = await response.Content.ReadAsStringAsync();

                    // ระหว่างรอ API มีการเปลี่ยน Line → ผลนี้ใช้ไม่ได้แล้ว
                    if (!string.Equals(cbLines.SelectedItem?.ToString() ?? "", line, StringComparison.OrdinalIgnoreCase))
                    {
                        txtEMPID.BackColor = SystemColors.Window;
                        return;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        txtEMPID.BackColor = Color.FromArgb(254, 226, 226);
                        MessageBox.Show($"ตรวจสอบพนักงานไม่สำเร็จ (HTTP {(int)response.StatusCode}):\n{body}",
                                        "Operator Check", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    using (JsonDocument doc = JsonDocument.Parse(body))
                    {
                        JsonElement root = doc.RootElement;
                        string operatorName = GetJsonText(root, "operator_name");

                        JsonElement summary = default;
                        bool hasSummary = root.TryGetProperty("summary", out summary) && summary.ValueKind == JsonValueKind.Object;
                        // Station ที่ไม่มีข้อสอบบังคับ API ไม่ส่ง summary มา → ใช้ status ("pass") ตัดสินแทน
                        bool allPassed = hasSummary
                            ? summary.TryGetProperty("all_passed", out JsonElement allPassedElem) && allPassedElem.ValueKind == JsonValueKind.True
                            : string.Equals(GetJsonText(root, "status"), "pass", StringComparison.OrdinalIgnoreCase);
                        // ไม่มี summary → passed_exams / total_exams อยู่ระดับบนสุดของคำตอบ
                        JsonElement examCount = hasSummary ? summary : root;
                        string serverMsg = GetJsonText(root, "message");

                        if (allPassed)
                        {
                            verifiedOperatorId = empId;
                            txtEMPID.BackColor = Color.FromArgb(220, 252, 231);
                            string passNote = string.IsNullOrEmpty(serverMsg) ? "" : $"\n{serverMsg}";
                            MessageBox.Show($"พนักงาน {empId} {operatorName}\nผ่านการตรวจสอบ Line {line} / Station {OPERATOR_STATION}\nอนุญาตให้ทำงานได้{passNote}",
                                            "Operator Check: PASS", MessageBoxButtons.OK, MessageBoxIcon.Information);

                            // ย้าย Focus ออกจาก txtEMPID ไม่งั้นตัวดัก Scanner USB จะข้าม และบาร์โค้ดชิ้นงานจะถูกพิมพ์ลง txtEMPID
                            Control[] foundBarcode = this.Controls.Find("txtBarcode", true);
                            if (foundBarcode.Length > 0 && foundBarcode[0].CanFocus)
                                foundBarcode[0].Focus();
                            else
                                this.ActiveControl = null;
                            return;
                        }

                        List<string> failedExams = new List<string>();
                        if (root.TryGetProperty("details", out JsonElement details) && details.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement exam in details.EnumerateArray())
                            {
                                string status = GetJsonText(exam, "status");
                                if (string.Equals(status, "PASS", StringComparison.OrdinalIgnoreCase)) continue;

                                failedExams.Add($"- {GetJsonText(exam, "exam_key")} {GetJsonText(exam, "exam_name")}\n" +
                                                $"   คะแนน {GetJsonText(exam, "score")} (ต้องได้อย่างน้อย {GetJsonText(exam, "min_score")}) : {status}");
                            }
                        }

                        StringBuilder msg = new StringBuilder();
                        msg.AppendLine($"พนักงาน {empId} {operatorName}");
                        msg.AppendLine($"ไม่ผ่านการตรวจสอบ Line {line} / Station {OPERATOR_STATION}");
                        string totalExams = GetJsonText(examCount, "total_exams");
                        if (!string.IsNullOrEmpty(totalExams))
                        {
                            msg.AppendLine($"ผ่าน {GetJsonText(examCount, "passed_exams")} จาก {totalExams} หัวข้อ");
                        }
                        msg.AppendLine();

                        if (failedExams.Count > 0)
                        {
                            msg.AppendLine("หัวข้อที่ไม่ผ่าน:");
                            msg.AppendLine(string.Join("\n", failedExams));
                        }
                        else
                        {
                            msg.AppendLine(!string.IsNullOrEmpty(serverMsg) ? serverMsg : "ไม่พบข้อมูลการสอบของพนักงานใน Line / Station นี้");
                        }

                        txtEMPID.BackColor = Color.FromArgb(254, 226, 226);
                        MessageBox.Show(msg.ToString(), "Operator Check: FAIL", MessageBoxButtons.OK, MessageBoxIcon.Stop);
                    }
                }
            }
            catch (Exception ex)
            {
                txtEMPID.BackColor = Color.FromArgb(254, 226, 226);
                MessageBox.Show($"ไม่สามารถตรวจสอบพนักงานกับ Server (10.204.206.1:5000) ได้:\n{ex.Message}",
                                "Operator Check", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                isVerifyingOperator = false;
                txtEMPID.ReadOnly = false;
            }
        }

        // อ่านค่า Property เป็นข้อความ (รองรับทั้ง string และตัวเลข)
        private static string GetJsonText(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement value)) return "";
            if (value.ValueKind == JsonValueKind.String) return value.GetString();
            if (value.ValueKind == JsonValueKind.Null) return "";
            return value.GetRawText();
        }

        #endregion

        #region PLC Sequence Step (Runner Engine & Sensor Integration)

        public class RecipeComboItem
        {
            public string RecipeId { get; set; }
            public string RecipeName { get; set; }

            public override string ToString()
            {
                return RecipeName;
            }
        }

        public class PlcActionModel
        {
            public string Address { get; set; }
            public bool State { get; set; }
        }

        public class SensorConfigModel
        {
            public string Source { get; set; } = "DMM";
            public string RegisterAddress { get; set; }
            public string Mode { get; set; }
            public string MinValue { get; set; }
            public string MaxValue { get; set; }
            public bool AllowOverload { get; set; }
            public string Unit { get; set; }
        }

        public class SequenceStepModel
        {
            public int StepNo { get; set; }
            public string Type { get; set; } = "CONTROL";
            public string Description { get; set; }
            public int DurationMs { get; set; }
            public List<PlcActionModel> Actions { get; set; } = new List<PlcActionModel>();
            public SensorConfigModel SensorConfig { get; set; }
        }

        public class SequenceRecipeModel
        {
            public string RecipeId { get; set; }
            public string RecipeName { get; set; }
            public List<SequenceStepModel> Steps { get; set; } = new List<SequenceStepModel>();
        }

        private async Task LoadStepRecipesAsync()
        {
            if (cbStep == null) return;

            try
            {
                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromSeconds(10);
                    HttpResponseMessage response = await client.GetAsync($"{API_PLC_SEQUENCE_URL}/next-id");

                    if (response.IsSuccessStatusCode)
                    {
                        string json = await response.Content.ReadAsStringAsync();
                        using (JsonDocument doc = JsonDocument.Parse(json))
                        {
                            JsonElement root = doc.RootElement;
                            if (root.TryGetProperty("recipes", out JsonElement recipesArray) && recipesArray.ValueKind == JsonValueKind.Array)
                            {
                                cbStep.BeginUpdate();
                                cbStep.Items.Clear();

                                foreach (JsonElement r in recipesArray.EnumerateArray())
                                {
                                    string rId = r.GetProperty("RecipeId").GetString();
                                    string rName = r.GetProperty("RecipeName").GetString();

                                    cbStep.Items.Add(new RecipeComboItem
                                    {
                                        RecipeId = rId,
                                        RecipeName = rName
                                    });
                                }

                                cbStep.EndUpdate();

                                if (cbStep.Items.Count > 0)
                                {
                                    cbStep.SelectedIndex = 0;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                string detail = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                MessageBox.Show($"โหลดรายชื่อ Step จาก API ไม่สำเร็จ:\n{detail}", "API Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private async void btStepRefresh_Click(object sender, EventArgs e)
        {
            btStepRefresh.Enabled = false;
            try
            {
                await LoadStepRecipesAsync();
                MessageBox.Show("อัปเดตรายชื่อ Step สำเร็จ", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally
            {
                btStepRefresh.Enabled = true;
            }
        }

        // ปุ่ม Start บนหน้าจอ: ทดสอบ SN ใน txtBarcode ทันที (ไม่รอ M3031)
        private async void btPLCStart_Click(object sender, EventArgs e)
        {
            if (_isProcessingPart)
            {
                MessageBox.Show("ระบบกำลังตรวจ Routing / ทดสอบชิ้นงานอยู่", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // ปุ่ม Start นับ Delay ก่อนส่ง MES จากตอนกด
            _currentSnReceivedAt = DateTime.Now;
            try
            {
                await RunSequenceAsync(null);
            }
            finally
            {
                _currentSnReceivedAt = null;
            }
        }

        // sn = null → ใช้ค่าใน txtBarcode / waitForBarcode = true (Auto, M3031 มาก่อน Barcode) → ทดสอบก่อน แล้วรอ SN ก่อนส่ง MES
        // useMesQueue = true (Auto) → PASS / FAIL: M3030 (FAIL + Popup สั่งหลังกดยืนยัน) แล้วเข้าคิวส่ง MES ตาม Delay
        // ทุกทางที่จบด้วย Popup ไม่ผ่าน/ผิดพลาด สั่ง M3030 ดีดชิ้นงานออก ยกเว้นผู้ใช้กด Stop เอง
        private async Task RunSequenceAsync(string sn, bool waitForBarcode = false, bool useMesQueue = false)
        {
            if (isSequenceRunning)
            {
                MessageBox.Show("ระบบกำลังรัน Step อยู่แล้ว กรุณากด Stop ก่อนหากต้องการเริ่มใหม่", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!EnsureOperatorVerified()) return;

            if (tcpClient == null || !tcpClient.Connected || modbusMaster == null)
            {
                MessageBox.Show("กรุณาเชื่อมต่อ PLC ก่อนสั่งรัน Step", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (cbStep.SelectedItem == null || !(cbStep.SelectedItem is RecipeComboItem selectedRecipe))
            {
                UpdateSensorLabel("No Step", Color.Red);
                MessageBox.Show("กรุณาเลือก Step Sequence ที่ต้องการรันจาก ComboBox", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                await TriggerPlcM3030Async();
                return;
            }

            string currentSn = sn;
            if (waitForBarcode)
            {
                // SN ของชิ้นนี้ยังไม่มา → ล้างช่องไว้ ไม่ให้ค่าชิ้นก่อนหน้าค้างบนจอ
                SetBarcodeText("");
            }
            else if (currentSn == null)
            {
                currentSn = "";
                Control[] foundBarcode = this.Controls.Find("txtBarcode", true);
                if (foundBarcode.Length > 0 && foundBarcode[0] is TextBox txtBarcode)
                {
                    currentSn = txtBarcode.Text.Trim();
                }
            }

            if (string.Equals(currentSn, "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                UpdatePassFailLabel(false);
                UpdateSensorLabel("Barcode Error", Color.Red);

                await TriggerPlcM3030Async();
                return;
            }

            btPLCStart.Enabled = false;
            if (btPLCStop != null) btPLCStop.Enabled = true;

            if (dgvSensorResults != null)
            {
                dgvSensorResults.Rows.Clear();
            }

            Control[] foundLb = this.Controls.Find("lbPassFail", true);
            if (foundLb.Length > 0 && foundLb[0] is Label lbInit)
            {
                lbInit.Text = "TEST";
                lbInit.ForeColor = Color.White;
                lbInit.BackColor = ThemeWarning;
            }

            bool overallPass = true;
            bool hasResult = false;

            try
            {
                SequenceRecipeModel recipe = await FetchRecipeDetailAsync(selectedRecipe.RecipeId);
                if (recipe == null || recipe.Steps == null || recipe.Steps.Count == 0)
                {
                    MessageBox.Show($"ไม่พบข้อมูลขั้นตอนใน Recipe: {selectedRecipe.RecipeName}", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    await TriggerPlcM3030Async();
                    return;
                }

                ctsSequence = new CancellationTokenSource();
                isSequenceRunning = true;

                await Task.Run(async () =>
                {
                    foreach (var step in recipe.Steps)
                    {
                        if (ctsSequence.Token.IsCancellationRequested) break;

                        if (string.Equals(step.Type, "READ_SENSOR", StringComparison.OrdinalIgnoreCase))
                        {
                            bool stepPass = await ExecuteSensorStepAsync(step, ctsSequence.Token);
                            if (!stepPass) overallPass = false;
                        }
                        else
                        {
                            foreach (var action in step.Actions)
                            {
                                if (TryParseDeltaAddress(action.Address, out ushort modbusAddress, out string detectedType))
                                {
                                    await modbusLock.WaitAsync(ctsSequence.Token);
                                    try
                                    {
                                        if (detectedType == "COIL")
                                        {
                                            await modbusMaster.WriteSingleCoilAsync(currentSlaveId, modbusAddress, action.State);
                                        }
                                        else if (detectedType == "REGISTER")
                                        {
                                            await modbusMaster.WriteSingleRegisterAsync(currentSlaveId, modbusAddress, (ushort)(action.State ? 1 : 0));
                                        }
                                    }
                                    finally
                                    {
                                        modbusLock.Release();
                                    }
                                }
                            }
                        }

                        if (step.DurationMs > 0)
                        {
                            await Task.Delay(step.DurationMs, ctsSequence.Token);
                        }
                    }
                }, ctsSequence.Token);

                if (!ctsSequence.Token.IsCancellationRequested)
                {
                    bool hasValidSn = true;
                    if (waitForBarcode)
                    {
                        // ทดสอบเสร็จแล้ว → รอ SN จาก Keyence ก่อนส่ง MES (กด Stop ระหว่างรอ → เข้า catch OperationCanceledException)
                        currentSn = await WaitForPartBarcodeAsync(ctsSequence.Token);

                        if (currentSn == null)
                        {
                            // Barcode ไม่มาภายในเวลา → FAIL ไม่ส่ง MES
                            hasValidSn = false;
                            currentSn = "";
                            UpdateSensorLabel("No Barcode", Color.Red);
                        }
                        else if (string.Equals(currentSn, "ERROR", StringComparison.OrdinalIgnoreCase))
                        {
                            // Keyence อ่านไม่ออก → FAIL ไม่ส่ง MES
                            hasValidSn = false;
                            UpdateSensorLabel("Barcode Error", Color.Red);
                        }
                    }

                    // ไม่มี SN ที่ใช้ได้ → บันทึก Log ผลวัดไว้ แล้ว FAIL + M3030 โดยไม่ส่ง MES
                    if (!hasValidSn) overallPass = false;

                    string jsonPayload = BuildUpdateRouteJson(currentSn, overallPass);

                    try
                    {
                        using (JsonDocument doc = JsonDocument.Parse(jsonPayload))
                        {
                            if (doc.RootElement.TryGetProperty("testData", out JsonElement testDataElem))
                            {
                                SaveTestDataLog(testDataElem.GetString());
                            }
                        }
                    }
                    catch { }

                    UpdatePassFailLabel(overallPass);
                    hasResult = true;
                    ReportRemoteTestRun(currentSn, overallPass); // ส่งผลขึ้น Dashboard (เก็บใน outbox ก่อน ไม่รอ server)

                    if (!hasValidSn)
                    {
                        await TriggerPlcM3030Async();
                        return;
                    }

                    string mesMode = cbMES.SelectedItem?.ToString() ?? "MES";
                    bool isMesMode = string.Equals(mesMode, "MES", StringComparison.OrdinalIgnoreCase);

                    string popupMode = "Popup";
                    Control[] foundPopup = this.Controls.Find("cbPopup", true);
                    if (foundPopup.Length > 0 && foundPopup[0] is ComboBox cbPopupControl)
                    {
                        popupMode = cbPopupControl.SelectedItem?.ToString() ?? "Popup";
                    }
                    bool hasPopup = string.Equals(popupMode, "Popup", StringComparison.OrdinalIgnoreCase);

                    if (useMesQueue)
                    {
                        if (overallPass)
                        {
                            // ได้ QR + PASS → ปล่อยชิ้นงานทันที ส่ง MES ทีหลังตาม Delay (ชิ้นถัดไปเข้ามาทดสอบได้เลย)
                            await TriggerPlcM3030Async();
                            if (isMesMode) EnqueueMesSend(currentSn, true, jsonPayload, _currentSnReceivedAt);
                        }
                        else
                        {
                            // FAIL: ส่ง MES ตาม cbPopup เหมือนเดิม แล้วสั่ง M3030 ดีดชิ้นงานออกให้ทดสอบชิ้นถัดไปได้
                            // Popup → สั่งหลังกดยืนยัน (OK / Cancel) / No Popup → สั่งทันที
                            bool enqueueFail = isMesMode;
                            if (hasPopup)
                            {
                                string confirmMsg = isMesMode
                                    ? $"ผลการทดสอบ: FAIL (ชิ้นงานไม่ผ่านเกณฑ์)\nSN: {currentSn}\n\nต้องการส่งผล FAIL ไปยังระบบ MES หรือไม่?\n(กด OK เพื่อส่งผล FAIL / กด Cancel เพื่อไม่ส่ง — ทั้งสองกรณีจะปล่อยชิ้นงานออก)"
                                    : $"ผลการทดสอบ: FAIL (ชิ้นงานไม่ผ่านเกณฑ์)\nSN: {currentSn}\n\nโหมด No MES: กด OK หรือ Cancel เพื่อยืนยันรับทราบและปล่อยงาน";

                                DialogResult confirm = MessageBox.Show(
                                    confirmMsg,
                                    "Test Result: FAIL",
                                    MessageBoxButtons.OKCancel,
                                    MessageBoxIcon.Warning);

                                enqueueFail = isMesMode && confirm == DialogResult.OK;
                            }

                            await TriggerPlcM3030Async();
                            if (enqueueFail) EnqueueMesSend(currentSn, false, jsonPayload, _currentSnReceivedAt);
                        }
                    }
                    else if (overallPass)
                    {
                        if (isMesMode)
                        {
                            await WaitMesDelayAsync(ctsSequence.Token);
                            await SendRoutingUpdateWithRetryAsync(jsonPayload, overallPass);
                        }

                        await TriggerPlcM3030Async();
                    }
                    else
                    {
                        if (!hasPopup)
                        {
                            if (isMesMode)
                            {
                                await WaitMesDelayAsync(ctsSequence.Token);
                                await SendRoutingUpdateWithRetryAsync(jsonPayload, overallPass);
                            }

                            await TriggerPlcM3030Async();
                        }
                        else
                        {
                            string confirmMsg = isMesMode
                                ? $"ผลการทดสอบ: FAIL (ชิ้นงานไม่ผ่านเกณฑ์)\nSN: {currentSn}\n\nต้องการส่งผล FAIL ไปยังระบบ MES หรือไม่?\n(กด OK เพื่อส่งผล FAIL / กด Cancel เพื่อไม่ส่ง — ทั้งสองกรณีจะปล่อยชิ้นงานออก)"
                                : $"ผลการทดสอบ: FAIL (ชิ้นงานไม่ผ่านเกณฑ์)\nSN: {currentSn}\n\nโหมด No MES: กด OK หรือ Cancel เพื่อยืนยันรับทราบและปล่อยงาน";

                            DialogResult confirm = MessageBox.Show(
                                confirmMsg,
                                "Test Result: FAIL",
                                MessageBoxButtons.OKCancel,
                                MessageBoxIcon.Warning);

                            if (confirm == DialogResult.OK && isMesMode)
                            {
                                await WaitMesDelayAsync(ctsSequence.Token);
                                await SendRoutingUpdateWithRetryAsync(jsonPayload, overallPass);
                            }

                            await TriggerPlcM3030Async();
                        }
                    }
                }
            }
            // OperationCanceledException ครอบทั้ง Task.Delay และ SemaphoreSlim.WaitAsync ที่ถูกยกเลิก
            catch (OperationCanceledException)
            {
                MessageBox.Show("สั่งหยุดการทำงานของ Sequence เรียบร้อยแล้ว", "Stop", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"เกิดข้อผิดพลาดขณะรัน Step:\n{ex.Message}", "Execution Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                await TriggerPlcM3030Async();
            }
            finally
            {
                // ไม่ได้ผล PASS/FAIL (Recipe ว่าง / กด Stop / Error) → ไม่ให้ป้ายค้างที่ "TEST"
                if (!hasResult) SetPassFailReady();

                isSequenceRunning = false;
                btPLCStart.Enabled = true;
                if (ctsSequence != null)
                {
                    ctsSequence.Dispose();
                    ctsSequence = null;
                }
            }
        }

        private void btPLCStop_Click(object sender, EventArgs e)
        {
            if (isSequenceRunning && ctsSequence != null)
            {
                ctsSequence.Cancel();
            }
        }

        private async Task<SequenceRecipeModel> FetchRecipeDetailAsync(string recipeId)
        {
            using (HttpClient client = new HttpClient())
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                HttpResponseMessage response = await client.GetAsync($"{API_PLC_SEQUENCE_URL}/get?recipeId={recipeId}");

                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync();
                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    return JsonSerializer.Deserialize<SequenceRecipeModel>(json, options);
                }
            }
            return null;
        }

        private async Task<bool> ExecuteSensorStepAsync(SequenceStepModel step, CancellationToken token)
        {
            var cfg = step.SensorConfig;
            if (cfg == null) return true;

            DateTime startTime = DateTime.Now;
            string startStr = startTime.ToString("HH:mm:ss.ff");

            string stepTitle = !string.IsNullOrWhiteSpace(step.Description)
                ? step.Description.Trim()
                : $"Step #{step.StepNo}";

            string measuredStr = "";
            bool isPass = false;
            string specStr = BuildSpecString(cfg);

            bool isPlcRegister = string.Equals(cfg.Source, "PLC_REGISTER", StringComparison.OrdinalIgnoreCase);

            if (!isPlcRegister)
            {
                // ตรวจสอบสถานะการเชื่อมต่อ หากหลุดให้เปิดใหม่ทันที
                if (winUsbHandle == IntPtr.Zero && !EnsureDmmConnected())
                {
                    string endStr = DateTime.Now.ToString("HH:mm:ss.ff");
                    UpdateSensorLabel("Error", Color.Red);
                    AddResultToTable(stepTitle, specStr, "Disconn", false, startStr, endStr);
                    return false;
                }

                await dmmLock.WaitAsync(token);
                try
                {
                    // ล้าง Endpoint และบังคับให้อยู่ใน Remote Mode ผ่าน USB
                    WinUsb_AbortPipe(winUsbHandle, inPipeId);
                    WinUsb_AbortPipe(winUsbHandle, outPipeId);
                    SendRemoteModeCommand();
                    SendUsbTmcCommand("*CLS\n");

                    string scpiMode = GetScpiCommandByMode(cfg.Mode);
                    SendUsbTmcCommand($"{scpiMode}\n");
                    Thread.Sleep(60);

                    SendUsbTmcCommand("TRIG:SOUR IMM\n");
                    SendUsbTmcCommand("TRIG:COUN 1\n");
                    SendUsbTmcCommand("SAMP:COUN 1\n");
                    Thread.Sleep(60);

                    SendUsbTmcCommand("READ?\n");
                    await Task.Delay(150, token);

                    string raw = ReadUsbTmcResponse();

                    // กรณีค้างจากการ Idle นาน: ทดลอง Reconnect ทันที 1 ครั้งแบบโปร่งใส
                    if (string.IsNullOrEmpty(raw))
                    {
                        CloseUsbHandles();
                        if (EnsureDmmConnected())
                        {
                            SendRemoteModeCommand();
                            SendUsbTmcCommand($"{scpiMode}\n");
                            Thread.Sleep(60);
                            SendUsbTmcCommand("READ?\n");
                            await Task.Delay(150, token);
                            raw = ReadUsbTmcResponse();
                        }
                    }

                    if (!string.IsNullOrEmpty(raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedVal))
                    {
                        string unit = (cfg.Unit ?? "").Replace("Ω", "").Trim();
                        bool isOverload = (parsedVal > 1e30 || parsedVal < -1e30);

                        if (isOverload)
                        {
                            measuredStr = string.IsNullOrEmpty(unit) ? "OL" : $"OL {unit}".Trim();
                            isPass = cfg.AllowOverload;
                        }
                        else
                        {
                            measuredStr = string.IsNullOrEmpty(unit) ? $"{parsedVal:F4}" : $"{parsedVal:F4} {unit}".Trim();
                            isPass = CheckPassCriteria(parsedVal, cfg.MinValue, cfg.MaxValue, cfg.AllowOverload);
                        }
                    }
                    else
                    {
                        measuredStr = string.IsNullOrEmpty(raw) ? "Error" : raw;
                        isPass = false;
                    }
                }
                catch (Exception)
                {
                    measuredStr = "Error";
                    isPass = false;
                }
                finally
                {
                    dmmLock.Release();
                }
            }
            else
            {
                string regAddr = cfg.RegisterAddress ?? "D100";
                if (TryParseDeltaAddress(regAddr, out ushort modbusAddr, out _))
                {
                    await modbusLock.WaitAsync(token);
                    try
                    {
                        ushort[] regs = await modbusMaster.ReadHoldingRegistersAsync(currentSlaveId, modbusAddr, 1);
                        double val = regs != null && regs.Length > 0 ? regs[0] : 0;

                        measuredStr = $"{val}";
                        isPass = CheckPassCriteria(val, cfg.MinValue, cfg.MaxValue, false);
                    }
                    finally
                    {
                        modbusLock.Release();
                    }
                }
            }

            string endStrComplete = DateTime.Now.ToString("HH:mm:ss.ff");

            UpdateSensorLabel(measuredStr, isPass ? Color.LimeGreen : Color.Red);
            AddResultToTable(stepTitle, specStr, measuredStr, isPass, startStr, endStrComplete);
            return isPass;
        }

        private bool CheckPassCriteria(double val, string minStr, string maxStr, bool allowOverload)
        {
            double min = 0;
            double max = 0;

            bool hasMin = !string.IsNullOrEmpty(minStr) &&
                          double.TryParse(minStr, NumberStyles.Float, CultureInfo.InvariantCulture, out min);

            bool hasMax = !string.IsNullOrEmpty(maxStr) &&
                          double.TryParse(maxStr, NumberStyles.Float, CultureInfo.InvariantCulture, out max);

            if (allowOverload && !hasMin && !hasMax)
            {
                return false;
            }

            if (hasMin && val < min) return false;
            if (hasMax && val > max) return false;

            return true;
        }

        private string BuildSpecString(SensorConfigModel cfg)
        {
            List<string> parts = new List<string>();
            string unit = (cfg.Unit ?? "").Replace("Ω", "").Trim();

            if (!string.IsNullOrEmpty(cfg.MinValue)) parts.Add($">={cfg.MinValue}");
            if (!string.IsNullOrEmpty(cfg.MaxValue)) parts.Add($"<={cfg.MaxValue}");
            if (cfg.AllowOverload) parts.Add("Allow OL");

            if (parts.Count == 0) return "No Limit";
            return $"{string.Join(" & ", parts)} {unit}".Trim();
        }

        private void AddResultToTable(object stepIdentifier, string spec, string measured, bool isOk, string startTime, string endTime)
        {
            if (dgvSensorResults == null) return;

            if (this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    int rowIndex = dgvSensorResults.Rows.Add(
                        stepIdentifier,
                        spec,
                        measured,
                        isOk ? "OK" : "NG",
                        startTime,
                        endTime
                    );

                    DataGridViewRow row = dgvSensorResults.Rows[rowIndex];

                    if (dgvSensorResults.Columns.Contains("colResult"))
                    {
                        var statusCell = row.Cells["colResult"];
                        statusCell.Style.Font = new Font(dgvSensorResults.Font, FontStyle.Bold);

                        if (isOk)
                        {
                            statusCell.Style.ForeColor = Color.Green;
                            row.DefaultCellStyle.BackColor = Color.FromArgb(240, 255, 240);
                        }
                        else
                        {
                            statusCell.Style.ForeColor = Color.Red;
                            row.DefaultCellStyle.BackColor = Color.FromArgb(255, 240, 240);
                        }
                    }

                    dgvSensorResults.FirstDisplayedScrollingRowIndex = rowIndex;
                }));
            }
        }

        private string GetScpiCommandByMode(string mode)
        {
            switch (mode?.ToUpper()?.Trim())
            {
                case "FRES": return "CONF:FRES";
                case "VOLT:DC": return "CONF:VOLT:DC";
                case "VOLT:AC": return "CONF:VOLT:AC";
                case "CURR:DC": return "CONF:CURR:DC";
                case "CURR:AC": return "CONF:CURR:AC";
                case "TEMP": return "CONF:TEMP";
                case "RES":
                default:
                    return "CONF:RES";
            }
        }

        private void UpdateSensorLabel(string text, Color color)
        {
            if (this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    Control[] found = this.Controls.Find("lbSensorValue", true);
                    if (found.Length > 0 && found[0] is Label lb)
                    {
                        lb.Text = text;
                        lb.ForeColor = color;
                    }
                }));
            }
        }

        #endregion

        #region USBTMC / WinUSB Communication (Picotest M352xA)

        private void StartDmmRealtimeMonitor()
        {
            if (isDmmMonitoring) return;

            ctsDmmMonitor = new CancellationTokenSource();
            isDmmMonitoring = true;

            Task.Run(() => DmmConnectionMonitorLoopAsync(ctsDmmMonitor.Token));
        }

        private void StopDmmRealtimeMonitor()
        {
            isDmmMonitoring = false;
            if (ctsDmmMonitor != null)
            {
                ctsDmmMonitor.Cancel();
                ctsDmmMonitor.Dispose();
                ctsDmmMonitor = null;
            }
        }

        // ตรวจสถานะทุก 2 วินาที: อุปกรณ์หาย = ปิด Handle (ไฟแดง), เสียบกลับมา = ต่อใหม่แบบเงียบ (ไม่มี Popup)
        private async Task DmmConnectionMonitorLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!isSequenceRunning)
                    {
                        List<UsbDeviceItem> devices = EnumerateUsbDevices();

                        string path = selectedDmmDevicePath;
                        if (string.IsNullOrEmpty(path))
                        {
                            // ยังไม่เคยเลือกอุปกรณ์ — ใช้ Picotest ตัวแรกที่เจอเป็นค่า Default
                            UsbDeviceItem dmm = devices.Find(d => d.Vid == TARGET_VID && d.Pid == TARGET_PID);
                            if (dmm != null)
                            {
                                path = dmm.DevicePath;
                                selectedDmmDevicePath = path;
                            }
                        }

                        bool isDevicePlugged = !string.IsNullOrEmpty(path) &&
                            devices.Exists(d => string.Equals(d.DevicePath, path, StringComparison.OrdinalIgnoreCase));

                        if (!isDevicePlugged)
                        {
                            if (winUsbHandle != IntPtr.Zero)
                            {
                                CloseUsbHandles();
                            }
                        }
                        else if (winUsbHandle == IntPtr.Zero && isDmmConnectWanted)
                        {
                            EnsureDmmConnected();
                        }
                    }

                    await Task.Delay(2000, token);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(2000, token); }
                    catch (TaskCanceledException) { break; }
                }
            }
        }

        private void UpdateDmmStatusIndicator(bool isConnected)
        {
            if (this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    Control[] found = this.Controls.Find("pnThermistorConnection", true);
                    if (found.Length > 0 && found[0] is Panel pn)
                    {
                        pn.BackColor = isConnected ? Color.LimeGreen : Color.Crimson;
                    }

                    // Monitor ต่อให้เอง (เช่นเสียบกลับมา / Default Picotest) — ให้ Dropdown แสดงอุปกรณ์ที่ใช้อยู่
                    if (isConnected && !(cbThermistorUsb.SelectedItem is UsbDeviceItem item &&
                        string.Equals(item.DevicePath, selectedDmmDevicePath, StringComparison.OrdinalIgnoreCase)))
                    {
                        RefreshThermistorUsbList(selectedDmmDevicePath);
                    }

                    UpdateThermistorUi(isConnected);
                }));
            }
        }

        private bool EnsureDmmConnected()
        {
            lock (dmmConnectSync)
            {
                return EnsureDmmConnectedCore();
            }
        }

        private bool EnsureDmmConnectedCore()
        {
            if (winUsbHandle != IntPtr.Zero)
            {
                UpdateDmmStatusIndicator(true);
                return true;
            }

            try
            {
                string devicePath = selectedDmmDevicePath;
                if (!isDmmConnectWanted || string.IsNullOrEmpty(devicePath))
                {
                    UpdateDmmStatusIndicator(false);
                    return false;
                }

                if (!OpenWinUsbDevice(devicePath))
                {
                    UpdateDmmStatusIndicator(false);
                    return false;
                }

                DetectPipes();

                // Pipe Timeout: ขาออก 1.5 วินาที / ขาเข้า 3 วินาที (DMM 6½ หลัก NPLC 10 + Auto Range วัดนานกว่า 1.5 วินาทีได้)
                SetPipeTimeout(inPipeId, 3000);
                SetPipeTimeout(outPipeId, 1500);

                // ส่ง Zero-Length Packet ปิดท้ายเมื่อข้อมูลพอดี Max Packet Size (SHORT_PACKET_TERMINATE = 0x01)
                byte shortPacketTerminate = 1;
                WinUsb_SetPipePolicy(winUsbHandle, outPipeId, 0x01, 1, ref shortPacketTerminate);

                // สั่งล้าง Stall อัตโนมัติ (AUTO_CLEAR_STALL = 0x02)
                uint autoClear = 1;
                WinUsb_SetPipePolicy(winUsbHandle, inPipeId, 0x02, 4, ref autoClear);
                WinUsb_SetPipePolicy(winUsbHandle, outPipeId, 0x02, 4, ref autoClear);

                // ปิด Auto Suspend ระดับ WinUSB Driver ป้องกันระบบตัดไฟเมื่อไม่ได้ใช้งานนาน
                byte disableSuspend = 0;
                WinUsb_SetPowerPolicy(winUsbHandle, AUTO_SUSPEND, 1, ref disableSuspend);

                // ถามรุ่นเครื่องก่อน เพื่อเลือกชุดคำสั่ง (Picotest / Chroma)
                SendUsbTmcCommand("*IDN?\n");
                dmmIdn = ReadUsbTmcResponse();
                dmmUsesSystRemote = dmmIdn.IndexOf("CHROMA", StringComparison.OrdinalIgnoreCase) < 0;
                if (!dmmUsesSystRemote) SendUsb488RemoteEnable();

                // ส่งคำสั่งล็อกให้อยู่ในโหมด USB Remote ตลอดไป
                SendRemoteModeCommand();
                SendUsbTmcCommand("*CLS\n");

                UpdateDmmStatusIndicator(true);
                return true;
            }
            catch
            {
                CloseUsbHandles();
                UpdateDmmStatusIndicator(false);
                return false;
            }
        }

        private void SendUsbTmcCommand(string scpiCommand)
        {
            if (winUsbHandle == IntPtr.Zero) return;

            byte[] cmdBytes = Encoding.ASCII.GetBytes(scpiCommand);
            int transferSize = cmdBytes.Length;
            int padding = (4 - (transferSize % 4)) % 4;
            int totalPacketSize = 12 + transferSize + padding;

            byte[] packet = new byte[totalPacketSize];
            packet[0] = 1;
            packet[1] = usbTmcBTag;
            packet[2] = (byte)~usbTmcBTag;
            packet[3] = 0;
            packet[4] = (byte)(transferSize & 0xFF);
            packet[5] = (byte)((transferSize >> 8) & 0xFF);
            packet[6] = (byte)((transferSize >> 16) & 0xFF);
            packet[7] = (byte)((transferSize >> 24) & 0xFF);
            packet[8] = 1;
            packet[9] = 0;
            packet[10] = 0;
            packet[11] = 0;

            Array.Copy(cmdBytes, 0, packet, 12, transferSize);

            usbTmcBTag++;
            if (usbTmcBTag == 0) usbTmcBTag = 1;

            uint bytesWritten = 0;
            bool success = WinUsb_WritePipe(winUsbHandle, outPipeId, packet, (uint)packet.Length, ref bytesWritten, IntPtr.Zero);
            if (!success)
            {
                byte altPipe = (outPipeId == 0x02) ? (byte)0x01 : (byte)0x02;
                if (WinUsb_WritePipe(winUsbHandle, altPipe, packet, (uint)packet.Length, ref bytesWritten, IntPtr.Zero))
                {
                    outPipeId = altPipe;
                }
            }
        }

        private string ReadUsbTmcResponse()
        {
            if (winUsbHandle == IntPtr.Zero) return string.Empty;

            byte[] reqPacket = new byte[12];
            reqPacket[0] = 2;
            reqPacket[1] = usbTmcBTag;
            reqPacket[2] = (byte)~usbTmcBTag;
            reqPacket[3] = 0;
            reqPacket[4] = 0x00;
            reqPacket[5] = 0x04;
            reqPacket[6] = 0x00;
            reqPacket[7] = 0x00;
            reqPacket[8] = 0;
            reqPacket[9] = 0;
            reqPacket[10] = 0;
            reqPacket[11] = 0;

            usbTmcBTag++;
            if (usbTmcBTag == 0) usbTmcBTag = 1;

            uint bytesWritten = 0;
            if (!WinUsb_WritePipe(winUsbHandle, outPipeId, reqPacket, 12, ref bytesWritten, IntPtr.Zero))
                return string.Empty;

            byte[] readBuffer = new byte[2048];
            uint bytesRead = 0;
            if (WinUsb_ReadPipe(winUsbHandle, inPipeId, readBuffer, (uint)readBuffer.Length, ref bytesRead, IntPtr.Zero))
            {
                if (bytesRead >= 12 && readBuffer[0] == 2)
                {
                    int dataSize = BitConverter.ToInt32(readBuffer, 4);
                    int actualSize = Math.Min(dataSize, (int)bytesRead - 12);
                    if (actualSize > 0)
                    {
                        return Encoding.ASCII.GetString(readBuffer, 12, actualSize).Trim();
                    }
                }
                else if (bytesRead > 0)
                {
                    return Encoding.ASCII.GetString(readBuffer, 0, (int)bytesRead).Trim();
                }
            }

            return string.Empty;
        }

        private void DetectPipes()
        {
            inPipeId = 0x81;
            outPipeId = 0x02;
            usbInterfaceNumber = 0;
            isUsb488Interface = false;

            try
            {
                USB_INTERFACE_DESCRIPTOR ifDesc = new USB_INTERFACE_DESCRIPTOR();
                if (WinUsb_QueryInterfaceSettings(winUsbHandle, 0, ref ifDesc))
                {
                    usbInterfaceNumber = ifDesc.bInterfaceNumber;
                    // USBTMC = Class 0xFE / SubClass 0x03, Protocol 0x01 = USB488 (เช่น Chroma 12061)
                    isUsb488Interface = ifDesc.bInterfaceClass == 0xFE && ifDesc.bInterfaceSubClass == 0x03 && ifDesc.bInterfaceProtocol == 0x01;

                    bool foundIn = false, foundOut = false;
                    for (byte i = 0; i < ifDesc.bNumEndpoints; i++)
                    {
                        WINUSB_PIPE_INFORMATION pipeInfo = new WINUSB_PIPE_INFORMATION();
                        if (WinUsb_QueryPipe(winUsbHandle, 0, i, ref pipeInfo))
                        {
                            // ใช้เฉพาะ Bulk — USB488 มี Interrupt-IN เพิ่มมา ห้ามใช้อ่านคำตอบ SCPI
                            if (pipeInfo.PipeType != USBD_PIPE_TYPE_BULK) continue;

                            if ((pipeInfo.PipeId & 0x80) != 0)
                            {
                                if (!foundIn) { inPipeId = pipeInfo.PipeId; foundIn = true; }
                            }
                            else
                            {
                                if (!foundOut) { outPipeId = pipeInfo.PipeId; foundOut = true; }
                            }
                        }
                    }
                }
            }
            catch
            {
                inPipeId = 0x81;
                outPipeId = 0x02;
            }
        }

        // USB488 REN_CONTROL (bRequest 160): เปิด Remote Enable แบบเดียวกับที่ VISA ทำ — เครื่องที่ไม่รองรับจะ Stall แล้วข้ามไป
        private void SendUsb488RemoteEnable()
        {
            if (!isUsb488Interface) return;

            try
            {
                WINUSB_SETUP_PACKET setup = new WINUSB_SETUP_PACKET
                {
                    RequestType = 0xA1,
                    Request = 160,
                    Value = 1,
                    Index = usbInterfaceNumber,
                    Length = 1
                };
                byte[] status = new byte[1];
                uint transferred = 0;
                WinUsb_ControlTransfer(winUsbHandle, setup, status, 1, ref transferred, IntPtr.Zero);
            }
            catch { }
        }

        // Picotest ใช้ SYST:REM มาตลอด / Chroma 12061 (SCPI แบบ 34401) ไม่มีคำสั่งนี้ทาง USB จะขึ้น Error
        private void SendRemoteModeCommand()
        {
            if (dmmUsesSystRemote) SendUsbTmcCommand("SYST:REM\n");
        }

        private void SetPipeTimeout(byte pipeId, uint timeoutMs)
        {
            try
            {
                WinUsb_SetPipePolicy(winUsbHandle, pipeId, PIPE_TRANSFER_TIMEOUT, 4, ref timeoutMs);
            }
            catch { }
        }

        private void CloseUsbHandles()
        {
            lock (dmmConnectSync)
            {
                if (winUsbHandle != IntPtr.Zero)
                {
                    WinUsb_Free(winUsbHandle);
                    winUsbHandle = IntPtr.Zero;
                }

                if (usbDeviceHandle != null && !usbDeviceHandle.IsInvalid)
                {
                    usbDeviceHandle.Close();
                    usbDeviceHandle.Dispose();
                    usbDeviceHandle = null;
                }
            }

            UpdateDmmStatusIndicator(false);
        }

        private bool OpenWinUsbDevice(string devicePath)
        {
            CloseUsbHandles();

            usbDeviceHandle = CreateFile(
                devicePath,
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED,
                IntPtr.Zero);

            if (usbDeviceHandle.IsInvalid) return false;

            bool initOk = WinUsb_Initialize(usbDeviceHandle, ref winUsbHandle);
            if (!initOk)
            {
                usbDeviceHandle.Close();
                usbDeviceHandle = null;
                return false;
            }

            return true;
        }

        // อุปกรณ์ USB 1 ตัวใน Dropdown cbThermistorUsb
        private class UsbDeviceItem
        {
            public string DevicePath { get; set; }
            public string Description { get; set; }
            public ushort Vid { get; set; }
            public ushort Pid { get; set; }

            public override string ToString() => $"{Description} (VID_{Vid:X4} PID_{Pid:X4})";
        }

        private static readonly Regex UsbVidPidRegex = new Regex(@"vid_([0-9a-f]{4})&pid_([0-9a-f]{4})", RegexOptions.IgnoreCase);

        // รายชื่ออุปกรณ์ USB ที่เสียบอยู่ทั้งหมด (ตาม Interface GUID ใน TARGET_DEVICE_GUIDS)
        // อุปกรณ์เดียวกันที่โผล่หลาย GUID จะเก็บ Path แรกที่เจอ (ลำดับ GUID เดียวกับที่ใช้เปิดเชื่อมต่อเดิม)
        private List<UsbDeviceItem> EnumerateUsbDevices()
        {
            var devices = new List<UsbDeviceItem>();
            var seenInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Guid guid in TARGET_DEVICE_GUIDS)
            {
                Guid currentGuid = guid;
                IntPtr hDevInfo = SetupDiGetClassDevs(ref currentGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
                if (hDevInfo.ToInt64() == -1) continue;

                try
                {
                    SP_DEVICE_INTERFACE_DATA ifData = new SP_DEVICE_INTERFACE_DATA();
                    ifData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));

                    for (uint index = 0; SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref currentGuid, index, ref ifData); index++)
                    {
                        SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, IntPtr.Zero, 0, out uint requiredSize, IntPtr.Zero);
                        if (requiredSize == 0) continue;

                        IntPtr detailBuffer = Marshal.AllocHGlobal((int)requiredSize);
                        try
                        {
                            int cbSizeValue = (IntPtr.Size == 8) ? 8 : (4 + Marshal.SystemDefaultCharSize);
                            Marshal.WriteInt32(detailBuffer, 0, cbSizeValue);

                            SP_DEVINFO_DATA devInfo = new SP_DEVINFO_DATA();
                            devInfo.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));

                            if (SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, detailBuffer, requiredSize, out _, ref devInfo))
                            {
                                IntPtr pDevicePath = new IntPtr(detailBuffer.ToInt64() + 4);
                                string path = Marshal.PtrToStringAuto(pDevicePath);
                                if (string.IsNullOrEmpty(path)) continue;

                                Match m = UsbVidPidRegex.Match(path);
                                if (!m.Success) continue;

                                // \\?\usb#vid_xxxx&pid_xxxx#serial#{guid} -> ตัด #{guid} ออกเพื่อใช้ระบุตัวอุปกรณ์
                                int guidStart = path.LastIndexOf("#{", StringComparison.Ordinal);
                                string instanceKey = guidStart > 0 ? path.Substring(0, guidStart) : path;
                                if (!seenInstances.Add(instanceKey)) continue;

                                string description = GetDeviceRegistryString(hDevInfo, ref devInfo, SPDRP_FRIENDLYNAME);
                                if (string.IsNullOrEmpty(description)) description = GetDeviceRegistryString(hDevInfo, ref devInfo, SPDRP_DEVICEDESC);
                                if (string.IsNullOrEmpty(description)) description = "USB Device";

                                devices.Add(new UsbDeviceItem
                                {
                                    DevicePath = path,
                                    Description = description,
                                    Vid = ushort.Parse(m.Groups[1].Value, NumberStyles.HexNumber),
                                    Pid = ushort.Parse(m.Groups[2].Value, NumberStyles.HexNumber)
                                });
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(detailBuffer);
                        }
                    }
                }
                finally
                {
                    SetupDiDestroyDeviceInfoList(hDevInfo);
                }
            }

            return devices;
        }

        private static string GetDeviceRegistryString(IntPtr hDevInfo, ref SP_DEVINFO_DATA devInfo, uint property)
        {
            byte[] buffer = new byte[1024];
            if (!SetupDiGetDeviceRegistryProperty(hDevInfo, ref devInfo, property, out _, buffer, (uint)buffer.Length, out uint requiredSize))
                return null;

            int length = (int)Math.Min(requiredSize, (uint)buffer.Length);
            return Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0').Trim();
        }

        #region Thermistor USB Device Selection (cbThermistorUsb)

        // เติมรายชื่ออุปกรณ์ USB ลง Dropdown แล้วเลือกตัวที่ตรงกับ preferredPath (ถ้าไม่มีจะเลือก Picotest ตัวแรก)
        private void RefreshThermistorUsbList(string preferredPath)
        {
            List<UsbDeviceItem> devices = EnumerateUsbDevices();

            cbThermistorUsb.BeginUpdate();
            cbThermistorUsb.Items.Clear();
            foreach (UsbDeviceItem d in devices) cbThermistorUsb.Items.Add(d);
            cbThermistorUsb.EndUpdate();

            int selectIndex = -1;
            if (!string.IsNullOrEmpty(preferredPath))
            {
                selectIndex = devices.FindIndex(d => string.Equals(d.DevicePath, preferredPath, StringComparison.OrdinalIgnoreCase));
            }
            if (selectIndex < 0)
            {
                selectIndex = devices.FindIndex(d => d.Vid == TARGET_VID && d.Pid == TARGET_PID);
            }
            if (selectIndex < 0 && devices.Count > 0) selectIndex = 0;

            cbThermistorUsb.SelectedIndex = selectIndex;
        }

        private void LoadThermistorSettings()
        {
            try
            {
                if (File.Exists(thermistorConfigFilePath))
                {
                    string savedPath = File.ReadAllText(thermistorConfigFilePath).Trim();
                    if (!string.IsNullOrEmpty(savedPath)) selectedDmmDevicePath = savedPath;
                }
            }
            catch { }

            RefreshThermistorUsbList(selectedDmmDevicePath);
        }

        private void SaveThermistorSettings()
        {
            string path = selectedDmmDevicePath;
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                File.WriteAllText(thermistorConfigFilePath, path);
            }
            catch { }
        }

        private void btRefreshThermistorUsb_Click(object sender, EventArgs e)
        {
            RefreshThermistorUsbList(selectedDmmDevicePath);
        }

        private void btConnectThermistor_Click(object sender, EventArgs e)
        {
            if (winUsbHandle != IntPtr.Zero)
            {
                if (isSequenceRunning)
                {
                    MessageBox.Show("กรุณากด Stop ก่อนตัดการเชื่อมต่อ Thermistor", "Thermistor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                isDmmConnectWanted = false;
                CloseUsbHandles();
                return;
            }

            if (!(cbThermistorUsb.SelectedItem is UsbDeviceItem item))
            {
                MessageBox.Show("ไม่พบอุปกรณ์ USB ที่เลือก กรุณากด Refresh แล้วเลือกอุปกรณ์ของ Thermistor", "Thermistor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            selectedDmmDevicePath = item.DevicePath;
            isDmmConnectWanted = true;

            if (EnsureDmmConnected())
            {
                SaveThermistorSettings();
            }
            else
            {
                MessageBox.Show($"เชื่อมต่อ {item} ไม่สำเร็จ\nอุปกรณ์อาจไม่ใช่ DMM (WinUSB) หรือถูกโปรแกรมอื่นใช้งานอยู่", "Thermistor", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ทดสอบวัด 1 ครั้งด้วยค่าที่ตั้งไว้บนเครื่อง — ใช้เช็คที่หน้างานว่าสั่ง DMM ได้จริง
        private async void btTestThermistor_Click(object sender, EventArgs e)
        {
            if (winUsbHandle == IntPtr.Zero)
            {
                lbThermistorInfo.Text = "ยังไม่ได้เชื่อมต่อ Thermistor";
                return;
            }
            if (isSequenceRunning)
            {
                MessageBox.Show("กรุณากด Stop ก่อนทดสอบ Thermistor", "Thermistor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            btTestThermistor.Enabled = false;
            lbThermistorInfo.Text = "กำลังทดสอบ READ? ...";

            string raw;
            await dmmLock.WaitAsync();
            try
            {
                raw = await Task.Run(() =>
                {
                    SendRemoteModeCommand();
                    SendUsbTmcCommand("TRIG:SOUR IMM\n");
                    SendUsbTmcCommand("READ?\n");
                    Thread.Sleep(150);
                    return ReadUsbTmcResponse();
                });
            }
            finally
            {
                dmmLock.Release();
                btTestThermistor.Enabled = true;
            }

            lbThermistorInfo.Text = $"{FormatDmmIdn()}\nREAD? = {(string.IsNullOrEmpty(raw) ? "(ไม่ได้รับคำตอบ)" : raw)}";
        }

        private string FormatDmmIdn()
        {
            string idn = dmmIdn;
            return string.IsNullOrEmpty(idn) ? "ID: (เครื่องไม่ตอบ *IDN?)" : $"ID: {idn}";
        }

        private void UpdateThermistorUi(bool isConnected)
        {
            btConnectThermistor.Text = isConnected ? "Disconnect" : "Connect";
            btConnectThermistor.BackColor = isConnected ? ThemeSuccess : ThemePrimary;
            cbThermistorUsb.Enabled = !isConnected;
            btRefreshThermistorUsb.Enabled = !isConnected;
            btTestThermistor.Enabled = isConnected;
            lbThermistorInfo.Text = isConnected ? FormatDmmIdn() : string.Empty;
        }

        #endregion

        #region Native Win32 / WinUSB Declarations

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_SetPowerPolicy(IntPtr InterfaceHandle, uint PolicyType, uint ValueLength, ref byte Value);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_ResetPipe(IntPtr InterfaceHandle, byte PipeID);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_AbortPipe(IntPtr InterfaceHandle, byte PipeID);

        private const uint AUTO_SUSPEND = 0x81;

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_Initialize(SafeFileHandle DeviceHandle, ref IntPtr InterfaceHandle);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_Free(IntPtr InterfaceHandle);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_ReadPipe(IntPtr InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, ref uint LengthTransferred, IntPtr Overlapped);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_WritePipe(IntPtr InterfaceHandle, byte PipeID, byte[] Buffer, uint BufferLength, ref uint LengthTransferred, IntPtr Overlapped);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_QueryInterfaceSettings(IntPtr InterfaceHandle, byte AlternateInterfaceNumber, ref USB_INTERFACE_DESCRIPTOR UsbAltInterfaceDescriptor);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_QueryPipe(IntPtr InterfaceHandle, byte AlternateInterfaceNumber, byte PipeIndex, ref WINUSB_PIPE_INFORMATION PipeInformation);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_SetPipePolicy(IntPtr InterfaceHandle, byte PipeID, uint PolicyType, uint ValueLength, ref uint Value);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_SetPipePolicy(IntPtr InterfaceHandle, byte PipeID, uint PolicyType, uint ValueLength, ref byte Value);

        [DllImport("winusb.dll", SetLastError = true)]
        private static extern bool WinUsb_ControlTransfer(IntPtr InterfaceHandle, WINUSB_SETUP_PACKET SetupPacket, byte[] Buffer, uint BufferLength, ref uint LengthTransferred, IntPtr Overlapped);

        private const int USBD_PIPE_TYPE_BULK = 2;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WINUSB_SETUP_PACKET
        {
            public byte RequestType;
            public byte Request;
            public ushort Value;
            public ushort Index;
            public ushort Length;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, string Enumerator, IntPtr hwndParent, uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, IntPtr DeviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceRegistryPropertyW")]
        private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, uint Property, out uint PropertyRegDataType, byte[] PropertyBuffer, uint PropertyBufferSize, out uint RequiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        private const uint SPDRP_DEVICEDESC = 0x00;
        private const uint SPDRP_FRIENDLYNAME = 0x0C;

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid classGuid;
            public uint devInst;
            public IntPtr reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA
        {
            public uint cbSize;
            public Guid interfaceClassGuid;
            public uint flags;
            public IntPtr reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct USB_INTERFACE_DESCRIPTOR
        {
            public byte bLength;
            public byte bDescriptorType;
            public byte bInterfaceNumber;
            public byte bAlternateSetting;
            public byte bNumEndpoints;
            public byte bInterfaceClass;
            public byte bInterfaceSubClass;
            public byte bInterfaceProtocol;
            public byte iInterface;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINUSB_PIPE_INFORMATION
        {
            public int PipeType;
            public byte PipeId;
            public ushort MaximumPacketSize;
            public byte Interval;
        }

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1;
        private const uint FILE_SHARE_WRITE = 2;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_DEVICEINTERFACE = 0x10;
        private const uint PIPE_TRANSFER_TIMEOUT = 0x03;

        private static readonly Guid[] TARGET_DEVICE_GUIDS = new Guid[]
        {
            new Guid("A9FDBB24-112D-48BE-B084-22B9E2DE6886"),
            new Guid("A5DCBF10-6530-11D2-901F-00C04FB951ED"),
            new Guid("28E2744D-9826-4E74-B381-53C79A1745E0"),
            new Guid("4D36E978-E325-11CE-BFC1-08002BE10318"),
            new Guid("36FC9E60-C465-11CF-8056-444553540000")
        };

        #endregion

        #endregion

        #region Keyence Barcode Scanner (SR-X100W / TCP Data Port)

        private void LoadKeyenceSettings()
        {
            try
            {
                if (File.Exists(keyenceConfigFilePath))
                {
                    string[] lines = File.ReadAllLines(keyenceConfigFilePath);
                    if (lines.Length >= 2)
                    {
                        txtIPKeynce.Text = lines[0].Trim();
                        txtPortKeynce.Text = lines[1].Trim();
                    }
                }
            }
            catch { }

            // ค่า Default ของ Keyence SR-X100W หน้างาน: IP 192.168.1.99, Data Port 9004
            if (string.IsNullOrEmpty(txtIPKeynce.Text)) txtIPKeynce.Text = "192.168.1.99";
            if (string.IsNullOrEmpty(txtPortKeynce.Text)) txtPortKeynce.Text = "9004";
        }

        private void SaveKeyenceSettings()
        {
            try
            {
                File.WriteAllLines(keyenceConfigFilePath, new[] { txtIPKeynce.Text.Trim(), txtPortKeynce.Text.Trim() });
            }
            catch { }
        }

        // Delay ก่อนส่ง MES (วินาที) เก็บใน mes_delay.cfg — ใช้ InvariantCulture ให้จุดทศนิยมเป็น "." เสมอ
        private void LoadMesDelaySettings()
        {
            try
            {
                if (File.Exists(mesDelayConfigFilePath) &&
                    decimal.TryParse(File.ReadAllText(mesDelayConfigFilePath).Trim(), System.Globalization.NumberStyles.Number,
                                     System.Globalization.CultureInfo.InvariantCulture, out decimal seconds))
                {
                    numMesDelay.Value = Math.Max(numMesDelay.Minimum, Math.Min(numMesDelay.Maximum, seconds));
                }
            }
            catch { }
        }

        private void SaveMesDelaySettings()
        {
            try
            {
                File.WriteAllText(mesDelayConfigFilePath, numMesDelay.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { }
        }

        private async void btConnectKeynce_Click(object sender, EventArgs e)
        {
            if (keyenceScanner != null && keyenceScanner.IsConnected)
            {
                isKeyenceConnectWanted = false;
                DisconnectKeyence();
                MessageBox.Show("ตัดการเชื่อมต่อจาก Keyence Scanner เรียบร้อย", "Keyence Scanner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            isKeyenceConnectWanted = true;
            await ConnectKeyenceAsync(isSilent: false);
        }

        private async Task ConnectKeyenceAsync(bool isSilent)
        {
            if (isKeyenceConnecting) return;

            string ip = txtIPKeynce.Text.Trim();
            if (!IPAddress.TryParse(ip, out _) || !int.TryParse(txtPortKeynce.Text.Trim(), out int dataPort) || dataPort <= 0 || dataPort > 65535)
            {
                if (!isSilent)
                {
                    MessageBox.Show("กรุณากรอก IP และ Port ของ Keyence Scanner ให้ถูกต้อง", "Keyence Scanner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }

            isKeyenceConnecting = true;
            btConnectKeynce.Enabled = false;
            // ต่อใหม่แบบเงียบทุก 3 วิ — ไม่เปลี่ยนข้อความปุ่ม กันกะพริบ
            if (!isSilent) btConnectKeynce.Text = "Connecting...";

            if (keyenceScanner == null)
            {
                keyenceScanner = new KeyenceScanner();
                keyenceScanner.BarcodeReceived += KeyenceScanner_BarcodeReceived;
                keyenceScanner.Disconnected += KeyenceScanner_Disconnected;
            }

            string error = null;
            try
            {
                await keyenceScanner.ConnectAsync(ip, dataPort);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            finally
            {
                isKeyenceConnecting = false;
                btConnectKeynce.Enabled = true;
            }

            bool isConnected = error == null;
            UpdateKeyenceUi(isConnected);

            if (isConnected)
            {
                SaveKeyenceSettings();
                if (!isSilent)
                {
                    MessageBox.Show($"เชื่อมต่อ Keyence Scanner ({ip}:{dataPort}) สำเร็จ", "Keyence Scanner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            else if (!isSilent)
            {
                MessageBox.Show($"เชื่อมต่อ Keyence Scanner ({ip}:{dataPort}) ไม่สำเร็จ:\n{error}", "Keyence Scanner", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void DisconnectKeyence()
        {
            try
            {
                keyenceScanner?.Disconnect();
            }
            catch { }
            UpdateKeyenceUi(false);
        }

        private void UpdateKeyenceUi(bool isConnected)
        {
            btConnectKeynce.Text = isConnected ? "Disconnect" : "Connect";
            btConnectKeynce.BackColor = isConnected ? ThemeSuccess : ThemePrimary;
            txtIPKeynce.Enabled = !isConnected;
            txtPortKeynce.Enabled = !isConnected;
        }

        // สาย LAN หลุด / Scanner ดับ — ถูกเรียกจาก Thread เบื้องหลัง (connectionWatchTimer จะต่อใหม่ให้)
        private void KeyenceScanner_Disconnected()
        {
            if (!this.IsHandleCreated || this.IsDisposed) return;

            this.BeginInvoke(new Action(() => UpdateKeyenceUi(false)));
        }

        // ทุก 3 วิ: PLC / Keyence หลุดและผู้ใช้ไม่ได้กด Disconnect เอง → ต่อใหม่แบบเงียบ
        private void ConnectionWatchTimer_Tick(object sender, EventArgs e)
        {
            if (isPlcConnectWanted && !isPlcConnecting && !isPolling && !(tcpClient != null && tcpClient.Connected))
            {
                _ = ConnectPlcAsync(isSilent: true);
            }

            if (isKeyenceConnectWanted && !isKeyenceConnecting && !(keyenceScanner != null && keyenceScanner.IsConnected))
            {
                _ = ConnectKeyenceAsync(isSilent: true);
            }
        }

        // ถูกเรียกจาก Thread เบื้องหลัง — ต้องส่งกลับไปทำงานบน UI Thread
        private void KeyenceScanner_BarcodeReceived(string barcode)
        {
            if (!this.IsHandleCreated || this.IsDisposed) return;

            // "ERROR" (อ่านไม่ออก) ส่งเข้า Flow เดียวกับ Scanner USB — พอ M3031 = 1 จะตั้ง FAIL และสั่ง M3030 ปล่อยชิ้นงาน
            // รับจาก Keyence เฉพาะโหมด Auto (Manual = Scanner USB เท่านั้น)
            this.BeginInvoke(new Action(async () =>
            {
                if (!IsAutoMode) return;
                await ProcessScannedBarcodeAsync(barcode);
            }));
        }

        #endregion

        #region Config Management (Load/Save)

        private void LoadModbusSettings()
        {
            try
            {
                if (File.Exists(configFilePath))
                {
                    string[] lines = File.ReadAllLines(configFilePath);
                    if (lines.Length >= 3)
                    {
                        txtIP.Text = lines[0].Trim();
                        txtPort.Text = lines[1].Trim();

                        string savedSlave = lines[2].Trim();
                        if (cbSlave.Items.Contains(savedSlave))
                            cbSlave.SelectedItem = savedSlave;
                        else
                            cbSlave.Text = savedSlave;
                        return;
                    }
                }
            }
            catch { }

            if (string.IsNullOrEmpty(txtIP.Text)) txtIP.Text = "192.168.1.30";
            if (string.IsNullOrEmpty(txtPort.Text)) txtPort.Text = "502";
            if (cbSlave.SelectedIndex == -1) cbSlave.SelectedIndex = 0;
        }

        private void SaveModbusSettings()
        {
            try
            {
                string slaveValue = cbSlave.SelectedItem != null ? cbSlave.SelectedItem.ToString() : cbSlave.Text;
                string[] dataToSave = new string[]
                {
                    txtIP.Text.Trim(),
                    txtPort.Text.Trim(),
                    slaveValue.Trim()
                };

                File.WriteAllLines(configFilePath, dataToSave);
            }
            catch { }
        }

        private void LoadMNAddresses()
        {
            try
            {
                if (File.Exists(mnConfigFilePath))
                {
                    string[] lines = File.ReadAllLines(mnConfigFilePath);

                    for (int i = 1; i <= 12; i++)
                    {
                        Control[] found = this.Controls.Find($"txtMN{i}", true);
                        if (found.Length > 0 && found[0] is TextBox txt)
                        {
                            int index = i - 1;
                            if (index < lines.Length)
                            {
                                txt.Text = lines[index].Trim();
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void SaveMNAddresses()
        {
            try
            {
                List<string> addressList = new List<string>();

                for (int i = 1; i <= 12; i++)
                {
                    Control[] found = this.Controls.Find($"txtMN{i}", true);
                    if (found.Length > 0 && found[0] is TextBox txt)
                    {
                        addressList.Add(txt.Text.Trim());
                    }
                    else
                    {
                        addressList.Add("");
                    }
                }

                File.WriteAllLines(mnConfigFilePath, addressList);
            }
            catch { }
        }

        private void SaveLastSelectedLineAndStation()
        {
            try
            {
                string lastLine = cbLines.SelectedItem?.ToString() ?? "";
                string lastStation = cbStations.SelectedItem?.ToString() ?? "";

                if (!string.IsNullOrEmpty(lastLine))
                {
                    string[] data = new string[] { lastLine, lastStation };
                    File.WriteAllLines(lineStationConfigFilePath, data);
                }
            }
            catch { }
        }

        private void RestoreLastSelectedLineAndStation()
        {
            try
            {
                if (!File.Exists(lineStationConfigFilePath)) return;

                string[] lines = File.ReadAllLines(lineStationConfigFilePath);
                if (lines.Length >= 1)
                {
                    string savedLine = lines[0].Trim();
                    string savedStation = lines.Length >= 2 ? lines[1].Trim() : "";

                    if (!string.IsNullOrEmpty(savedLine) && cbLines.Items.Contains(savedLine))
                    {
                        cbLines.SelectedItem = savedLine;

                        if (!string.IsNullOrEmpty(savedStation) && cbStations.Items.Contains(savedStation))
                            cbStations.SelectedItem = savedStation;
                    }
                }
            }
            catch { }
        }

        #endregion

        #region Modbus TCP Connection & Real-time Polling

        private void UpdatePlcStatusIndicator(bool isConnected)
        {
            if (this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    Control[] found = this.Controls.Find("pnPLCConnection", true);
                    if (found.Length > 0 && found[0] is Panel pn)
                    {
                        pn.BackColor = isConnected ? Color.LimeGreen : Color.Crimson;
                    }
                }));
            }
        }

        private async Task<bool> ConnectPlcAsync(bool isSilent = false)
        {
            string ip = txtIP.Text.Trim();
            if (!IPAddress.TryParse(ip, out _))
            {
                if (!isSilent)
                {
                    MessageBox.Show("รูปแบบ IP Address ไม่ถูกต้อง กรุณากรอกใหม่ เช่น 192.168.1.30", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    txtIP.Focus();
                }
                UpdatePlcStatusIndicator(false);
                return false;
            }

            if (!int.TryParse(txtPort.Text.Trim(), out int port) || port <= 0 || port > 65535)
            {
                if (!isSilent)
                {
                    MessageBox.Show("พอร์ตไม่ถูกต้อง (ค่ามาตรฐาน Modbus TCP คือ 502)", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    txtPort.Focus();
                }
                UpdatePlcStatusIndicator(false);
                return false;
            }

            currentSlaveId = 1;
            string slaveStr = cbSlave.SelectedItem != null ? cbSlave.SelectedItem.ToString() : cbSlave.Text;
            if (!byte.TryParse(slaveStr.Trim(), out currentSlaveId) || currentSlaveId == 0)
            {
                currentSlaveId = 1;
            }

            if (isPlcConnecting) return false;
            isPlcConnecting = true;
            btConnectPLC.Enabled = false;

            try
            {
                await Task.Run(() =>
                {
                    DisconnectPLC();

                    tcpClient = new TcpClient();
                    tcpClient.SendTimeout = 2000;
                    tcpClient.ReceiveTimeout = 2000;

                    // tcpClient.Connect ไม่มี Timeout (IP ที่ไม่มีเครื่องรอ ~21 วิ)
                    Task connectTask = tcpClient.ConnectAsync(ip, port);
                    if (Task.WaitAny(new[] { connectTask }, PlcConnectTimeoutMs) < 0)
                    {
                        throw new TimeoutException($"หมดเวลาเชื่อมต่อ ({PlcConnectTimeoutMs / 1000} วินาที)");
                    }
                    connectTask.GetAwaiter().GetResult();

                    var factory = new ModbusFactory();
                    modbusMaster = factory.CreateMaster(tcpClient);
                    modbusMaster.Transport.ReadTimeout = 2000;
                    modbusMaster.Transport.WriteTimeout = 2000;
                });

                if (tcpClient != null && tcpClient.Connected)
                {
                    SaveModbusSettings();
                    SaveMNAddresses();

                    btConnectPLC.Text = "Disconnect";
                    btConnectPLC.BackColor = ThemeSuccess;
                    SetPlcControlsEnabled(false);

                    UpdatePlcStatusIndicator(true);
                    StartRealtimePolling();

                    if (!isSilent)
                    {
                        MessageBox.Show($"เชื่อมต่อกับ PLC [{ip}:{port}] Slave ID: {currentSlaveId} สำเร็จ!", "สำเร็จ", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return true;
                }
                else
                {
                    UpdatePlcStatusIndicator(false);
                    if (!isSilent)
                    {
                        MessageBox.Show("ไม่สามารถเชื่อมต่อ PLC ได้", "Connection Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    return false;
                }
            }
            catch (Exception ex)
            {
                DisconnectPLC();
                ResetAllPanelsToGray();
                UpdatePlcStatusIndicator(false);

                if (!isSilent)
                {
                    MessageBox.Show($"เกิดข้อผิดพลาดในการเชื่อมต่อ Modbus TCP:\n{ex.Message}", "Connection Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return false;
            }
            finally
            {
                isPlcConnecting = false;
                btConnectPLC.Enabled = true;
            }
        }

        private async void btConnectPLC_Click(object sender, EventArgs e)
        {
            if (tcpClient != null && tcpClient.Connected)
            {
                isPlcConnectWanted = false;
                StopRealtimePolling();
                if (isSequenceRunning && ctsSequence != null) ctsSequence.Cancel();
                DisconnectPLC();
                btConnectPLC.Text = "Connect";
                btConnectPLC.BackColor = ThemePrimary;
                SetPlcControlsEnabled(true);
                ResetAllPanelsToGray();
                UpdatePlcStatusIndicator(false);
                MessageBox.Show("ตัดการเชื่อมต่อจาก PLC เรียบร้อย", "Modbus TCP", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            isPlcConnectWanted = true;
            await ConnectPlcAsync(isSilent: false);
        }

        private void StartRealtimePolling()
        {
            if (isPolling) return;

            ctsPolling = new CancellationTokenSource();
            isPolling = true;

            Task.Run(() => RealtimePollingLoopAsync(ctsPolling.Token));
        }

        private void StopRealtimePolling()
        {
            isPolling = false;
            if (ctsPolling != null)
            {
                ctsPolling.Cancel();
                ctsPolling.Dispose();
                ctsPolling = null;
            }
        }

        private async Task RealtimePollingLoopAsync(CancellationToken token)
        {
            int consecutiveReadFailures = 0;

            while (!token.IsCancellationRequested && tcpClient != null && tcpClient.Connected)
            {
                try
                {
                    bool currentM3031 = false;
                    bool isM3031Read = false;
                    await modbusLock.WaitAsync(token);
                    try
                    {
                        bool[] m3031Coil = await modbusMaster.ReadCoilsAsync(currentSlaveId, PlcPartReadyAddress, 1);
                        currentM3031 = m3031Coil != null && m3031Coil.Length > 0 && m3031Coil[0];
                        isM3031Read = true;
                    }
                    catch { }
                    finally
                    {
                        modbusLock.Release();
                    }

                    // สายหลุด / PLC ดับ: Read Timeout ไม่ทำให้ tcpClient.Connected เป็น false (ต้องรอ TCP ส่งซ้ำ ~20–30 วิ)
                    // จึงนับเองว่าอ่านไม่ได้ติดกันกี่ครั้ง
                    if (!isM3031Read)
                    {
                        if (++consecutiveReadFailures >= PlcMaxConsecutiveReadFailures) break;

                        // ไม่ต้องอ่าน MN รอบนี้ (ตัวละ 2 วิ ถ้า Timeout)
                        await Task.Delay(50, token);
                        continue;
                    }
                    consecutiveReadFailures = 0;

                    // ส่งทั้งขอบขาขึ้น (ชิ้นงานพร้อม → เริ่มทดสอบ) และขาลง (พร้อมรับชิ้นถัดไป) ไป UI Thread
                    if (currentM3031 != _prevM3031State)
                    {
                        _prevM3031State = currentM3031;
                        NotifyM3031Changed(currentM3031);
                    }

                    string[] currentAddresses = new string[12];
                    Array.Copy(cachedMnAddresses, currentAddresses, 12);

                    for (int i = 0; i < 12; i++)
                    {
                        if (token.IsCancellationRequested) break;

                        int panelIndex = i + 1;
                        string addressText = currentAddresses[i];

                        if (string.IsNullOrEmpty(addressText))
                        {
                            UpdatePanelColor(panelIndex, Color.Silver);
                            continue;
                        }

                        if (TryParseDeltaAddress(addressText, out ushort modbusAddress, out string detectedType))
                        {
                            try
                            {
                                bool isBitOn = false;

                                await modbusLock.WaitAsync(token);
                                try
                                {
                                    if (detectedType == "COIL")
                                    {
                                        bool[] coils = await modbusMaster.ReadCoilsAsync(currentSlaveId, modbusAddress, 1);
                                        isBitOn = coils != null && coils.Length > 0 && coils[0];
                                    }
                                    else if (detectedType == "INPUT_BIT")
                                    {
                                        bool[] inputs = await modbusMaster.ReadInputsAsync(currentSlaveId, modbusAddress, 1);
                                        isBitOn = inputs != null && inputs.Length > 0 && inputs[0];
                                    }
                                    else if (detectedType == "REGISTER")
                                    {
                                        ushort[] regs = await modbusMaster.ReadHoldingRegistersAsync(currentSlaveId, modbusAddress, 1);
                                        isBitOn = regs != null && regs.Length > 0 && regs[0] > 0;
                                    }
                                    else
                                    {
                                        try
                                        {
                                            ushort[] regs = await modbusMaster.ReadHoldingRegistersAsync(currentSlaveId, modbusAddress, 1);
                                            isBitOn = regs != null && regs.Length > 0 && regs[0] > 0;
                                        }
                                        catch
                                        {
                                            bool[] coils = await modbusMaster.ReadCoilsAsync(currentSlaveId, modbusAddress, 1);
                                            isBitOn = coils != null && coils.Length > 0 && coils[0];
                                        }
                                    }
                                }
                                finally
                                {
                                    modbusLock.Release();
                                }

                                UpdatePanelColor(panelIndex, isBitOn ? Color.LimeGreen : Color.Crimson);
                            }
                            catch
                            {
                                UpdatePanelColor(panelIndex, Color.Silver);
                            }
                        }
                        else
                        {
                            UpdatePanelColor(panelIndex, Color.Silver);
                        }
                    }

                    await Task.Delay(50, token);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    await Task.Delay(500, token);
                }
            }

            // PLC หลุด → ถือว่า M3031 ลง เพื่อไม่ให้เริ่มชิ้นงานจากสถานะเก่า
            if (_prevM3031State)
            {
                _prevM3031State = false;
                NotifyM3031Changed(false);
            }

            ResetAllPanelsToGray();

            // หลุดเองโดยไม่ได้กด Disconnect
            if (!token.IsCancellationRequested && this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(HandlePlcConnectionLost));
            }
        }

        // ถูกเรียกบน UI Thread เมื่อ Polling เจอว่า PLC หลุด — connectionWatchTimer จะต่อใหม่ให้
        private void HandlePlcConnectionLost()
        {
            StopRealtimePolling();
            if (isSequenceRunning && ctsSequence != null) ctsSequence.Cancel();
            DisconnectPLC();
            btConnectPLC.Text = "Connect";
            btConnectPLC.BackColor = ThemePrimary;
            SetPlcControlsEnabled(true);
            ResetAllPanelsToGray();
            UpdatePlcStatusIndicator(false);
        }

        private void NotifyM3031Changed(bool isOn)
        {
            if (this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(() => OnM3031Changed(isOn)));
            }
        }

        #endregion

        #region Control Buttons ON / OFF (btONMN1-12, btOFFMN1-12)

        private async void BtnONMN_Click(object sender, EventArgs e)
        {
            if (sender is Button btn)
            {
                string indexStr = btn.Name.Replace("btONMN", "");
                if (int.TryParse(indexStr, out int index))
                {
                    await SetPlcBitAsync(index, true);
                }
            }
        }

        private async void BtnOFFMN_Click(object sender, EventArgs e)
        {
            if (sender is Button btn)
            {
                string indexStr = btn.Name.Replace("btOFFMN", "");
                if (int.TryParse(indexStr, out int index))
                {
                    await SetPlcBitAsync(index, false);
                }
            }
        }

        private async Task SetPlcBitAsync(int index, bool state)
        {
            if (tcpClient == null || !tcpClient.Connected || modbusMaster == null)
            {
                MessageBox.Show("กรุณาเชื่อมต่อ PLC ก่อนสั่งงาน", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string addressText = "";
            Control[] foundTxt = this.Controls.Find($"txtMN{index}", true);
            if (foundTxt.Length > 0 && foundTxt[0] is TextBox txt)
            {
                addressText = txt.Text.Trim();
            }

            if (string.IsNullOrEmpty(addressText))
            {
                MessageBox.Show($"กรุณาระบุ Address ในช่อง txtMN{index} ก่อนสั่งงาน", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!TryParseDeltaAddress(addressText, out ushort modbusAddress, out string detectedType))
            {
                MessageBox.Show($"รูปแบบ Address '{addressText}' ไม่ถูกต้อง", "แจ้งเตือน", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (detectedType == "INPUT_BIT")
            {
                MessageBox.Show($"Address '{addressText}' เป็น Input (X) ไม่สามารถสั่ง Force ON/OFF ได้", "คำเตือน", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            await modbusLock.WaitAsync();
            try
            {
                if (detectedType == "REGISTER")
                {
                    ushort regVal = (ushort)(state ? 1 : 0);
                    await modbusMaster.WriteSingleRegisterAsync(currentSlaveId, modbusAddress, regVal);
                }
                else
                {
                    await modbusMaster.WriteSingleCoilAsync(currentSlaveId, modbusAddress, state);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"สั่งงานไม่สำเร็จ ({addressText}):\n{ex.Message}", "PLC Write Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                modbusLock.Release();
            }
        }

        #endregion

        #region Helpers & Address Parser

        private void SaveTestDataLog(string testDataLine)
        {
            try
            {
                DateTime now = DateTime.Now;
                string docPath = @"D:\";

                string targetDirectory = Path.Combine(
                    docPath,
                    "Thermistor",
                    now.ToString("yyyy"),
                    now.ToString("MM"),
                    now.ToString("dd")
                );

                if (!Directory.Exists(targetDirectory))
                {
                    Directory.CreateDirectory(targetDirectory);
                }

                string logFilePath = Path.Combine(targetDirectory, "log.txt");

                File.AppendAllText(logFilePath, testDataLine + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ไม่สามารถบันทึก Log ไฟล์ได้: {ex.Message}");
            }
        }

        // บันทึกสิ่งที่ส่งไป MES และผลตอบกลับ ลง mes_log.txt (โฟลเดอร์เดียวกับ log.txt)
        private void SaveMesLog(string url, string requestJson, string responseText)
        {
            try
            {
                DateTime now = DateTime.Now;
                string targetDirectory = Path.Combine(
                    @"D:\",
                    "Thermistor",
                    now.ToString("yyyy"),
                    now.ToString("MM"),
                    now.ToString("dd")
                );

                if (!Directory.Exists(targetDirectory))
                {
                    Directory.CreateDirectory(targetDirectory);
                }

                string entry =
                    $"[{now:yyyy-MM-dd HH:mm:ss.fff}] POST {url}" + Environment.NewLine +
                    $"REQUEST : {requestJson}" + Environment.NewLine +
                    $"RESPONSE: {responseText}" + Environment.NewLine + Environment.NewLine;

                File.AppendAllText(Path.Combine(targetDirectory, "mes_log.txt"), entry, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ไม่สามารถบันทึก MES Log ได้: {ex.Message}");
            }
        }

        private async Task TriggerPlcM3030Async()
        {
            if (tcpClient != null && tcpClient.Connected && modbusMaster != null)
            {
                await modbusLock.WaitAsync();
                try
                {
                    await modbusMaster.WriteSingleCoilAsync(currentSlaveId, PlcReleaseAddress, true);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"ไม่สามารถสั่ง Trigger M3030 ได้: {ex.Message}");
                }
                finally
                {
                    modbusLock.Release();
                }
            }
        }

        private Size _originalFormSize;
        private readonly Dictionary<Control, (Rectangle Bounds, float FontSize)> _controlsOriginalState
            = new Dictionary<Control, (Rectangle Bounds, float FontSize)>();

        private void RecordInitialControlStates(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (!_controlsOriginalState.ContainsKey(c))
                {
                    _controlsOriginalState[c] = (c.Bounds, c.Font.Size);
                }
                if (c.HasChildren)
                {
                    RecordInitialControlStates(c);
                }
            }
        }

        private void Form2_Resize(object sender, EventArgs e)
        {
            if (this.WindowState == FormWindowState.Minimized) return;
            if (_originalFormSize.Width == 0 || _originalFormSize.Height == 0) return;

            float scaleX = (float)this.ClientSize.Width / _originalFormSize.Width;
            float scaleY = (float)this.ClientSize.Height / _originalFormSize.Height;
            float fontScale = (scaleY * 0.6f) + (scaleX * 0.4f);

            this.SuspendLayout();
            ResizeAllControls(this, scaleX, scaleY, fontScale);
            this.ResumeLayout();
        }

        private void ResizeAllControls(Control parent, float scaleX, float scaleY, float fontScale)
        {
            foreach (Control c in parent.Controls)
            {
                if (_controlsOriginalState.TryGetValue(c, out var orig))
                {
                    int newX = (int)Math.Round(orig.Bounds.X * scaleX);
                    int newY = (int)Math.Round(orig.Bounds.Y * scaleY);
                    int newW = (int)Math.Round(orig.Bounds.Width * scaleX);
                    int newH = (int)Math.Round(orig.Bounds.Height * scaleY);

                    if (c.Name == "pnPLCConnection" || c.Name == "pnThermistorConnection")
                    {
                        int squareSide = Math.Min(newW, newH);
                        newW = squareSide;
                        newH = squareSide;
                    }

                    c.SetBounds(newX, newY, newW, newH);

                    // lbPassFail คำนวณฟอนต์เองใน FitPassFailFont() ตอน SizeChanged
                    if (fontScale > 0 && c != lbPassFail)
                    {
                        float newFontSize = Math.Max(8f, orig.FontSize * fontScale);
                        c.Font = new Font(c.Font.FontFamily, newFontSize, c.Font.Style);
                    }

                    if (c is DataGridView dgv && dgv.Rows.Count > 0)
                    {
                        int baseRowHeight = 24;
                        dgv.RowTemplate.Height = Math.Max(24, (int)(baseRowHeight * scaleY));
                        foreach (DataGridViewRow row in dgv.Rows)
                        {
                            row.Height = dgv.RowTemplate.Height;
                        }
                    }
                }

                if (c.HasChildren)
                {
                    ResizeAllControls(c, scaleX, scaleY, fontScale);
                }
            }
        }

        // isPass ใช้นับ OK / NG ของกะ (นับเฉพาะเมื่อ MES ตอบรับสำเร็จ)
        private async Task<bool> SendRoutingUpdateAsync(string jsonPayload, bool isPass)
        {
            string url = $"{API_MES_BASE_URL}/tdc/typed/routing-update";

            try
            {
                using (HttpClient client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromSeconds(10);
                    var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                    HttpResponseMessage response = await client.PostAsync(url, content);
                    string resContent = await response.Content.ReadAsStringAsync();
                    SaveMesLog(url, jsonPayload, $"HTTP {(int)response.StatusCode} {resContent}");

                    if (response.IsSuccessStatusCode)
                    {
                        AddShiftCount(isPass);
                        return true;
                    }
                    else
                    {
                        // ไม่เด้ง Popup — Modal ทำให้ Flow ค้าง (ยังไม่สั่ง M3030) และบาร์โค้ดที่สแกนระหว่างนั้นเลื่อนไม่ตรงชิ้นงาน
                        // รายละเอียดอยู่ใน mes_log.txt
                        UpdateSensorLabel($"MES Send Failed (HTTP {(int)response.StatusCode})", Color.Red);
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                SaveMesLog(url, jsonPayload, $"ERROR {ex.GetType().Name}: {ex.Message}");
                UpdateSensorLabel("MES Send Failed", Color.Red);
                return false;
            }
        }

        // ส่ง MES ไม่สำเร็จ (ไม่ได้ HTTP 2xx / Exception = ยอดไม่ถูกนับ) → รอ 0.5 วินาที ส่งซ้ำอีก 1 ครั้ง
        // ทั้งสองรอบเขียน mes_log.txt และ AddShiftCount นับเฉพาะรอบที่สำเร็จ จึงไม่นับซ้ำ
        private async Task<bool> SendRoutingUpdateWithRetryAsync(string jsonPayload, bool isPass)
        {
            if (await SendRoutingUpdateAsync(jsonPayload, isPass)) return true;

            await Task.Delay(MesRetryDelayMs);
            return await SendRoutingUpdateAsync(jsonPayload, isPass);
        }

        #region คิวส่ง MES (Auto)

        private void SetupMesQueueGrid()
        {
            dgvMesQueue.Columns.Clear();
            dgvMesQueue.Columns.Add("colQSn", "QR Code");
            dgvMesQueue.Columns.Add("colQResult", "Result");
            dgvMesQueue.Columns.Add("colQValues", "Values");
            dgvMesQueue.Columns.Add("colQRemain", "Send in (s)");
            dgvMesQueue.Columns.Add("colQStatus", "Status");

            dgvMesQueue.Columns["colQSn"].Width = 150;
            dgvMesQueue.Columns["colQResult"].Width = 60;
            dgvMesQueue.Columns["colQRemain"].Width = 80;
            dgvMesQueue.Columns["colQStatus"].Width = 80;
            dgvMesQueue.Columns["colQValues"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
            dgvMesQueue.Columns["colQValues"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

            foreach (DataGridViewColumn col in dgvMesQueue.Columns)
            {
                col.SortMode = DataGridViewColumnSortMode.NotSortable;
            }
        }

        // ค่าที่วัดได้แต่ละ Step ของชิ้นที่เพิ่งทดสอบ ("Step=ค่า, ...") — ดึงตอนเข้าคิว ก่อนชิ้นถัดไปล้างตาราง
        private string GetMeasuredValuesSummary()
        {
            if (dgvSensorResults == null) return "";

            List<string> values = new List<string>();
            foreach (DataGridViewRow row in dgvSensorResults.Rows)
            {
                if (row.IsNewRow) continue;
                string step = row.Cells["colStep"].Value?.ToString() ?? "";
                string measured = row.Cells["colMeasured"].Value?.ToString() ?? "";
                values.Add($"{step}={measured}");
            }
            return string.Join(", ", values);
        }

        // เข้าคิวรอส่ง MES เมื่อครบ "เวลาได้รับ QR + Delay" (Delay ใช้ค่า ณ ตอนเข้าคิว)
        private void EnqueueMesSend(string sn, bool isPass, string jsonPayload, DateTime? snReceivedAt)
        {
            var item = new PendingMesItem
            {
                Sn = sn,
                IsPass = isPass,
                JsonPayload = jsonPayload,
                DueAt = (snReceivedAt ?? DateTime.Now).AddSeconds((double)numMesDelay.Value)
            };

            dgvMesQueue.Rows.Insert(0, sn, isPass ? "PASS" : "FAIL", GetMeasuredValuesSummary(), "", "Waiting");
            item.Row = dgvMesQueue.Rows[0];
            item.Row.Cells["colQResult"].Style.ForeColor = isPass ? ThemeSuccess : ThemeDanger;

            _mesQueue.Add(item);
            UpdateMesQueueRemaining(item);
            TrimMesQueueRows();
        }

        // ลบแถวเก่าสุดที่ส่งเสร็จแล้ว ให้ตารางไม่เกิน MesQueueMaxRows (แถวที่ยังไม่ส่งไม่ลบ)
        private void TrimMesQueueRows()
        {
            while (dgvMesQueue.Rows.Count > MesQueueMaxRows)
            {
                PendingMesItem oldestDone = _mesQueue.Find(q => q.IsDone);
                if (oldestDone == null) break;

                dgvMesQueue.Rows.Remove(oldestDone.Row);
                _mesQueue.Remove(oldestDone);
            }
        }

        private void UpdateMesQueueRemaining(PendingMesItem item)
        {
            double remaining = Math.Max(0, (item.DueAt - DateTime.Now).TotalSeconds);
            item.Row.Cells["colQRemain"].Value = remaining.ToString("0.0");
        }

        // ทำงานบน UI Thread ทุก 200 ms: นับถอยหลัง และส่งรายการที่ถึงเวลา
        private void MesQueueTimer_Tick(object sender, EventArgs e)
        {
            foreach (PendingMesItem item in new List<PendingMesItem>(_mesQueue))
            {
                if (item.IsSending || item.IsDone) continue;

                UpdateMesQueueRemaining(item);
                if (DateTime.Now >= item.DueAt)
                {
                    _ = SendQueuedMesAsync(item);
                }
            }
        }

        private async Task SendQueuedMesAsync(PendingMesItem item)
        {
            item.IsSending = true;
            item.Row.Cells["colQStatus"].Value = "Sending";

            bool success = await SendRoutingUpdateWithRetryAsync(item.JsonPayload, item.IsPass);

            item.IsSending = false;
            item.IsDone = true;
            item.Row.Cells["colQRemain"].Value = "0.0";
            item.Row.Cells["colQStatus"].Value = success ? "Sent" : "Failed";
            item.Row.Cells["colQStatus"].Style.ForeColor = success ? ThemeSuccess : ThemeDanger;
            TrimMesQueueRows();
        }

        // ยังมีรายการรอส่ง MES → ถามก่อนปิด (คิวอยู่ในหน่วยความจำ ปิดแล้วรายการหาย)
        private void Form2_FormClosing(object sender, FormClosingEventArgs e)
        {
            int pending = _mesQueue.FindAll(q => !q.IsDone).Count;
            if (pending == 0) return;

            DialogResult confirm = MessageBox.Show(
                $"ยังมี {pending} รายการที่รอส่ง MES\nถ้าปิดโปรแกรมตอนนี้ รายการเหล่านี้จะไม่ถูกส่ง\n\nต้องการปิดโปรแกรมหรือไม่?",
                "MES Queue",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (confirm != DialogResult.Yes)
            {
                e.Cancel = true;
            }
        }

        #endregion

        private void UpdatePassFailLabel(bool isPass)
        {
            if (this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    Control[] found = this.Controls.Find("lbPassFail", true);
                    if (found.Length > 0 && found[0] is Label lb)
                    {
                        lb.Text = isPass ? "PASS" : "FAIL";
                        lb.ForeColor = Color.White;
                        lb.BackColor = isPass ? ThemeSuccess : ThemeDanger;
                    }
                }));
            }
        }

        private bool TryParseDeltaAddress(string input, out ushort address, out string detectedType)
        {
            address = 0;
            detectedType = "AUTO";

            if (string.IsNullOrEmpty(input)) return false;
            input = input.Trim().ToUpper();

            if (input.StartsWith("Y"))
            {
                if (input.Contains("."))
                {
                    string[] parts = input.Substring(1).Split('.');
                    if (parts.Length == 2 && ushort.TryParse(parts[0], out ushort word) && ushort.TryParse(parts[1], out ushort bit))
                    {
                        address = (ushort)(40960 + (word * 16) + bit);
                        detectedType = "COIL";
                        return true;
                    }
                }
                else if (ushort.TryParse(input.Substring(1), out ushort yNum))
                {
                    address = (ushort)(40960 + yNum);
                    detectedType = "COIL";
                    return true;
                }
            }
            else if (input.StartsWith("X"))
            {
                if (input.Contains("."))
                {
                    string[] parts = input.Substring(1).Split('.');
                    if (parts.Length == 2 && ushort.TryParse(parts[0], out ushort word) && ushort.TryParse(parts[1], out ushort bit))
                    {
                        address = (ushort)(24576 + (word * 16) + bit);
                        detectedType = "INPUT_BIT";
                        return true;
                    }
                }
                else if (ushort.TryParse(input.Substring(1), out ushort xNum))
                {
                    address = (ushort)(24576 + xNum);
                    detectedType = "INPUT_BIT";
                    return true;
                }
            }
            else if (input.StartsWith("M"))
            {
                if (ushort.TryParse(input.Substring(1), out ushort mNum))
                {
                    address = mNum;
                    detectedType = "COIL";
                    return true;
                }
            }
            else if (input.StartsWith("D"))
            {
                if (ushort.TryParse(input.Substring(1), out ushort dNum))
                {
                    address = dNum;
                    detectedType = "REGISTER";
                    return true;
                }
            }
            else if (ushort.TryParse(input, out ushort numAddr))
            {
                address = numAddr;
                if (address >= 40960 && address <= 42000)
                {
                    detectedType = "COIL";
                }
                else
                {
                    detectedType = "AUTO";
                }
                return true;
            }

            return false;
        }

        private void UpdatePanelColor(int index, Color color)
        {
            if (this.IsHandleCreated && !this.IsDisposed)
            {
                this.BeginInvoke(new Action(() =>
                {
                    Control[] found = this.Controls.Find($"pnMN{index}", true);
                    if (found.Length > 0 && found[0] is Panel pn)
                    {
                        if (pn.BackColor != color)
                        {
                            pn.BackColor = color;
                        }
                    }
                }));
            }
        }

        private void ResetAllPanelsToGray()
        {
            for (int i = 1; i <= 12; i++)
            {
                UpdatePanelColor(i, Color.Silver);
            }
        }

        private void DisconnectPLC()
        {
            try
            {
                if (modbusMaster != null)
                {
                    modbusMaster.Dispose();
                    modbusMaster = null;
                }
                if (tcpClient != null)
                {
                    tcpClient.Close();
                    tcpClient = null;
                }
            }
            catch { }
        }

        private void SetPlcControlsEnabled(bool enabled)
        {
            txtIP.Enabled = enabled;
            txtPort.Enabled = enabled;
            cbSlave.Enabled = enabled;
        }

        private void Form2_FormClosed(object sender, FormClosedEventArgs e)
        {
            connectionWatchTimer.Stop();
            StopDmmRealtimeMonitor();
            StopRealtimePolling();
            if (isSequenceRunning && ctsSequence != null) ctsSequence.Cancel();
            ResetAllPanelsToGray();
            SaveModbusSettings();
            SaveMNAddresses();
            SaveLastSelectedLineAndStation();
            DisconnectPLC();
            UpdatePlcStatusIndicator(false);
            SaveKeyenceSettings();
            DisconnectKeyence();
            SaveThermistorSettings();
            CloseUsbHandles();
            StopRemoteAgent();
            Application.Exit();
        }

        #endregion
    }
}
