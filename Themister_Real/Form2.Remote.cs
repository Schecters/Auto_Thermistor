using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Themister_Real.Remote;

namespace Themister_Real
{
    /// <summary>
    /// ส่วนของ Form2 ที่ต่อกับ Automation Dashboard (หน้า Test Config) — แยกไฟล์ไว้ ไม่ให้ Form2.cs ใหญ่ขึ้น
    ///  - สถานะ / ค่าตั้ง ให้ Dashboard อ่าน, รับค่าตั้งจาก Dashboard (ทำบน UI thread แล้วเรียก Save*Settings เดิม)
    ///  - ส่งผลเทสทุกชิ้นขึ้น server (ReportRemoteTestRun เรียกจาก RunSequenceAsync)
    ///  สัญญา API: CLAUDE.md หัวข้อ "Dashboard (Test Config)"
    /// </summary>
    public partial class Form2 : IThermistorHost
    {
        private RemoteAgent remoteAgent;
        private Button btDashboard;
        // ToolTip ตัวเดียวใช้ตลอด — เดิมสร้างใหม่ทุกครั้งที่สถานะเปลี่ยน (ไม่ Dispose) → window / GDI handle รั่ว
        // ทดสอบ 150 ครั้ง: USER 88 → 540, GDI 78 → 976 → เทสไปหลายพันชิ้นชนเพดาน 10,000 ของ Windows แล้วโปรแกรม crash
        private readonly ToolTip dashboardTip = new ToolTip();
        private int _dashboardUpdateQueued; // 1 = มีงานอัปเดตปุ่มรออยู่แล้ว (รวมหลายเหตุการณ์เป็นครั้งเดียว)
        private string _dashboardTipText;
        private Dictionary<string, object> _remoteLastRun;
        private volatile string _quickMode = "Manual";
        private volatile string _quickState = "Idle";

        static readonly Dictionary<string, string> RemoteLabels = new Dictionary<string, string>
        {
            ["plcIp"] = "PLC IP", ["plcPort"] = "PLC Port", ["plcSlave"] = "PLC Slave ID", ["mn"] = "ที่อยู่ MN1-12",
            ["keyenceIp"] = "Keyence IP", ["keyencePort"] = "Keyence Port", ["dmmDevice"] = "DMM (USB)",
            ["mesMode"] = "MES / No MES", ["line"] = "Line", ["station"] = "Station", ["mo"] = "MO",
            ["mesDelaySec"] = "Delay ก่อนส่ง MES", ["scanMode"] = "Manual / Auto", ["popup"] = "Popup", ["recipeId"] = "Step (recipe)",
        };

        // ======================================================================
        // เริ่ม / ปิด
        // ======================================================================

        /// <summary>เรียกตอนท้าย Form2_Load</summary>
        private void StartRemoteAgent()
        {
            try
            {
                remoteAgent = new RemoteAgent(this, msg => SaveRemoteLog(msg));
                remoteAgent.Changed += QueueDashboardButtonUpdate;
                remoteAgent.Start();
            }
            catch (Exception ex)
            {
                SaveRemoteLog("เริ่มการเชื่อม Dashboard ไม่ได้: " + ex.Message);
            }
            AddDashboardButton();
            UpdateQuickState();
        }

        private void StopRemoteAgent()
        {
            if (remoteAgent != null) remoteAgent.Changed -= QueueDashboardButtonUpdate;
            try { remoteAgent?.Dispose(); } catch { }
            try { dashboardTip.Dispose(); } catch { }
        }

        // ปุ่ม "Dashboard" บนแถบหัว (ซ้ายของไฟสถานะ PLC) — สีเขียว = ติดต่อ server ได้
        private void AddDashboardButton()
        {
            if (pnHeader == null || btDashboard != null) return;
            btDashboard = new Button
            {
                Text = "Dashboard",
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.White,
                Font = new Font(ThemeFontName, 9f, FontStyle.Bold),
                Size = new Size(110, 28),
                Cursor = Cursors.Hand,
                TabStop = false,
            };
            btDashboard.FlatAppearance.BorderColor = Color.White;
            var anchorLeft = label16 != null && label16.Parent == pnHeader ? label16.Left : pnHeader.Width - 260;
            btDashboard.Location = new Point(anchorLeft - btDashboard.Width - 24, (ThemeHeaderHeight - btDashboard.Height) / 2);
            btDashboard.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btDashboard.Click += btDashboard_Click;
            pnHeader.Controls.Add(btDashboard);
            UpdateDashboardButton();
        }

        // ถูกเรียกจาก thread ของ ServerLink บ่อย (ทุก heartbeat / ผลเทสเข้าคิว / ส่งสำเร็จ) → รวมเป็นงาน UI ครั้งเดียว
        private void QueueDashboardButtonUpdate()
        {
            if (Interlocked.Exchange(ref _dashboardUpdateQueued, 1) == 1) return;
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(UpdateDashboardButton));
                else Interlocked.Exchange(ref _dashboardUpdateQueued, 0);
            }
            catch (InvalidOperationException)
            {
                Interlocked.Exchange(ref _dashboardUpdateQueued, 0); // หน้าต่างกำลังปิด
            }
        }

        private void UpdateDashboardButton()
        {
            Interlocked.Exchange(ref _dashboardUpdateQueued, 0);
            if (btDashboard == null || remoteAgent == null || btDashboard.IsDisposed) return;
            var link = remoteAgent.Link;
            var configured = RemoteSettings.IsStationIdValid(remoteAgent.Settings.StationId) && !string.IsNullOrEmpty(remoteAgent.Settings.ApiKey);
            var color = !remoteAgent.Settings.Enabled ? Color.DimGray
                : remoteAgent.ApiError != null ? Color.Crimson
                : link.Online ? Color.ForestGreen
                : configured ? Color.DarkOrange : Color.DimGray;
            if (btDashboard.BackColor != color) btDashboard.BackColor = color;
            var tip = remoteAgent.ApiError ?? (link.Online ? "ติดต่อ Dashboard ได้" : link.LastError ?? (configured ? "กำลังติดต่อ Dashboard" : "ยังไม่ได้ตั้งค่า Dashboard"));
            tip += link.Pending > 0 ? $" · ผลเทสรอส่ง {link.Pending}" : "";
            if (tip != _dashboardTipText)
            {
                _dashboardTipText = tip;
                dashboardTip.SetToolTip(btDashboard, tip);
            }
        }

        private void btDashboard_Click(object sender, EventArgs e)
        {
            if (remoteAgent == null) return;
            if (!isSettingUnlocked)
            {
                MessageBox.Show("กด Setting แล้ว Login ME / ADMIN ก่อน จึงตั้งค่าการเชื่อม Dashboard ได้", "Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (var f = new RemoteSettingsForm(remoteAgent)) f.ShowDialog(this);
            UpdateDashboardButton();
        }

        private void SaveRemoteLog(string msg)
        {
            try
            {
                var dir = System.IO.Path.Combine(RemoteSettings.Folder, "logs");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, $"remote-{DateTime.Now:yyyyMMdd}.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {msg}{Environment.NewLine}", System.Text.Encoding.UTF8);
            }
            catch { }
        }

        // ======================================================================
        // ส่งผลเทส
        // ======================================================================

        /// <summary>เรียกจาก RunSequenceAsync หลังรู้ผล (UI thread) — เก็บไว้แสดงที่ Dashboard + ส่งขึ้น server</summary>
        private void ReportRemoteTestRun(string sn, bool isPass)
        {
            try
            {
                var steps = new List<Dictionary<string, object>>();
                var webSteps = new List<Dictionary<string, object>>();
                int failStep = 0;
                string failText = null;
                if (dgvSensorResults != null)
                {
                    int no = 0;
                    foreach (DataGridViewRow row in dgvSensorResults.Rows)
                    {
                        if (row.IsNewRow) continue;
                        no++;
                        string name = row.Cells["colStep"].Value?.ToString() ?? $"STEP{no}";
                        string spec = row.Cells["colSpec"]?.Value?.ToString() ?? "";
                        string measured = row.Cells["colMeasured"].Value?.ToString() ?? "";
                        bool ok = string.Equals(row.Cells["colResult"].Value?.ToString(), "OK", StringComparison.OrdinalIgnoreCase);
                        if (!ok && failStep == 0)
                        {
                            failStep = no;
                            failText = name + " NG (" + measured + ")";
                        }
                        steps.Add(new Dictionary<string, object>
                        {
                            ["stepNo"] = no,
                            ["mode"] = name.Length > 20 ? name.Substring(0, 20) : name,
                            ["outcome"] = ok ? "PASS" : "FAIL",
                            ["text"] = spec,
                            ["mets"] = new[] { new Dictionary<string, string> { ["label"] = "ค่าวัด", ["unit"] = "", ["raw"] = measured } },
                        });
                        webSteps.Add(new Dictionary<string, object> { ["name"] = name, ["spec"] = spec, ["measured"] = measured, ["ok"] = ok });
                    }
                }

                string recipe = (cbStep?.SelectedItem as RecipeComboItem)?.RecipeName ?? "";
                string at = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz");
                _remoteLastRun = new Dictionary<string, object>
                {
                    ["at"] = at, ["sn"] = sn ?? "", ["result"] = isPass ? "PASS" : "FAIL", ["steps"] = webSteps,
                };

                if (remoteAgent == null) return;
                string empNo = !string.IsNullOrEmpty(verifiedOperatorId) ? verifiedOperatorId : UserSession.EmployeeId;
                remoteAgent.ReportTestRun(new Dictionary<string, object>
                {
                    ["startedAt"] = at,
                    ["endedAt"] = at,
                    ["sn"] = sn ?? "",
                    ["result"] = isPass ? "PASS" : "FAIL",
                    ["memoryName"] = recipe,
                    ["failStep"] = failStep,
                    ["failText"] = failText,
                    ["line"] = cbLines.SelectedItem?.ToString() ?? "",
                    ["station"] = cbStations.SelectedItem?.ToString() ?? "",
                    ["mo"] = cbMO.SelectedItem?.ToString() ?? "",
                    ["steps"] = steps,
                }, IsAutoMode ? "PLC" : "LOCAL", empNo);
            }
            catch (Exception ex)
            {
                SaveRemoteLog("ส่งผลเทสขึ้น server ไม่ได้: " + ex.Message);
            }
        }

        // ======================================================================
        // IThermistorHost (เรียกจาก thread ของ HTTPS server → Invoke เข้า UI thread)
        // ======================================================================

        public string QuickMode => _quickMode;
        public string QuickState => _quickState;

        private void UpdateQuickState()
        {
            _quickMode = cbManualAuto?.SelectedItem?.ToString() ?? "Manual";
            _quickState = (isSequenceRunning || _isProcessingPart) ? "Testing" : "Idle";
        }

        private Task<T> OnUiAsync<T>(Func<Task<T>> fn)
        {
            var tcs = new TaskCompletionSource<T>();
            if (IsDisposed || !IsHandleCreated)
            {
                tcs.SetException(new InvalidOperationException("โปรแกรมกำลังปิด"));
                return tcs.Task;
            }
            BeginInvoke(new Action(async () =>
            {
                try { tcs.SetResult(await fn()); }
                catch (Exception ex) { tcs.SetException(ex); }
            }));
            return tcs.Task;
        }

        private bool IsRemoteBusy => isSequenceRunning || _isProcessingPart;

        private ComboBox PopupCombo => this.Controls.Find("cbPopup", true).FirstOrDefault() as ComboBox;

        private TextBox[] MnBoxes => Enumerable.Range(1, 12).Select(i => this.Controls.Find($"txtMN{i}", true).FirstOrDefault() as TextBox).ToArray();

        public Task<Dictionary<string, object>> GetStatusAsync() => OnUiAsync(() =>
        {
            UpdateQuickState();
            var st = new Dictionary<string, object>
            {
                ["mode"] = _quickMode,
                ["state"] = _quickState,
                ["busy"] = IsRemoteBusy,
                ["connected"] = new Dictionary<string, object>
                {
                    ["plc"] = tcpClient != null && tcpClient.Connected && modbusMaster != null,
                    ["keyence"] = keyenceScanner != null && keyenceScanner.IsConnected,
                    ["dmm"] = winUsbHandle != IntPtr.Zero,
                },
                ["operator"] = string.IsNullOrEmpty(verifiedOperatorId) ? null : verifiedOperatorId,
                ["mes"] = new Dictionary<string, object>
                {
                    ["mode"] = cbMES.SelectedItem?.ToString() ?? "",
                    ["line"] = cbLines.SelectedItem?.ToString() ?? "",
                    ["station"] = cbStations.SelectedItem?.ToString() ?? "",
                    ["mo"] = cbMO.SelectedItem?.ToString() ?? "",
                    ["model"] = txtModel.Text.Trim(),
                    ["queue"] = _mesQueue.Count(q => !q.IsDone),
                },
                ["recipe"] = (cbStep?.SelectedItem as RecipeComboItem)?.RecipeName ?? "",
                ["lastRun"] = _remoteLastRun,
                ["shift"] = new Dictionary<string, object> { ["name"] = _shiftIsDay ? "เช้า" : "ดึก", ["ok"] = _shiftOkCount, ["ng"] = _shiftNgCount },
            };
            return Task.FromResult(st);
        });

        private Dictionary<string, object> ReadConfigValues()
        {
            var dmm = selectedDmmDevicePath ?? (cbThermistorUsb.SelectedItem as UsbDeviceItem)?.DevicePath ?? "";
            return new Dictionary<string, object>
            {
                ["plcIp"] = txtIP.Text.Trim(),
                ["plcPort"] = txtPort.Text.Trim(),
                ["plcSlave"] = (cbSlave.SelectedItem ?? cbSlave.Text)?.ToString() ?? "",
                ["mn"] = MnBoxes.Select(t => t?.Text.Trim() ?? "").ToArray(),
                ["keyenceIp"] = txtIPKeynce.Text.Trim(),
                ["keyencePort"] = txtPortKeynce.Text.Trim(),
                ["dmmDevice"] = dmm,
                ["mesMode"] = cbMES.SelectedItem?.ToString() ?? "",
                ["line"] = cbLines.SelectedItem?.ToString() ?? "",
                ["station"] = cbStations.SelectedItem?.ToString() ?? "",
                ["mo"] = cbMO.SelectedItem?.ToString() ?? "",
                ["mesDelaySec"] = numMesDelay.Value.ToString(CultureInfo.InvariantCulture),
                ["scanMode"] = cbManualAuto.SelectedItem?.ToString() ?? "",
                ["popup"] = PopupCombo?.SelectedItem?.ToString() ?? "",
                ["recipeId"] = (cbStep?.SelectedItem as RecipeComboItem)?.RecipeId ?? "",
            };
        }

        public Task<Dictionary<string, object>> GetConfigAsync() => OnUiAsync(() =>
        {
            var lines = lineStationMap.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
            var options = new Dictionary<string, object>
            {
                ["plcSlaves"] = cbSlave.Items.Cast<object>().Select(x => x.ToString()).ToArray(),
                ["dmmDevices"] = cbThermistorUsb.Items.OfType<UsbDeviceItem>().Select(d => new Dictionary<string, string> { ["id"] = d.DevicePath, ["name"] = d.ToString() }).ToArray(),
                ["mesModes"] = cbMES.Items.Cast<object>().Select(x => x.ToString()).ToArray(),
                ["scanModes"] = cbManualAuto.Items.Cast<object>().Select(x => x.ToString()).ToArray(),
                ["popups"] = PopupCombo != null ? PopupCombo.Items.Cast<object>().Select(x => x.ToString()).ToArray() : new[] { "Popup", "No Popup" },
                ["recipes"] = cbStep != null ? cbStep.Items.OfType<RecipeComboItem>().Select(r => new Dictionary<string, string> { ["id"] = r.RecipeId, ["name"] = r.RecipeName }).ToArray() : new Dictionary<string, string>[0],
                ["lines"] = lines,
                ["stationsByLine"] = lineStationMap.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray()),
                ["mos"] = cbMO.Items.Cast<object>().Select(x => x.ToString()).Select(mo =>
                {
                    string model;
                    moModelMap.TryGetValue(mo, out model);
                    return new Dictionary<string, string> { ["mo"] = mo, ["model"] = model ?? "" };
                }).ToArray(),
            };
            return Task.FromResult(new Dictionary<string, object> { ["values"] = ReadConfigValues(), ["options"] = options, ["busy"] = IsRemoteBusy });
        });

        static string JsonText(JsonElement e) =>
            e.ValueKind == JsonValueKind.String ? (e.GetString() ?? "").Trim() : e.ValueKind == JsonValueKind.Null ? "" : e.ToString().Trim();

        static bool IsIPv4(string s)
        {
            IPAddress ip;
            return IPAddress.TryParse(s, out ip) && ip.AddressFamily == AddressFamily.InterNetwork && s.Count(c => c == '.') == 3;
        }

        static bool IsPort(string s)
        {
            int p;
            return int.TryParse(s, out p) && p > 0 && p < 65536;
        }

        static bool SelectItem(ComboBox cb, string value)
        {
            foreach (var it in cb.Items)
            {
                if (string.Equals(it.ToString(), value, StringComparison.OrdinalIgnoreCase))
                {
                    cb.SelectedItem = it;
                    return true;
                }
            }
            return false;
        }

        public Task<ConfigApplyResult> ApplyConfigAsync(Dictionary<string, JsonElement> values, string who) => OnUiAsync(async () =>
        {
            if (IsRemoteBusy) throw new StationBusyException("กำลังทดสอบ — แก้ค่าได้เมื่อเครื่องว่าง");
            var r = new ConfigApplyResult();
            var before = ReadConfigValues();
            bool needPlc = false, needKeyence = false, needDmm = false, lineStationChanged = false;

            string Get(string k) => values.ContainsKey(k) ? JsonText(values[k]) : null;

            // ---- PLC ----
            var plcIp = Get("plcIp");
            if (plcIp != null) { if (IsIPv4(plcIp)) { txtIP.Text = plcIp; needPlc = true; r.Applied.Add("plcIp"); } else r.Error("plcIp", "IP ไม่ถูกต้อง เช่น 192.168.1.30"); }
            var plcPort = Get("plcPort");
            if (plcPort != null) { if (IsPort(plcPort)) { txtPort.Text = plcPort; needPlc = true; r.Applied.Add("plcPort"); } else r.Error("plcPort", "port ต้องเป็น 1-65535"); }
            var slave = Get("plcSlave");
            if (slave != null) { if (SelectItem(cbSlave, slave)) { needPlc = true; r.Applied.Add("plcSlave"); } else r.Error("plcSlave", "ไม่มี Slave ID นี้"); }

            if (values.ContainsKey("mn"))
            {
                var e = values["mn"];
                var boxes = MnBoxes;
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 12) r.Error("mn", "ต้องส่งครบ 12 ช่อง");
                else
                {
                    var list = e.EnumerateArray().Select(JsonText).ToArray();
                    var bad = list.Select((v, i) => new { v, i }).FirstOrDefault(x => x.v.Length > 0 && !TryParseDeltaAddress(x.v, out ushort _, out string _));
                    if (bad != null) r.Error("mn", $"MN{bad.i + 1}: ที่อยู่ \"{bad.v}\" ไม่ถูกต้อง (เช่น M3000, D100)");
                    else
                    {
                        for (int i = 0; i < 12; i++) if (boxes[i] != null) boxes[i].Text = list[i];
                        SaveMNAddresses();
                        r.Applied.Add("mn");
                    }
                }
            }

            // ---- Keyence ----
            var kIp = Get("keyenceIp");
            if (kIp != null) { if (IsIPv4(kIp)) { txtIPKeynce.Text = kIp; needKeyence = true; r.Applied.Add("keyenceIp"); } else r.Error("keyenceIp", "IP ไม่ถูกต้อง"); }
            var kPort = Get("keyencePort");
            if (kPort != null) { if (IsPort(kPort)) { txtPortKeynce.Text = kPort; needKeyence = true; r.Applied.Add("keyencePort"); } else r.Error("keyencePort", "port ต้องเป็น 1-65535"); }

            // ---- DMM ----
            var dmm = Get("dmmDevice");
            if (dmm != null)
            {
                var item = cbThermistorUsb.Items.OfType<UsbDeviceItem>().FirstOrDefault(d => string.Equals(d.DevicePath, dmm, StringComparison.OrdinalIgnoreCase));
                if (item == null) r.Error("dmmDevice", "ไม่พบอุปกรณ์ USB นี้ที่เครื่อง (กด Refresh ที่เครื่องแล้วอ่านค่าใหม่)");
                else { cbThermistorUsb.SelectedItem = item; selectedDmmDevicePath = item.DevicePath; needDmm = true; r.Applied.Add("dmmDevice"); }
            }

            // ---- MES (Line → Station → MO ตามลำดับ) ----
            var mesMode = Get("mesMode");
            if (mesMode != null) { if (SelectItem(cbMES, mesMode)) r.Applied.Add("mesMode"); else r.Error("mesMode", "ต้องเป็น MES / No MES"); }
            var line = Get("line");
            if (line != null)
            {
                if (!lineStationMap.ContainsKey(line)) r.Error("line", "ไม่มี Line นี้ใน MES");
                else if (!string.Equals(cbLines.SelectedItem?.ToString(), line, StringComparison.OrdinalIgnoreCase))
                {
                    SelectItem(cbLines, line);                    // เหมือนเลือกที่หน้าเครื่อง (ล้างผลตรวจพนักงาน + โหลด MO)
                    await LoadMoListBySelectedLineAsync(line);    // รอให้รายการ MO ของ Line ใหม่มาก่อนเลือก MO
                    lineStationChanged = true;
                    r.Applied.Add("line");
                }
            }
            var station = Get("station");
            if (station != null)
            {
                if (station.Length == 0) { cbStations.SelectedIndex = -1; lineStationChanged = true; r.Applied.Add("station"); }
                else if (SelectItem(cbStations, station)) { lineStationChanged = true; r.Applied.Add("station"); }
                else r.Error("station", "ไม่มี Station นี้ใน Line ที่เลือก");
            }
            var mo = Get("mo");
            if (mo != null)
            {
                if (mo.Length == 0) { cbMO.SelectedIndex = -1; r.Applied.Add("mo"); }
                else if (SelectItem(cbMO, mo)) r.Applied.Add("mo");
                else r.Error("mo", "ไม่มี MO นี้ใน Line ที่เลือก (รายการ MO ของเครื่องยังไม่อัปเดต — ลองใหม่อีกครั้ง)");
            }
            var delay = Get("mesDelaySec");
            if (delay != null)
            {
                decimal d;
                if (decimal.TryParse(delay, NumberStyles.Number, CultureInfo.InvariantCulture, out d) && d >= numMesDelay.Minimum && d <= numMesDelay.Maximum)
                {
                    numMesDelay.Value = d; // ValueChanged บันทึก mes_delay.cfg เอง
                    r.Applied.Add("mesDelaySec");
                }
                else r.Error("mesDelaySec", $"ต้องเป็นตัวเลข {numMesDelay.Minimum}-{numMesDelay.Maximum} วินาที");
            }

            // ---- การทดสอบ ----
            var scan = Get("scanMode");
            if (scan != null) { if (SelectItem(cbManualAuto, scan)) r.Applied.Add("scanMode"); else r.Error("scanMode", "ต้องเป็น Manual / Auto"); }
            var popup = Get("popup");
            if (popup != null) { if (PopupCombo != null && SelectItem(PopupCombo, popup)) r.Applied.Add("popup"); else r.Error("popup", "ต้องเป็น Popup / No Popup"); }
            var recipeId = Get("recipeId");
            if (recipeId != null)
            {
                var rec = cbStep?.Items.OfType<RecipeComboItem>().FirstOrDefault(x => string.Equals(x.RecipeId, recipeId, StringComparison.OrdinalIgnoreCase));
                if (rec == null) r.Error("recipeId", "ไม่มี Step นี้ (กด Refresh Step ที่เครื่อง)");
                else { cbStep.SelectedItem = rec; r.Applied.Add("recipeId"); }
            }

            foreach (var k in values.Keys.Where(k => !RemoteLabels.ContainsKey(k))) r.Error(k, "ไม่รู้จักค่านี้");

            // ---- บันทึก + ต่อใหม่ ----
            if (needPlc)
            {
                SaveModbusSettings();
                StopRealtimePolling();
                DisconnectPLC();
                ResetAllPanelsToGray();
                UpdatePlcStatusIndicator(false);
                btConnectPLC.Text = "Connect";
                btConnectPLC.BackColor = ThemePrimary;
                SetPlcControlsEnabled(true);
                isPlcConnectWanted = true;
                var _ = ConnectPlcAsync(isSilent: true);
            }
            if (needKeyence)
            {
                SaveKeyenceSettings();
                DisconnectKeyence();
                isKeyenceConnectWanted = true;
                var _ = ConnectKeyenceAsync(isSilent: true);
            }
            if (needDmm)
            {
                SaveThermistorSettings();
                isDmmConnectWanted = true;
                var _ = Task.Run(() =>
                {
                    CloseUsbHandles();
                    EnsureDmmConnected(); // ไม่ได้ = Monitor ต่อให้เองภายหลัง
                });
            }
            if (lineStationChanged) SaveLastSelectedLineAndStation();
            ApplySettingLock();
            UpdateQuickState();

            var after = ReadConfigValues();
            foreach (var k in r.Applied)
            {
                string Show(object v) => v is string[] arr ? string.Join(",", arr) : v?.ToString() ?? "";
                var o = Show(before.ContainsKey(k) ? before[k] : null);
                var n = Show(after.ContainsKey(k) ? after[k] : null);
                if (o == n) continue;
                SaveRemoteLog($"Dashboard แก้ {RemoteLabels[k]}: {o} → {n} โดย {who}");
                remoteAgent?.ReportConfigChange(k, RemoteLabels[k], o, n, who);
            }
            return r;
        });
    }
}
