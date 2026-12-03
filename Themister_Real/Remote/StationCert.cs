using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Themister_Real.Remote
{
    /// <summary>
    /// certificate ของเครื่องนี้ (HTTPS port ที่ Dashboard ต่อเข้ามา) — self-signed อายุ 10 ปี สร้างครั้งแรกแล้วใช้ตัวเดิมตลอด
    /// Dashboard pin SHA-256 ของ cert นี้ตอนลงทะเบียน → IP เปลี่ยนไม่กระทบ (ไม่ได้ตรวจชื่อ / IP ใน cert)
    /// </summary>
    public static class StationCert
    {
        public static readonly string PfxPath = Path.Combine(RemoteSettings.Folder, "station.pfx");

        public static X509Certificate2 LoadOrCreate(RemoteSettings settings, Action<string> log)
        {
            var pwd = settings.CertPassword;
            if (File.Exists(PfxPath) && !string.IsNullOrEmpty(pwd))
            {
                try
                {
                    return new X509Certificate2(PfxPath, pwd, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
                }
                catch (Exception e)
                {
                    log?.Invoke("อ่าน certificate เดิมไม่ได้ (" + e.Message + ") — สร้างใหม่ ต้องลงทะเบียนที่ Dashboard ใหม่ (ตรวจเครื่อง)");
                }
            }

            using (var rsa = RSA.Create(2048))
            {
                var req = new CertificateRequest("CN=ThermistorStation-" + Environment.MachineName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
                req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // server auth
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(Environment.MachineName);
                foreach (var ip in LocalIPv4()) san.AddIpAddress(ip);
                req.CertificateExtensions.Add(san.Build());

                var now = DateTimeOffset.UtcNow;
                using (var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10)))
                {
                    pwd = Convert.ToBase64String(Guid.NewGuid().ToByteArray()) + Convert.ToBase64String(Guid.NewGuid().ToByteArray());
                    var pfx = cert.Export(X509ContentType.Pfx, pwd);
                    Directory.CreateDirectory(RemoteSettings.Folder);
                    File.WriteAllBytes(PfxPath, pfx);
                    settings.CertPassword = pwd;
                    settings.Save();
                    var loaded = new X509Certificate2(pfx, pwd, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
                    log?.Invoke("สร้าง certificate ใหม่ SHA-256 " + Fingerprint(loaded));
                    return loaded;
                }
            }
        }

        /// <summary>SHA-256 ของทั้งใบ (ตัวพิมพ์ใหญ่ ไม่มี :) — ตรงกับที่ Dashboard แสดงตอน "ตรวจเครื่อง"</summary>
        public static string Fingerprint(X509Certificate cert)
        {
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", "");
            }
        }

        public static string NormalizeFingerprint(string fp) => new string((fp ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

        /// <summary>
        /// IP ของการ์ดแลนที่ใช้ต่อไปหา server จริง (คอมมีหลายการ์ด เช่น WiFi โรงงาน + LAN ไป PLC 192.168.1.x)
        /// UDP Connect แค่ให้ Windows เลือก route — ไม่ส่งข้อมูลออกไป / หาไม่ได้ = IPv4 ใบแรก
        /// </summary>
        public static IPAddress RouteIPv4(string serverUrl)
        {
            try
            {
                Uri u;
                if (Uri.TryCreate(serverUrl, UriKind.Absolute, out u))
                {
                    IPAddress target;
                    if (!IPAddress.TryParse(u.Host, out target))
                        target = Dns.GetHostAddresses(u.Host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (target != null)
                    {
                        using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                        {
                            s.Connect(target, 9);
                            var ep = s.LocalEndPoint as IPEndPoint;
                            if (ep != null && !IPAddress.Any.Equals(ep.Address)) return ep.Address;
                        }
                    }
                }
            }
            catch
            {
                // ไม่มี route / DNS ไม่ได้ → ใช้ใบแรก
            }
            return LocalIPv4().FirstOrDefault();
        }

        public static IPAddress[] LocalIPv4() =>
            NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .ToArray();
    }
}
