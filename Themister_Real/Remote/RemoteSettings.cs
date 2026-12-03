using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Themister_Real.Remote
{
    /// <summary>
    /// ค่าตั้งการเชื่อมกับ Automation Dashboard (หน้า Test Config) — เก็บที่ C:\ProgramData\ThermistorStation\remote.json
    /// API key / รหัส PFX เข้ารหัสด้วย DPAPI (ผูกกับเครื่องนี้) — ย้ายไฟล์ไปเครื่องอื่นต้องใส่ key ใหม่
    /// </summary>
    public sealed class RemoteSettings
    {
        public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ThermistorStation");
        static readonly string FilePath = Path.Combine(Folder, "remote.json");
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ThermistorStation.v1");

        static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        /// <summary>เปิด / ปิดการเชื่อม Dashboard ทั้งหมด (ปิด = ไม่เปิด port ไม่ส่งข้อมูล)</summary>
        public bool Enabled { get; set; } = true;
        /// <summary>เลข id ที่ Dashboard ให้ตอนลงทะเบียน (ส่งเป็น X-Station-Id)</summary>
        public string StationId { get; set; } = "";
        public string ServerUrl { get; set; } = "https://10.204.206.1:5173";
        /// <summary>SHA-256 ของ certificate หน้าเว็บ (pin) — ว่าง = ดึงจาก server เองแบบตรวจลายเซ็น</summary>
        public string ServerCertSha256 { get; set; } = "";
        public int HttpsPort { get; set; } = 8444;
        public string Name { get; set; } = Environment.MachineName;
        public string Line { get; set; } = "";
        /// <summary>ส่ง heartbeat (IP / ชื่อ / Line / สถานะ) ทุกกี่นาที — 1 ถึง 10</summary>
        public int HeartbeatMinutes { get; set; } = 5;

        public string ApiKeyProtected { get; set; }
        public string CertPasswordProtected { get; set; }

        [JsonIgnore]
        public string ApiKey
        {
            get { return Unprotect(ApiKeyProtected); }
            set { ApiKeyProtected = Protect(value); }
        }

        [JsonIgnore]
        public string CertPassword
        {
            get { return Unprotect(CertPasswordProtected); }
            set { CertPasswordProtected = Protect(value); }
        }

        [JsonIgnore]
        public int HeartbeatMinutesClamped => Math.Max(1, Math.Min(10, HeartbeatMinutes));

        public static RemoteSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = JsonSerializer.Deserialize<RemoteSettings>(File.ReadAllText(FilePath, Encoding.UTF8), Json);
                    if (s != null) return s;
                }
            }
            catch
            {
                // ไฟล์เสีย → ใช้ค่าเริ่มต้น (ไม่ทับไฟล์เดิมจนกว่าจะกดบันทึก)
            }
            return new RemoteSettings();
        }

        public void Save()
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json), Encoding.UTF8);
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }

        public RemoteSettings Clone() => JsonSerializer.Deserialize<RemoteSettings>(JsonSerializer.Serialize(this, Json), Json);

        public static bool IsStationIdValid(string id)
        {
            long n;
            return long.TryParse((id ?? "").Trim(), out n) && n > 0;
        }

        static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return null;
            var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.LocalMachine);
            return Convert.ToBase64String(data);
        }

        static string Unprotect(string b64)
        {
            if (string.IsNullOrEmpty(b64)) return "";
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(b64), Entropy, DataProtectionScope.LocalMachine));
            }
            catch
            {
                return "";
            }
        }
    }
}
