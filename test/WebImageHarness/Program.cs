// Checks WebImageFetch.cs (Download Web Images) outside Visual Studio: which
// addresses it refuses, and how it reads answers from a fake web server on
// this computer. The fetcher would refuse a local server, so the test
// resolves every name to a public address and connects to the fake server
// instead, without TLS. --live <https url> also downloads a real image.
// Usage: WebImageHarness.exe [--live https://...]
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MDZip.VisualStudio;

static class Program
{
    static int failures;
    static readonly List<string> requests = new List<string>();

    static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
        if (!ok) failures++;
    }

    static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    static int tooManyCount;

    // The fake web server: answers by path.
    static async Task Serve(TcpClient client)
    {
        using (client)
        using (NetworkStream stream = client.GetStream())
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n") && await stream.ReadAsync(one, 0, 1) == 1) head.Append((char)one[0]);
            string request = head.ToString();
            lock (requests) requests.Add(request);
            string path = request.Split(' ')[1].Split('?')[0];
            async Task Send(string status, string headers, byte[] body)
            {
                byte[] start = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\n" + headers + "Connection: close\r\n\r\n");
                await stream.WriteAsync(start, 0, start.Length);
                if (body != null) await stream.WriteAsync(body, 0, body.Length);
            }
            switch (path)
            {
                case "/image.png": await Send("200 OK", "Content-Type: image/png\r\nContent-Length: " + Png.Length + "\r\n", Png); break;
                case "/no-length.png": await Send("200 OK", "", Png); break;
                case "/chunked.png":
                {
                    var body = new MemoryStream();
                    void Chunk(byte[] b, int offset, int count) { var size = Encoding.ASCII.GetBytes(count.ToString("x") + ";ext=1\r\n"); body.Write(size, 0, size.Length); body.Write(b, offset, count); body.Write(new byte[] { 13, 10 }, 0, 2); }
                    Chunk(Png, 0, 10); Chunk(Png, 10, Png.Length - 10);
                    var end = Encoding.ASCII.GetBytes("0\r\n\r\n"); body.Write(end, 0, end.Length);
                    await Send("200 OK", "Transfer-Encoding: chunked\r\n", body.ToArray());
                    break;
                }
                case "/missing.png": await Send("404 Not Found", "Content-Length: 0\r\n", null); break;
                case "/forbidden.png": await Send("403 Forbidden", "Content-Length: 0\r\n", null); break;
                case "/broken.png": await Send("503 Service Unavailable", "Content-Length: 0\r\n", null); break;
                case "/moved.png": await Send("301 Moved", "Location: https://cdn.example.org/image.png\r\nContent-Length: 0\r\n", null); break;
                case "/relative.png": await Send("302 Found", "Location: /image.png\r\nContent-Length: 0\r\n", null); break;
                case "/to-http.png": await Send("302 Found", "Location: http://example.org/image.png\r\nContent-Length: 0\r\n", null); break;
                case "/to-local.png": await Send("302 Found", "Location: https://192.168.1.10/image.png\r\nContent-Length: 0\r\n", null); break;
                case "/loop.png": await Send("302 Found", "Location: /loop.png\r\nContent-Length: 0\r\n", null); break;
                case "/big.png": await Send("200 OK", "Content-Length: 5000\r\n", new byte[5000]); break;
                case "/big-no-length.png": await Send("200 OK", "", new byte[5000]); break;
                case "/busy.png":
                    if (Interlocked.Increment(ref tooManyCount) == 1) await Send("429 Too Many Requests", "Retry-After: 0\r\nContent-Length: 0\r\n", null);
                    else await Send("200 OK", "Content-Length: " + Png.Length + "\r\n", Png);
                    break;
                case "/always-busy.png": await Send("429 Too Many Requests", "Retry-After: 0\r\nContent-Length: 0\r\n", null); break;
                case "/slow.png": await Task.Delay(3000); await Send("200 OK", "Content-Length: " + Png.Length + "\r\n", Png); break;
                case "/cut.png": await Send("200 OK", "Content-Length: 500\r\n", Png); break;
                default: await Send("404 Not Found", "Content-Length: 0\r\n", null); break;
            }
        }
    }

    static int Main(string[] args)
    {
        Console.WriteLine("Addresses:");
        foreach (string a in new[] { "127.0.0.1", "10.1.2.3", "172.16.0.1", "172.31.255.255", "192.168.0.10", "169.254.1.1", "100.64.0.1", "0.0.0.0", "224.0.0.1", "255.255.255.255", "::1", "::", "fe80::1", "fd00::1", "::ffff:127.0.0.1", "::ffff:192.168.1.1", "::127.0.0.1", "64:ff9b::a00:1" })
            Check(WebImageFetch.IsBlockedAddress(IPAddress.Parse(a)), a + " is refused");
        foreach (string a in new[] { "93.184.216.34", "8.8.8.8", "172.32.0.1", "100.128.0.1", "2606:4700::6810:84e5", "::ffff:8.8.8.8" })
            Check(!WebImageFetch.IsBlockedAddress(IPAddress.Parse(a)), a + " is allowed");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () => { while (true) { TcpClient c = await listener.AcceptTcpClientAsync(); _ = Task.Run(() => Serve(c)); } });

        var resolved = new Dictionary<string, IPAddress[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["sneaky.example.org"] = new[] { IPAddress.Parse("192.168.1.20") },
            ["mixed.example.org"] = new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5") },
            ["nowhere.example.org"] = new IPAddress[0],
        };
        var fetch = new WebImageFetch
        {
            UserAgent = "MDZip-VisualStudio/test",
            MaxBytes = 1000,
            TimeoutMs = 1500,
            DefaultRetryWaitMs = 10,
            Resolve = (host, token) => Task.FromResult(resolved.TryGetValue(host, out IPAddress[] list) ? list : new[] { IPAddress.Parse("93.184.216.34") }),
            // Every public address leads to the fake server, without TLS.
            Connect = async (address, p, host, token) =>
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return client.GetStream();
            },
        };
        WebImageFetchResult Get(string url, CancellationToken token = default) => fetch.FetchAsync(url, token).GetAwaiter().GetResult();
        void Expect(string url, string reason, int? status = null)
        {
            WebImageFetchResult r = Get(url);
            Check(r.Reason == reason && (status == null || r.Status == status), url + " -> " + (r.Reason ?? "ok") + (r.Status.HasValue ? " " + r.Status : "") + " (want " + reason + (status.HasValue ? " " + status : "") + ")");
        }
        void ExpectImage(string url)
        {
            WebImageFetchResult r = Get(url);
            Check(r.Ok && r.Bytes.SequenceEqual(Png), url + " -> " + (r.Ok ? r.Bytes.Length + " bytes, the image" : r.Reason));
        }

        Console.WriteLine("Addresses it won't fetch:");
        Expect("http://example.org/image.png", "not-https");
        Expect("ftp://example.org/image.png", "not-https");
        Expect("https://localhost/image.png", "local-address");
        Expect("https://printer.local/image.png", "local-address");
        Expect("https://app.localhost/image.png", "local-address");
        Expect("https://127.0.0.1/image.png", "local-address");
        Expect("https://10.0.0.1/image.png", "local-address");
        Expect("https://[::1]/image.png", "local-address");
        Expect("https://[::ffff:192.168.0.1]/image.png", "local-address");
        Expect("https://sneaky.example.org/image.png", "local-address");
        Expect("https://mixed.example.org/image.png", "local-address");
        Expect("https://user:secret@example.org/image.png", "refused");
        Expect("https://nowhere.example.org/image.png", "network");
        Expect("not a url", "network");
        Check(requests.Count == 0, "none of those reached a server (" + requests.Count + " requests)");

        Console.WriteLine("Answers:");
        ExpectImage("https://example.org/image.png");
        string sent = requests.LastOrDefault() ?? "";
        Check(sent.StartsWith("GET /image.png HTTP/1.1\r\n"), "asks for the path");
        Check(sent.Contains("\r\nHost: example.org\r\n"), "sends the host name");
        Check(sent.Contains("\r\nUser-Agent: MDZip-VisualStudio/test\r\n"), "sends its user agent");
        Check(sent.Contains("\r\nAccept-Encoding: identity\r\n"), "asks for no compression");
        Check(!sent.Contains("Cookie") && !sent.Contains("Authorization") && !sent.Contains("Referer"), "sends no cookies, credentials or referrer");
        ExpectImage("https://example.org/image.png?size=large#top");
        Check((requests.LastOrDefault() ?? "").StartsWith("GET /image.png?size=large HTTP/1.1"), "keeps the query, drops the fragment");
        ExpectImage("https://example.org:8443/image.png");
        Check((requests.LastOrDefault() ?? "").Contains("\r\nHost: example.org:8443\r\n"), "sends the port in Host when it isn't 443");
        ExpectImage("https://example.org/no-length.png");
        ExpectImage("https://example.org/chunked.png");
        Expect("https://example.org/missing.png", "not-found", 404);
        Expect("https://example.org/forbidden.png", "refused", 403);
        Expect("https://example.org/broken.png", "server-error", 503);
        Expect("https://example.org/cut.png", "network");

        Console.WriteLine("Redirects:");
        ExpectImage("https://example.org/moved.png");
        Check((requests.LastOrDefault() ?? "").Contains("\r\nHost: cdn.example.org\r\n"), "follows the redirect to the new host");
        ExpectImage("https://example.org/relative.png");
        Expect("https://example.org/to-http.png", "not-https");
        Expect("https://example.org/to-local.png", "local-address");
        int before = requests.Count;
        Expect("https://example.org/loop.png", "refused");
        Check(requests.Count - before == 6, "gives up after 5 redirects (" + (requests.Count - before) + " requests)");

        Console.WriteLine("Limits:");
        Expect("https://example.org/big.png", "too-large");
        Expect("https://example.org/big-no-length.png", "too-large");
        ExpectImage("https://example.org/busy.png");
        Expect("https://example.org/always-busy.png", "refused", 429);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Expect("https://example.org/slow.png", "timeout");
        Check(clock.ElapsedMilliseconds < 2500, "the time limit stops it (" + clock.ElapsedMilliseconds + " ms)");
        using (var cancel = new CancellationTokenSource(200))
        {
            fetch.TimeoutMs = 10_000;
            clock.Restart();
            WebImageFetchResult r = Get("https://example.org/slow.png", cancel.Token);
            Check(r.Reason == "canceled" && clock.ElapsedMilliseconds < 1500, "Cancel stops it: " + (r.Reason ?? "ok") + " after " + clock.ElapsedMilliseconds + " ms");
        }

        int live = Array.IndexOf(args, "--live");
        if (live >= 0)
        {
            string url = args.Length > live + 1 ? args[live + 1] : "https://github.githubassets.com/favicons/favicon.png";
            Console.WriteLine("Live:");
            WebImageFetchResult r = new WebImageFetch().FetchAsync(url, CancellationToken.None).GetAwaiter().GetResult();
            Check(r.Ok, url + " -> " + (r.Ok ? r.Bytes.Length + " bytes, starting " + BitConverter.ToString(r.Bytes.Take(8).ToArray()) : r.Reason + " " + r.Status));
            WebImageFetchResult missing = new WebImageFetch().FetchAsync(url + ".does-not-exist", CancellationToken.None).GetAwaiter().GetResult();
            Check(!missing.Ok, "a missing file on the same site -> " + (missing.Reason ?? "ok") + " " + missing.Status);
        }

        Console.WriteLine(failures == 0 ? "All passed." : failures + " failed.");
        return failures == 0 ? 0 : 1;
    }
}
