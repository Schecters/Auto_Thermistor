using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Themister_Real.Remote
{
    /// <summary>กำลังทดสอบ → แก้ค่าตั้งไม่ได้ (ตอบ 409)</summary>
    public sealed class StationBusyException : Exception
    {
        public StationBusyException(string message) : base(message) { }
    }

    public sealed class ConfigApplyResult
    {
        public List<string> Applied = new List<string>();
        public List<Dictionary<string, string>> Errors = new List<Dictionary<string, string>>();

        public void Error(string key, string message) =>
            Errors.Add(new Dictionary<string, string> { ["key"] = key, ["error"] = message });
    }

    /// <summary>สิ่งที่หน้าทดสอบ (Form2) ให้ agent ใช้ — ทุกเมธอดต้องปลอดภัยเมื่อเรียกจาก thread อื่น (Form2 Invoke เข้า UI thread เอง)</summary>
    public interface IThermistorHost
    {
        /// <summary>สถานะ: mode, state, busy, connected{plc,keyence,dmm}, operator, mes{...}, recipe, lastRun, shift</summary>
        Task<Dictionary<string, object>> GetStatusAsync();
        /// <summary>{ values, options, busy }</summary>
        Task<Dictionary<string, object>> GetConfigAsync();
        /// <summary>ตั้งค่าตามที่ส่งมา (เฉพาะ key ที่มี) — กำลังทดสอบ = StationBusyException</summary>
        Task<ConfigApplyResult> ApplyConfigAsync(Dictionary<string, JsonElement> values, string who);
        /// <summary>ค่าที่ใช้ใน heartbeat (อ่านเร็ว ไม่ต้องรอ UI)</summary>
        string QuickMode { get; }
        string QuickState { get; }
    }

    /// <summary>
    /// ตัวเชื่อมกับ Automation Dashboard (หน้า Test Config) — แบบเดียวกับ Chroma Station
    ///  - HTTPS port (ค่าเริ่ม 8444) ให้ Dashboard ต่อเข้ามา: GET /api/v1/status, GET|PUT /api/v1/config (ต้องมี X-Api-Key)
    ///  - ส่ง heartbeat (IP / ชื่อ / Line) + ผลเทส ขึ้น server (ServerLink)
    ///  - IP ของเครื่องเปลี่ยน (DHCP) → แจ้ง server ทันที
    /// </summary>
    public sealed class RemoteAgent : IDisposable
    {
        public static readonly string Version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

        readonly IThermistorHost host;
        readonly Action<string> log;
        MiniHttpsServer server;
        string lastIp;

        public RemoteAgent(IThermistorHost host, Action<string> log)
        {
            this.host = host;
            this.log = log;
            Settings = RemoteSettings.Load();
            Link = new ServerLink(() => Settings, HeartbeatBody, log, OnPinLearned);
        }

        public RemoteSettings Settings { get; private set; }
        public ServerLink Link { get; }
        public X509Certificate2 Certificate { get; private set; }
        public string CertSha256 { get; private set; }
        /// <summary>เปิด HTTPS ไม่ได้ (port ถูกใช้ / cert เสีย) — แสดงในหน้าตั้งค่า</summary>
        public string ApiError { get; private set; }
        public bool ApiRunning => server != null && ApiError == null;

        /// <summary>IP ที่ใช้ต่อ server (Dashboard ต่อกลับมาที่ IP นี้)</summary>
        public string CurrentIp => lastIp ?? (lastIp = StationCert.RouteIPv4(Settings.ServerUrl)?.ToString());

        public event Action Changed;

        public void Start()
        {
            try
            {
                Certificate = StationCert.LoadOrCreate(Settings, log);
                CertSha256 = StationCert.Fingerprint(Certificate);
            }
            catch (Exception e)
            {
                ApiError = "สร้าง / อ่าน certificate ไม่ได้: " + e.Message;
                log?.Invoke(ApiError);
            }
            RestartApi();
            Link.Changed += () => Changed?.Invoke();
            Link.Start();
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
            Link.HeartbeatNow();
        }

        void RestartApi()
        {
            server?.Dispose();
            server = null;
            if (!Settings.Enabled || Certificate == null) return;
            try
            {
                server = new MiniHttpsServer(Certificate, HandleAsync, log);
                server.Start(Settings.HttpsPort);
                ApiError = null;
                log?.Invoke("เปิด HTTPS ให้ Dashboard ที่ port " + Settings.HttpsPort + " (SHA-256 " + CertSha256 + ")");
            }
            catch (Exception e)
            {
                ApiError = "เปิด port " + Settings.HttpsPort + " ไม่ได้: " + e.Message;
                log?.Invoke(ApiError);
                server = null;
            }
            Changed?.Invoke();
        }

        /// <summary>บันทึกค่าตั้งจากหน้า Dashboard ของโปรแกรม (apiKey = null → ใช้ key เดิม)</summary>
        public void ApplySettings(RemoteSettings next, string apiKey)
        {
            var restartApi = next.HttpsPort != Settings.HttpsPort || next.Enabled != Settings.Enabled;
            next.CertPasswordProtected = Settings.CertPasswordProtected;
            next.ApiKeyProtected = Settings.ApiKeyProtected;
            if (apiKey != null) next.ApiKey = apiKey;
            if (next.ServerUrl != Settings.ServerUrl) lastIp = null;
            next.Save();
            Settings = next;
            if (restartApi) RestartApi();
            Link.HeartbeatNow(); // ชื่อ / Line / port อาจเปลี่ยน → แจ้ง server ทันที
            Changed?.Invoke();
        }

        void OnPinLearned(string sha)
        {
            var s = Settings.Clone();
            s.ServerCertSha256 = sha;
            s.Save();
            Settings = s;
            Changed?.Invoke();
        }

        void OnAddressChanged(object sender, EventArgs e)
        {
            var ip = StationCert.RouteIPv4(Settings.ServerUrl)?.ToString();
            if (ip == lastIp) return;
            log?.Invoke("IP ของเครื่องเปลี่ยน " + (lastIp ?? "-") + " → " + (ip ?? "-") + " — แจ้ง server");
            lastIp = ip;
            Link.HeartbeatNow();
            Changed?.Invoke();
        }

        object HeartbeatBody()
        {
            lastIp = StationCert.RouteIPv4(Settings.ServerUrl)?.ToString();
            return new Dictionary<string, object>
            {
                ["kind"] = "thermistor",
                ["version"] = Version,
                ["ip"] = lastIp,
                ["port"] = Settings.HttpsPort,
                ["name"] = Settings.Name,
                ["line"] = Settings.Line,
                ["heartbeatSec"] = Settings.HeartbeatMinutesClamped * 60,
                ["mode"] = host.QuickMode,
                ["state"] = host.QuickState,
                ["outboxPending"] = Link.Pending,
            };
        }

        /// <summary>ผลเทส 1 ชิ้น → server (หน้า ประวัติ / สรุป)</summary>
        public void ReportTestRun(object run, string source, string employeeId) => Link.Enqueue("test_run", source, employeeId, run);

        /// <summary>ค่าตั้งเปลี่ยน → server (ประวัติการแก้)</summary>
        public void ReportConfigChange(string key, string label, string oldValue, string newValue, string who) =>
            Link.Enqueue("config_change", "WEB", who, new { path = key, label, oldValue, newValue });

        // ======================================================================
        // HTTPS API (Dashboard → เครื่องนี้)
        // ======================================================================

        async Task<HttpResponseData> HandleAsync(HttpRequestData req)
        {
            var key = Settings.ApiKey;
            if (string.IsNullOrEmpty(key)) return HttpResponseData.Error(401, "ยังไม่ได้ใส่ API key ที่เครื่อง (ปุ่ม Dashboard)");
            if (!SameKey(key, req.Header("X-Api-Key"))) return HttpResponseData.Error(401, "X-Api-Key ไม่ถูกต้อง");

            var path = req.Path.TrimEnd('/');
            if (req.Method == "GET" && path == "/api/v1/status")
            {
                var st = await host.GetStatusAsync().ConfigureAwait(false);
                st["kind"] = "thermistor";
                st["stationId"] = Settings.StationId;
                st["name"] = Settings.Name;
                st["line"] = Settings.Line;
                st["ip"] = CurrentIp;
                st["port"] = Settings.HttpsPort;
                st["version"] = Version;
                st["heartbeatSec"] = Settings.HeartbeatMinutesClamped * 60;
                st["outboxPending"] = Link.Pending;
                var conn = st.ContainsKey("connected") ? st["connected"] as Dictionary<string, object> : null;
                if (conn != null) conn["server"] = Link.Online;
                return HttpResponseData.Ok(JsonSerializer.Serialize(st));
            }
            if (req.Method == "GET" && path == "/api/v1/config")
                return HttpResponseData.Ok(JsonSerializer.Serialize(await host.GetConfigAsync().ConfigureAwait(false)));
            if (req.Method == "PUT" && path == "/api/v1/config")
            {
                Dictionary<string, JsonElement> body;
                try
                {
                    body = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(req.BodyText);
                }
                catch (JsonException)
                {
                    return HttpResponseData.Error(400, "JSON ไม่ถูกต้อง");
                }
                if (body == null || body.Count == 0) return HttpResponseData.Error(400, "ไม่มีค่าที่จะตั้ง");
                var who = Who(req);
                try
                {
                    var r = await host.ApplyConfigAsync(body, req.Header("X-User") ?? "").ConfigureAwait(false);
                    var cfg = await host.GetConfigAsync().ConfigureAwait(false);
                    log?.Invoke("Dashboard ตั้งค่า " + string.Join(", ", r.Applied) + " โดย " + who + (r.Errors.Count > 0 ? " (ไม่ผ่าน " + r.Errors.Count + ")" : ""));
                    return HttpResponseData.Ok(JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["ok"] = r.Errors.Count == 0,
                        ["applied"] = r.Applied,
                        ["errors"] = r.Errors,
                        ["values"] = cfg.ContainsKey("values") ? cfg["values"] : null,
                    }));
                }
                catch (StationBusyException e)
                {
                    return HttpResponseData.Error(409, e.Message);
                }
            }
            return HttpResponseData.Error(404, "ไม่มีคำสั่งนี้");
        }

        static string Who(HttpRequestData req)
        {
            var id = req.Header("X-User") ?? "";
            var name = req.Header("X-User-Name");
            try { name = name != null ? Uri.UnescapeDataString(name) : null; } catch { }
            return string.IsNullOrEmpty(name) ? id : id + " (" + name + ")";
        }

        static bool SameKey(string a, string b)
        {
            if (b == null) return false;
            using (var sha = SHA256.Create())
            {
                var x = sha.ComputeHash(Encoding.UTF8.GetBytes(a));
                var y = sha.ComputeHash(Encoding.UTF8.GetBytes(b));
                var diff = 0;
                for (var i = 0; i < x.Length; i++) diff |= x[i] ^ y[i];
                return diff == 0;
            }
        }

        public void Dispose()
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            server?.Dispose();
            Link.Dispose();
        }
    }
}
