using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Themister_Real.Remote
{
    public sealed class HttpRequestData
    {
        public string Method;
        public string Path;
        public string Query;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
        public IPEndPoint Remote;

        public string Header(string name)
        {
            string v;
            return Headers.TryGetValue(name, out v) ? v : null;
        }

        public string BodyText => Encoding.UTF8.GetString(Body);
    }

    public sealed class HttpResponseData
    {
        public int Status = 200;
        public string Json = "{}";

        public static HttpResponseData Ok(string json) => new HttpResponseData { Status = 200, Json = json };
        public static HttpResponseData Error(int status, string message) =>
            new HttpResponseData { Status = status, Json = System.Text.Json.JsonSerializer.Serialize(new { error = message }) };
    }

    /// <summary>
    /// HTTPS server เล็ก ๆ สำหรับให้ Dashboard ต่อเข้ามา (TcpListener + SslStream — ไม่ต้อง netsh / admin เหมือน HttpListener)
    /// รองรับแค่ HTTP/1.1 ที่มี Content-Length, ตอบแล้วปิด connection (Dashboard ส่ง Connection: close อยู่แล้ว)
    /// </summary>
    public sealed class MiniHttpsServer : IDisposable
    {
        const int MaxHeaderBytes = 16 * 1024;
        const int MaxBodyBytes = 1024 * 1024;
        const int MaxClients = 16;

        readonly X509Certificate2 cert;
        readonly Func<HttpRequestData, Task<HttpResponseData>> handler;
        readonly Action<string> log;
        readonly SemaphoreSlim slots = new SemaphoreSlim(MaxClients, MaxClients);
        TcpListener listener;
        CancellationTokenSource cts;

        public MiniHttpsServer(X509Certificate2 cert, Func<HttpRequestData, Task<HttpResponseData>> handler, Action<string> log)
        {
            this.cert = cert;
            this.handler = handler;
            this.log = log;
        }

        public int Port { get; private set; }

        public void Start(int port)
        {
            Stop();
            Port = port;
            cts = new CancellationTokenSource();
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start();
            var token = cts.Token;
            Task.Run(() => AcceptLoopAsync(token));
        }

        async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                    await Task.Delay(200).ConfigureAwait(false);
                    continue;
                }
                if (!await slots.WaitAsync(0).ConfigureAwait(false))
                {
                    client.Close(); // มี connection ค้างเยอะเกิน
                    continue;
                }
                var _ = Task.Run(async () =>
                {
                    try { await HandleAsync(client).ConfigureAwait(false); }
                    finally { slots.Release(); }
                });
            }
        }

        async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 10000;
                try
                {
                    using (var ssl = new SslStream(client.GetStream(), false))
                    {
                        var auth = ssl.AuthenticateAsServerAsync(cert, false, SslProtocols.Tls12, false);
                        if (await Task.WhenAny(auth, Task.Delay(10000)).ConfigureAwait(false) != auth) return;
                        await auth.ConfigureAwait(false);

                        var req = await ReadRequestAsync(ssl).ConfigureAwait(false);
                        if (req == null) return;
                        req.Remote = client.Client.RemoteEndPoint as IPEndPoint;

                        HttpResponseData res;
                        try
                        {
                            res = await handler(req).ConfigureAwait(false) ?? HttpResponseData.Error(500, "ไม่มีคำตอบ");
                        }
                        catch (Exception e)
                        {
                            log?.Invoke("API " + req.Method + " " + req.Path + " error: " + e.Message);
                            res = HttpResponseData.Error(500, e.Message);
                        }
                        await WriteResponseAsync(ssl, res).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (e is IOException || e is AuthenticationException || e is ObjectDisposedException || e is SocketException)
                {
                    // client ปิดก่อน / TLS ไม่ผ่าน — ไม่ต้องทำอะไร
                }
            }
        }

        static async Task<HttpRequestData> ReadRequestAsync(Stream s)
        {
            var buf = new byte[4096];
            var head = new MemoryStream();
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                var n = await ReadWithTimeoutAsync(s, buf, 0, buf.Length).ConfigureAwait(false);
                if (n <= 0) return null;
                head.Write(buf, 0, n);
                if (head.Length > MaxHeaderBytes + MaxBodyBytes) return null;
                headerEnd = IndexOf(head.GetBuffer(), (int)head.Length, new byte[] { 13, 10, 13, 10 });
                if (headerEnd < 0 && head.Length > MaxHeaderBytes) return null;
            }

            var all = head.ToArray();
            var lines = Encoding.ASCII.GetString(all, 0, headerEnd).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var req = new HttpRequestData { Method = first[0].ToUpperInvariant() };
            var target = first[1];
            var q = target.IndexOf('?');
            req.Path = q >= 0 ? target.Substring(0, q) : target;
            req.Query = q >= 0 ? target.Substring(q + 1) : "";
            for (var i = 1; i < lines.Length; i++)
            {
                var c = lines[i].IndexOf(':');
                if (c > 0) req.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }

            int len;
            int.TryParse(req.Header("Content-Length") ?? "0", out len);
            if (len < 0 || len > MaxBodyBytes) return null;
            var body = new MemoryStream();
            var start = headerEnd + 4;
            body.Write(all, start, all.Length - start);
            while (body.Length < len)
            {
                var n = await ReadWithTimeoutAsync(s, buf, 0, buf.Length).ConfigureAwait(false);
                if (n <= 0) return null;
                body.Write(buf, 0, n);
            }
            var b = body.ToArray();
            if (b.Length > len) Array.Resize(ref b, len);
            req.Body = b;
            return req;
        }

        static async Task<int> ReadWithTimeoutAsync(Stream s, byte[] buf, int off, int count)
        {
            var read = s.ReadAsync(buf, off, count);
            if (await Task.WhenAny(read, Task.Delay(10000)).ConfigureAwait(false) != read) return 0;
            return await read.ConfigureAwait(false);
        }

        static int IndexOf(byte[] hay, int length, byte[] needle)
        {
            for (var i = 0; i <= length - needle.Length; i++)
            {
                var ok = true;
                for (var j = 0; j < needle.Length && ok; j++) ok = hay[i + j] == needle[j];
                if (ok) return i;
            }
            return -1;
        }

        static async Task WriteResponseAsync(Stream s, HttpResponseData res)
        {
            var body = Encoding.UTF8.GetBytes(res.Json ?? "");
            var reason = res.Status == 200 ? "OK" : res.Status == 400 ? "Bad Request" : res.Status == 401 ? "Unauthorized"
                : res.Status == 404 ? "Not Found" : res.Status == 409 ? "Conflict" : res.Status >= 500 ? "Server Error" : "Status";
            var head = "HTTP/1.1 " + res.Status + " " + reason + "\r\n" +
                       "Content-Type: application/json; charset=utf-8\r\n" +
                       "Content-Length: " + body.Length + "\r\n" +
                       "Cache-Control: no-store\r\n" +
                       "Connection: close\r\n\r\n";
            var h = Encoding.ASCII.GetBytes(head);
            await s.WriteAsync(h, 0, h.Length).ConfigureAwait(false);
            await s.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            await s.FlushAsync().ConfigureAwait(false);
        }

        public void Stop()
        {
            try { cts?.Cancel(); } catch { }
            try { listener?.Stop(); } catch { }
            listener = null;
        }

        public void Dispose() => Stop();
    }
}
