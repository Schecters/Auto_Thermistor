using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Themister_Real.Remote
{
    /// <summary>
    /// ส่งข้อมูลขึ้น Automation Dashboard
    ///  - POST /api/chroma/heartbeat ทุก HeartbeatMinutes (1-10 นาที, สุ่ม ±20% กันหลายเครื่องยิงพร้อมกัน)
    ///    + ทันทีตอนเปิดโปรแกรม / IP เปลี่ยน / บันทึกค่าตั้ง (HeartbeatNow) → server อัปเดต IP / ชื่อ / Line ตามเครื่องนี้
    ///  - POST /api/chroma/ingest: event (ผลเทส / แก้ค่า) ลงไฟล์ outbox.jsonl ก่อน ส่งไม่ได้ = ลองใหม่ 5 / 15 / 60 วิ ไม่ทิ้ง
    ///  - certificate ของ server: pin SHA-256 / ว่าง = ดึงจาก server เองแบบตรวจลายเซ็น HMAC ด้วย API key (เหมือน Chroma Station)
    /// </summary>
    public sealed class ServerLink : IDisposable
    {
        static readonly int[] RetrySec = { 5, 15, 60 };
        const int BatchSize = 100;
        const int MaxOutbox = 20000;
        static readonly string OutboxPath = Path.Combine(RemoteSettings.Folder, "outbox.jsonl");

        readonly Func<RemoteSettings> settings;
        readonly Func<object> heartbeatBody;
        readonly Action<string> log;
        readonly Action<string> onPinLearned;
        readonly SemaphoreSlim signal = new SemaphoreSlim(0);
        readonly object outboxLock = new object();
        readonly List<string> outbox = new List<string>(); // JSON ของแต่ละ event (มี id)
        readonly Random jitter = new Random();
        CancellationTokenSource cts;
        HttpClient http;
        string httpKey;
        volatile bool heartbeatNow = true;
        int retryIndex;
        DateTime lastPinRefresh = DateTime.MinValue;

        public ServerLink(Func<RemoteSettings> settings, Func<object> heartbeatBody, Action<string> log, Action<string> onPinLearned)
        {
            this.settings = settings;
            this.heartbeatBody = heartbeatBody;
            this.log = log;
            this.onPinLearned = onPinLearned;
            try
            {
                if (File.Exists(OutboxPath)) outbox.AddRange(File.ReadAllLines(OutboxPath, Encoding.UTF8).Where(l => l.Trim().Length > 0));
            }
            catch (Exception e)
            {
                log?.Invoke("อ่าน outbox ไม่ได้: " + e.Message);
            }
        }

        public DateTime? LastSuccess { get; private set; }
        public string LastError { get; private set; }

        public int Pending
        {
            get { lock (outboxLock) return outbox.Count; }
        }

        /// <summary>ติดต่อ server สำเร็จภายใน 2.5 รอบ heartbeat</summary>
        public bool Online => LastSuccess.HasValue && DateTime.Now - LastSuccess.Value < TimeSpan.FromMinutes(settings().HeartbeatMinutesClamped * 2.5);

        public event Action Changed;

        public void Start()
        {
            if (cts != null) return;
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Task.Run(() => RunAsync(token));
        }

        /// <summary>เก็บ event ลง outbox แล้วปลุกให้ส่ง</summary>
        public void Enqueue(string type, string source, string employeeId, object data)
        {
            var ev = JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid().ToString(),
                type,
                at = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
                employeeId = string.IsNullOrEmpty(employeeId) ? null : employeeId,
                source,
                data,
            });
            lock (outboxLock)
            {
                outbox.Add(ev);
                if (outbox.Count > MaxOutbox)
                {
                    outbox.RemoveRange(0, outbox.Count - MaxOutbox);
                    log?.Invoke("outbox เกิน " + MaxOutbox + " รายการ — ทิ้งรายการเก่าสุด (server ไม่ได้รับนานเกินไป)");
                }
                SaveOutbox();
            }
            Changed?.Invoke();
            signal.Release();
        }

        /// <summary>ส่ง heartbeat ทันที (IP เปลี่ยน / ค่าตั้งเปลี่ยน / เปิดโปรแกรม)</summary>
        public void HeartbeatNow()
        {
            heartbeatNow = true;
            retryIndex = 0;
            signal.Release();
        }

        void SaveOutbox()
        {
            try
            {
                Directory.CreateDirectory(RemoteSettings.Folder);
                File.WriteAllLines(OutboxPath, outbox, Encoding.UTF8);
            }
            catch (Exception e)
            {
                log?.Invoke("บันทึก outbox ไม่ได้: " + e.Message);
            }
        }

        async Task RunAsync(CancellationToken ct)
        {
            var nextHeartbeat = DateTime.UtcNow;
            var nextSend = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var s = settings();
                    if (!s.Enabled || string.IsNullOrWhiteSpace(s.ServerUrl) || string.IsNullOrEmpty(s.ApiKey) || !RemoteSettings.IsStationIdValid(s.StationId))
                    {
                        await WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                        continue;
                    }
                    if (StationCert.NormalizeFingerprint(s.ServerCertSha256).Length == 0 && s.ServerUrl.StartsWith("https", StringComparison.OrdinalIgnoreCase))
                        await TryRefreshServerPinAsync(s, "ยังไม่มี SHA-256 ของ server", ct).ConfigureAwait(false);

                    var client = Client(s);
                    if (heartbeatNow || DateTime.UtcNow >= nextHeartbeat)
                    {
                        heartbeatNow = false;
                        var sec = s.HeartbeatMinutesClamped * 60.0;
                        nextHeartbeat = DateTime.UtcNow.AddSeconds(sec * (0.8 + jitter.NextDouble() * 0.4));
                        await HeartbeatAsync(client, s, ct).ConfigureAwait(false);
                    }

                    if (Pending > 0 && DateTime.UtcNow >= nextSend)
                    {
                        var ok = await SendBatchAsync(client, s, ct).ConfigureAwait(false);
                        if (!ok) nextSend = DateTime.UtcNow.AddSeconds(RetrySec[Math.Min(retryIndex++, RetrySec.Length - 1)]);
                        else
                        {
                            retryIndex = 0;
                            if (Pending > 0) continue; // ยังค้าง → ส่งชุดต่อไปเลย
                        }
                    }

                    var until = Pending > 0 && nextSend < nextHeartbeat ? nextSend : nextHeartbeat;
                    var wait = until - DateTime.UtcNow;
                    if (wait > TimeSpan.FromSeconds(30)) wait = TimeSpan.FromSeconds(30);
                    if (wait < TimeSpan.FromMilliseconds(100)) wait = TimeSpan.FromMilliseconds(100);
                    if (await WaitAsync(wait, ct).ConfigureAwait(false) && retryIndex == 0) nextSend = DateTime.UtcNow;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e)
                {
                    log?.Invoke("ส่งข้อมูลขึ้น server: " + e.Message);
                    await Task.Delay(2000).ConfigureAwait(false);
                }
            }
        }

        async Task<bool> WaitAsync(TimeSpan t, CancellationToken ct) => await signal.WaitAsync(t, ct).ConfigureAwait(false);

        HttpClient Client(RemoteSettings s)
        {
            var pin = StationCert.NormalizeFingerprint(s.ServerCertSha256);
            var key = s.ServerUrl + "|" + pin;
            if (http != null && httpKey == key) return http;
            var handler = new HttpClientHandler
            {
                SslProtocols = SslProtocols.Tls12,
                ServerCertificateCustomValidationCallback = (msg, cert, chain, errors) =>
                    pin.Length > 0 ? cert != null && StationCert.Fingerprint(cert) == pin : errors == SslPolicyErrors.None,
            };
            var old = http;
            http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            httpKey = key;
            old?.Dispose();
            return http;
        }

        HttpRequestMessage Request(HttpMethod method, RemoteSettings s, string path, string json)
        {
            var req = new HttpRequestMessage(method, s.ServerUrl.TrimEnd('/') + path);
            req.Headers.Add("X-Station-Id", s.StationId.Trim());
            req.Headers.Add("X-Api-Key", s.ApiKey);
            if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            return req;
        }

        async Task HeartbeatAsync(HttpClient client, RemoteSettings s, CancellationToken ct)
        {
            try
            {
                var body = JsonSerializer.Serialize(heartbeatBody());
                using (var req = Request(HttpMethod.Post, s, "/api/chroma/heartbeat", body))
                using (var res = await client.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (!res.IsSuccessStatusCode) throw new HttpRequestException(Describe((int)res.StatusCode));
                }
                OnSuccess();
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is IOException)
            {
                if (ct.IsCancellationRequested) throw;
                OnFailure("heartbeat ไม่ได้: " + Describe(e));
                if (IsCertFailure(e)) await TryRefreshServerPinAsync(s, "certificate ของ server ไม่ตรงกับที่จำไว้", ct).ConfigureAwait(false);
            }
        }

        async Task<bool> SendBatchAsync(HttpClient client, RemoteSettings s, CancellationToken ct)
        {
            List<string> batch;
            lock (outboxLock) batch = outbox.Take(BatchSize).ToList();
            if (batch.Count == 0) return true;
            try
            {
                var json = "{\"events\":[" + string.Join(",", batch) + "]}";
                using (var req = Request(HttpMethod.Post, s, "/api/chroma/ingest", json))
                using (var res = await client.SendAsync(req, ct).ConfigureAwait(false))
                {
                    var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!res.IsSuccessStatusCode) throw new HttpRequestException(Describe((int)res.StatusCode));
                    var accepted = new HashSet<string>();
                    using (var doc = JsonDocument.Parse(text))
                    {
                        JsonElement arr;
                        if (doc.RootElement.TryGetProperty("accepted", out arr) && arr.ValueKind == JsonValueKind.Array)
                            foreach (var a in arr.EnumerateArray()) accepted.Add(a.GetString());
                    }
                    lock (outboxLock)
                    {
                        outbox.RemoveAll(e => accepted.Contains(IdOf(e)));
                        SaveOutbox();
                    }
                    Changed?.Invoke();
                    OnSuccess();
                    return accepted.Count > 0 || batch.Count == 0;
                }
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is IOException || e is JsonException)
            {
                if (ct.IsCancellationRequested) throw;
                OnFailure("ส่งผลเทสขึ้น server ไม่ได้: " + Describe(e));
                if (IsCertFailure(e)) await TryRefreshServerPinAsync(s, "certificate ของ server ไม่ตรงกับที่จำไว้", ct).ConfigureAwait(false);
                return false;
            }
        }

        static string IdOf(string evJson)
        {
            try
            {
                using (var d = JsonDocument.Parse(evJson)) return d.RootElement.GetProperty("id").GetString();
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// ดึง SHA-256 ของ cert หน้าเว็บจาก server เอง — เชื่อเมื่อ (1) sig = HMAC-SHA256(API key, "chroma-server-cert|id|nonce|sha256") ถูก
        /// และ (2) sha256 ตรงกับ cert ที่ได้จาก TLS จริง (กันคนกลาง) — สูงสุดนาทีละครั้ง
        /// </summary>
        async Task TryRefreshServerPinAsync(RemoteSettings s, string why, CancellationToken ct)
        {
            if (DateTime.UtcNow - lastPinRefresh < TimeSpan.FromSeconds(60)) return;
            lastPinRefresh = DateTime.UtcNow;
            string presented = null;
            var handler = new HttpClientHandler
            {
                SslProtocols = SslProtocols.Tls12,
                ServerCertificateCustomValidationCallback = (msg, cert, chain, errors) =>
                {
                    presented = cert != null ? StationCert.Fingerprint(cert) : null;
                    return true; // ยังไม่เชื่อคำตอบจนกว่าจะตรวจลายเซ็น — ไม่ส่ง API key ใน request นี้
                },
            };
            try
            {
                using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) })
                {
                    var nonceBytes = new byte[16];
                    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonceBytes);
                    var nonce = BitConverter.ToString(nonceBytes).Replace("-", "").ToLowerInvariant();
                    var req = new HttpRequestMessage(HttpMethod.Get, s.ServerUrl.TrimEnd('/') + "/api/chroma/server-cert/signed?nonce=" + nonce);
                    req.Headers.Add("X-Station-Id", s.StationId.Trim());
                    using (var res = await client.SendAsync(req, ct).ConfigureAwait(false))
                    {
                        var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!res.IsSuccessStatusCode) throw new HttpRequestException(Describe((int)res.StatusCode));
                        string sha, sig;
                        using (var doc = JsonDocument.Parse(text))
                        {
                            sha = StationCert.NormalizeFingerprint(doc.RootElement.GetProperty("sha256").GetString());
                            sig = (doc.RootElement.GetProperty("sig").GetString() ?? "").ToLowerInvariant();
                        }
                        string expect;
                        using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(s.ApiKey)))
                            expect = BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes("chroma-server-cert|" + s.StationId.Trim() + "|" + nonce + "|" + sha))).Replace("-", "").ToLowerInvariant();
                        if (!FixedEquals(expect, sig)) throw new InvalidOperationException("ลายเซ็นไม่ถูกต้อง (API key ไม่ตรงกับ server?)");
                        if (presented == null || presented != sha) throw new InvalidOperationException("SHA-256 ที่ server แจ้งไม่ตรงกับ certificate ที่ได้รับจริง");
                        log?.Invoke("อัปเดต SHA-256 ของ server เอง (" + why + "): " + sha);
                        onPinLearned?.Invoke(sha);
                        heartbeatNow = true;
                    }
                }
            }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested) throw;
                OnFailure("ดึง SHA-256 ของ server ไม่ได้: " + Describe(e));
            }
        }

        static bool FixedEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static bool IsCertFailure(Exception e)
        {
            for (var x = e; x != null; x = x.InnerException)
                if (x is AuthenticationException || (x.Message ?? "").IndexOf("trust relationship", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static string Describe(int status) =>
            status == 401 ? "server ไม่รับ Station ID / API key (401) — ตรวจค่าในหน้า Dashboard ของโปรแกรม" : "server ตอบ " + status;

        static string Describe(Exception e)
        {
            if (e is TaskCanceledException) return "server ไม่ตอบ (timeout)";
            var inner = e;
            while (inner.InnerException != null) inner = inner.InnerException;
            return inner == e ? e.Message : e.Message + " (" + inner.Message + ")";
        }

        void OnSuccess()
        {
            LastSuccess = DateTime.Now;
            LastError = null;
            Changed?.Invoke();
        }

        void OnFailure(string message)
        {
            if (LastError != message) log?.Invoke(message);
            LastError = message;
            Changed?.Invoke();
        }

        public void Dispose()
        {
            try { cts?.Cancel(); } catch { }
            http?.Dispose();
        }
    }
}
