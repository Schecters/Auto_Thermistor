using System;
using System.Drawing;
using System.Windows.Forms;

namespace Themister_Real.Remote
{
    /// <summary>
    /// หน้าตั้งค่าการเชื่อม Automation Dashboard (หน้า Test Config) — เปิดจากปุ่ม "Dashboard" บนแถบหัว (ต้องปลดล็อก Setting ก่อน)
    /// ค่าที่ได้ตอนลงทะเบียนเครื่องที่ Dashboard: Station ID (ตัวเลข) + API key
    /// </summary>
    public sealed class RemoteSettingsForm : Form
    {
        readonly RemoteAgent agent;
        readonly CheckBox enabled = new CheckBox { Text = "เปิดการเชื่อม Dashboard", AutoSize = true };
        readonly TextBox stationId = new TextBox { Width = 120 };
        readonly TextBox apiKey = new TextBox { Width = 360, UseSystemPasswordChar = true };
        readonly TextBox serverUrl = new TextBox { Width = 360 };
        readonly TextBox serverSha = new TextBox { Width = 360 };
        readonly TextBox name = new TextBox { Width = 240 };
        readonly TextBox line = new TextBox { Width = 240 };
        readonly NumericUpDown heartbeat = new NumericUpDown { Minimum = 1, Maximum = 10, Width = 70 };
        readonly NumericUpDown port = new NumericUpDown { Minimum = 1, Maximum = 65535, Width = 90 };
        readonly TextBox myIp = new TextBox { Width = 240, ReadOnly = true };
        readonly TextBox mySha = new TextBox { Width = 360, ReadOnly = true, Font = new Font("Consolas", 9f) };
        readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(560, 0) };

        public RemoteSettingsForm(RemoteAgent agent)
        {
            this.agent = agent;
            Text = "Dashboard (Test Config) — ตั้งค่าการเชื่อม";
            Font = new Font("Segoe UI", 9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            void Row(string label, Control c, string hint = null)
            {
                t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3) });
                if (hint == null)
                {
                    t.Controls.Add(c);
                    return;
                }
                var p = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(0) };
                p.Controls.Add(c);
                p.Controls.Add(new Label { Text = hint, AutoSize = true, ForeColor = Color.Gray, MaximumSize = new Size(420, 0), Font = new Font("Segoe UI", 8.5f) });
                t.Controls.Add(p);
            }

            var copy = new Button { Text = "คัดลอก", AutoSize = true };
            copy.Click += (s, e) => { if (mySha.Text.Length > 0) Clipboard.SetText(mySha.Text); };
            var shaRow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0) };
            shaRow.Controls.Add(mySha);
            shaRow.Controls.Add(copy);

            Row("", enabled);
            Row("Station ID", stationId, "ตัวเลขที่ Dashboard แสดงตอนลงทะเบียน (\"Station ID = 2\") — ใส่ชื่อเครื่องไม่ได้");
            Row("API key", apiKey, "เว้นว่าง = ใช้ key เดิม");
            Row("Server URL", serverUrl);
            Row("Server cert SHA-256", serverSha, "เว้นว่างได้ — โปรแกรมดึงจาก server เอง (ตรวจลายเซ็นด้วย API key)");
            Row("ชื่อเครื่อง", name, "Dashboard ใช้ชื่อนี้ตาม");
            Row("Line", line, "Dashboard จัดกลุ่มเครื่องตาม Line นี้");
            Row("ส่งสถานะทุก (นาที)", heartbeat, "1-10 นาที · IP เปลี่ยน / กดบันทึก = ส่งทันที");
            Row("HTTPS port", port, "ค่าเริ่ม 8444 — ต้องเปิด Windows Firewall ขาเข้า port นี้");
            Row("IP เครื่องนี้ (อัตโนมัติ)", myIp, "IP ของการ์ดที่ต่อ server — DHCP เปลี่ยน IP แล้ว Dashboard ตามเอง");
            Row("SHA-256 เครื่องนี้", shaRow, "ตอนลงทะเบียน (ตรวจเครื่อง) ที่ Dashboard ต้องตรงกับค่านี้ทุกตัว");
            Row("สถานะ", status);

            var save = new Button { Text = "บันทึก", AutoSize = true, BackColor = Color.FromArgb(0, 94, 184), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
            var cancel = new Button { Text = "ปิด", AutoSize = true, DialogResult = DialogResult.Cancel };
            save.Click += (s, e) => Save();
            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Bottom };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(save);

            var root = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown };
            root.Controls.Add(t);
            root.Controls.Add(buttons);
            Controls.Add(root);
            CancelButton = cancel;

            LoadValues();
            agent.Changed += OnAgentChanged;
            FormClosed += (s, e) => agent.Changed -= OnAgentChanged;
        }

        void OnAgentChanged()
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(RefreshStatus));
        }

        void LoadValues()
        {
            var s = agent.Settings;
            enabled.Checked = s.Enabled;
            stationId.Text = s.StationId;
            apiKey.Text = "";
            apiKey.PlaceholderTextSafe(string.IsNullOrEmpty(s.ApiKey) ? "(ยังไม่ได้ใส่)" : "(มี key แล้ว)");
            serverUrl.Text = s.ServerUrl;
            serverSha.Text = s.ServerCertSha256;
            name.Text = s.Name;
            line.Text = s.Line;
            heartbeat.Value = s.HeartbeatMinutesClamped;
            port.Value = Math.Max(1, Math.Min(65535, s.HttpsPort));
            RefreshStatus();
        }

        void RefreshStatus()
        {
            myIp.Text = (agent.CurrentIp ?? "(หาไม่ได้)") + " : " + agent.Settings.HttpsPort;
            mySha.Text = agent.CertSha256 ?? "";
            var link = agent.Link;
            var parts = new System.Collections.Generic.List<string>();
            parts.Add(agent.ApiError ?? (agent.ApiRunning ? "เปิด HTTPS อยู่ที่ port " + agent.Settings.HttpsPort : "ปิดการเชื่อม Dashboard"));
            parts.Add(link.Online ? "ติดต่อ server ได้ (ล่าสุด " + link.LastSuccess?.ToString("HH:mm:ss") + ")" : "ยังติดต่อ server ไม่ได้" + (link.LastError != null ? ": " + link.LastError : ""));
            if (link.Pending > 0) parts.Add("ผลเทสรอส่ง " + link.Pending + " รายการ");
            status.Text = string.Join("\n", parts);
            status.ForeColor = agent.ApiError != null || (!link.Online && link.LastError != null) ? Color.Crimson : Color.ForestGreen;
        }

        void Save()
        {
            var id = stationId.Text.Trim();
            if (id.Length > 0 && !RemoteSettings.IsStationIdValid(id))
            {
                MessageBox.Show(this, "Station ID ต้องเป็นตัวเลขที่ได้จาก Dashboard ตอนลงทะเบียน", "Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Uri u;
            var url = serverUrl.Text.Trim().TrimEnd('/');
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "https" && u.Scheme != "http"))
            {
                MessageBox.Show(this, "Server URL ไม่ถูกต้อง เช่น https://10.204.206.1:5173", "Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var sha = StationCert.NormalizeFingerprint(serverSha.Text);
            if (sha.Length != 0 && sha.Length != 64)
            {
                MessageBox.Show(this, "Server cert SHA-256 ต้องเป็นเลขฐาน 16 จำนวน 64 ตัว (หรือเว้นว่าง)", "Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            var next = agent.Settings.Clone();
            next.Enabled = enabled.Checked;
            next.StationId = id;
            next.ServerUrl = url;
            next.ServerCertSha256 = sha;
            next.Name = name.Text.Trim().Length > 0 ? name.Text.Trim() : Environment.MachineName;
            next.Line = line.Text.Trim();
            next.HeartbeatMinutes = (int)heartbeat.Value;
            next.HttpsPort = (int)port.Value;
            try
            {
                agent.ApplySettings(next, apiKey.Text.Trim().Length > 0 ? apiKey.Text.Trim() : null);
                LoadValues();
                MessageBox.Show(this, "บันทึกแล้ว — แจ้ง server ทันที", "Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception e)
            {
                MessageBox.Show(this, "บันทึกไม่ได้: " + e.Message, "Dashboard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    static class TextBoxExt
    {
        const int EM_SETCUEBANNER = 0x1501;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        /// <summary>.NET Framework ไม่มี PlaceholderText — ใช้ cue banner ของ Windows แทน</summary>
        public static void PlaceholderTextSafe(this TextBox box, string text)
        {
            if (box.IsHandleCreated) SendMessage(box.Handle, EM_SETCUEBANNER, IntPtr.Zero, text);
            else box.HandleCreated += (s, e) => SendMessage(box.Handle, EM_SETCUEBANNER, IntPtr.Zero, text);
        }
    }
}
