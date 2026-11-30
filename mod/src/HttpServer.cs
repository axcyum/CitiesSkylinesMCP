using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CitiesSkylinesMCP
{
    /// <summary>
    /// Minimal HTTP/1.1 server bound to 127.0.0.1 only.
    /// Every request except GET /health must carry "Authorization: Bearer &lt;token&gt;".
    /// Requests that look like they come from a browser (Origin header, foreign Host header) are rejected.
    /// </summary>
    public sealed class HttpServer
    {
        const int MaxHeaderBytes = 64 * 1024;
        const int MaxBodyBytes = 64 * 1024 * 1024;

        TcpListener listener;
        Thread acceptThread;
        volatile bool running;
        public int Port { get; private set; }

        public bool Start(int preferredPort, int attempts)
        {
            for (int p = preferredPort; p < preferredPort + attempts; p++)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Loopback, p);
                    l.Start();
                    listener = l;
                    Port = p;
                    break;
                }
                catch (SocketException)
                {
                    McpRuntime.Log("Port " + p + " is busy, trying next");
                }
            }
            if (listener == null) return false;
            running = true;
            acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "CitiesSkylinesMCP-accept" };
            acceptThread.Start();
            return true;
        }

        public void Stop()
        {
            running = false;
            try { listener?.Stop(); } catch { }
            listener = null;
        }

        void AcceptLoop()
        {
            while (running)
            {
                try
                {
                    var l = listener;
                    if (l == null) break;
                    if (!l.Pending())
                    {
                        Thread.Sleep(15);
                        continue;
                    }
                    var client = l.AcceptTcpClient();
                    var t = new Thread(() => Handle(client)) { IsBackground = true, Name = "CitiesSkylinesMCP-request" };
                    t.Start();
                }
                catch (Exception e)
                {
                    if (running) McpRuntime.Log("Accept error: " + e.Message);
                    Thread.Sleep(100);
                }
            }
        }

        void Handle(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 60000;
                client.SendTimeout = 60000;
                using (client)
                using (var stream = client.GetStream())
                {
                    string requestLine;
                    Dictionary<string, string> headers;
                    if (!ReadHead(stream, out requestLine, out headers)) return;
                    var parts = requestLine.Split(' ');
                    if (parts.Length < 2) { Send(stream, 400, "{\"ok\":false,\"error\":{\"message\":\"Bad request\"}}"); return; }
                    string method = parts[0].ToUpperInvariant();
                    string path = parts[1];
                    int q = path.IndexOf('?');
                    if (q >= 0) path = path.Substring(0, q);

                    // Browser / DNS-rebinding protection
                    if (headers.ContainsKey("origin")) { Send(stream, 403, Err("Requests from browsers are not allowed")); return; }
                    string host;
                    if (headers.TryGetValue("host", out host))
                    {
                        string h = host.Trim().ToLowerInvariant();
                        if (h != "127.0.0.1:" + Port && h != "localhost:" + Port && h != "127.0.0.1" && h != "localhost")
                        {
                            Send(stream, 403, Err("Invalid Host header"));
                            return;
                        }
                    }

                    if (method == "GET" && path == "/health")
                    {
                        Send(stream, 200, "{\"ok\":true,\"name\":\"CitiesSkylinesMCP\",\"version\":" + Json.Quote(McpRuntime.Version) + "}");
                        return;
                    }

                    string auth;
                    headers.TryGetValue("authorization", out auth);
                    if (auth == null || !auth.StartsWith("Bearer ") || !ConstantTimeEquals(auth.Substring(7).Trim(), McpRuntime.Token))
                    {
                        Send(stream, 401, Err("Missing or invalid token"));
                        return;
                    }

                    if (method != "POST" || path != "/rpc")
                    {
                        Send(stream, 404, Err("Unknown endpoint " + method + " " + path));
                        return;
                    }

                    string lenStr;
                    int len = 0;
                    if (headers.TryGetValue("content-length", out lenStr)) int.TryParse(lenStr.Trim(), out len);
                    if (len < 0 || len > MaxBodyBytes) { Send(stream, 413, Err("Body too large")); return; }
                    var body = ReadExact(stream, len);
                    if (body == null) return;
                    string json = Encoding.UTF8.GetString(body);
                    string response = Rpc.HandleRequest(json);
                    Send(stream, 200, response);
                }
            }
            catch (Exception e)
            {
                McpRuntime.Log("Request handling error: " + e.Message);
            }
        }

        static string Err(string message) => "{\"ok\":false,\"error\":{\"message\":" + Json.Quote(message) + "}}";

        static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static bool ReadHead(Stream s, out string requestLine, out Dictionary<string, string> headers)
        {
            requestLine = null;
            headers = new Dictionary<string, string>();
            var buf = new List<byte>(1024);
            int state = 0; // counts \r\n\r\n progress
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return false;
                buf.Add((byte)b);
                if (buf.Count > MaxHeaderBytes) return false;
                if ((state == 0 || state == 2) && b == '\r') state++;
                else if ((state == 1 || state == 3) && b == '\n') state++;
                else state = b == '\r' ? 1 : 0;
                if (state == 4) break;
            }
            var text = Encoding.ASCII.GetString(buf.ToArray());
            var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            requestLine = lines[0];
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c <= 0) continue;
                headers[lines[i].Substring(0, c).Trim().ToLowerInvariant()] = lines[i].Substring(c + 1).Trim();
            }
            return true;
        }

        static byte[] ReadExact(Stream s, int len)
        {
            var data = new byte[len];
            int off = 0;
            while (off < len)
            {
                int n = s.Read(data, off, len - off);
                if (n <= 0) return null;
                off += n;
            }
            return data;
        }

        static void Send(Stream s, int status, string body)
        {
            string reason;
            switch (status)
            {
                case 200: reason = "OK"; break;
                case 400: reason = "Bad Request"; break;
                case 401: reason = "Unauthorized"; break;
                case 403: reason = "Forbidden"; break;
                case 404: reason = "Not Found"; break;
                case 413: reason = "Payload Too Large"; break;
                default: reason = "Error"; break;
            }
            var bytes = Encoding.UTF8.GetBytes(body);
            var head = "HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + bytes.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            s.Write(hb, 0, hb.Length);
            s.Write(bytes, 0, bytes.Length);
            s.Flush();
        }
    }
}
