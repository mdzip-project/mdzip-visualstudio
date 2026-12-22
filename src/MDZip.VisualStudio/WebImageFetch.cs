using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MDZip.VisualStudio
{
    /// <summary>One image downloaded, or why it wasn't.</summary>
    public sealed class WebImageFetchResult
    {
        public byte[] Bytes { get; private set; }
        /// <summary>Null when it worked; otherwise one of @mdzip/editor's MdzipWebImageFailureReason values.</summary>
        public string Reason { get; private set; }
        public int? Status { get; private set; }
        public bool Ok => Reason == null;

        public static WebImageFetchResult Success(byte[] bytes) => new WebImageFetchResult { Bytes = bytes };
        public static WebImageFetchResult Failure(string reason, int? status = null) => new WebImageFetchResult { Reason = reason, Status = status };
    }

    /// <summary>
    /// Downloads one image from the web for Download Web Images, only after the
    /// user says yes. The same rules as MDZip Studio (electron/lib/web-image-fetch.js):
    ///   - https only, checked again after each redirect (at most 5);
    ///   - no address on this computer or the local network: the name is
    ///     resolved here and the address checked is the one connected to, so a
    ///     public name that resolves to a local address is refused too;
    ///   - no cookies, credentials, referrer or proxy: a plain TLS connection,
    ///     not WinINet or the browser;
    ///   - 20 seconds and 20 MB per image, and it can be canceled.
    /// .NET Framework's HttpClient can't check the address it connects to, so
    /// this speaks HTTP/1.1 itself over SslStream. No Visual Studio types here,
    /// so test/WebImageHarness runs the same code.
    /// </summary>
    public sealed class WebImageFetch
    {
        public int TimeoutMs { get; set; } = 20_000;
        public int MaxBytes { get; set; } = 20 * 1024 * 1024;
        public int MaxRedirects { get; set; } = 5;
        /// <summary>A 429 (too many requests) is retried once, after Retry-After (at most this long) or a short pause.</summary>
        public int MaxRetryWaitMs { get; set; } = 5_000;
        public int DefaultRetryWaitMs { get; set; } = 1_500;
        public string UserAgent { get; set; } = "MDZip-VisualStudio";

        /// <summary>Resolves a host name. Replaceable for tests.</summary>
        public Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; } = ResolveWithDns;

        /// <summary>
        /// Opens the connection to an address that passed the check, with TLS
        /// for <c>host</c>. Replaceable for tests (a plain local server).
        /// </summary>
        public Func<IPAddress, int, string, CancellationToken, Task<Stream>> Connect { get; set; } = ConnectWithTls;

        private sealed class FetchFailure : Exception
        {
            public string Reason { get; }
            public int? Status { get; }
            public string RetryAfter { get; set; }
            public FetchFailure(string reason, int? status = null) : base(reason) { Reason = reason; Status = status; }
        }

        // ---------- Addresses ----------

        private static readonly (byte[] Network, int Prefix)[] BlockedNetworks = new[]
        {
            ("0.0.0.0", 8), ("10.0.0.0", 8), ("100.64.0.0", 10), ("127.0.0.0", 8),
            ("169.254.0.0", 16), ("172.16.0.0", 12), ("192.0.0.0", 24), ("192.0.2.0", 24),
            ("192.88.99.0", 24), ("192.168.0.0", 16), ("198.18.0.0", 15), ("198.51.100.0", 24),
            ("203.0.113.0", 24), ("224.0.0.0", 4), ("240.0.0.0", 4),
            ("::", 128), ("::1", 128), ("64:ff9b::", 96), ("64:ff9b:1::", 48), ("100::", 64),
            ("2001:db8::", 32), ("fc00::", 7), ("fe80::", 10), ("fec0::", 10), ("ff00::", 8),
        }.Select(n => (IPAddress.Parse(n.Item1).GetAddressBytes(), n.Item2)).ToArray();

        /// <summary>Whether an address is on this computer, the local network, or otherwise not a public address.</summary>
        public static bool IsBlockedAddress(IPAddress address)
        {
            if (address == null) return true;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            byte[] bytes = address.GetAddressBytes();
            // IPv4-compatible (::a.b.c.d, deprecated): judge the IPv4 part.
            if (bytes.Length == 16 && bytes.Take(12).All(b => b == 0) && !(bytes[12] == 0 && bytes[13] == 0 && bytes[14] == 0 && bytes[15] <= 1))
                return IsBlockedAddress(new IPAddress(bytes.Skip(12).ToArray()));
            foreach ((byte[] network, int prefix) in BlockedNetworks)
                if (network.Length == bytes.Length && InNetwork(bytes, network, prefix)) return true;
            return false;
        }

        private static bool InNetwork(byte[] address, byte[] network, int prefix)
        {
            for (int bit = 0; bit < prefix; bit++)
            {
                int mask = 0x80 >> (bit % 8);
                if ((address[bit / 8] & mask) != (network[bit / 8] & mask)) return false;
            }
            return true;
        }

        private static Uri CheckUrl(string raw)
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri url)) throw new FetchFailure("network");
            if (url.Scheme != Uri.UriSchemeHttps) throw new FetchFailure("not-https");
            if (!string.IsNullOrEmpty(url.UserInfo)) throw new FetchFailure("refused");
            string host = HostOf(url);
            // A literal address is checked here; a name is checked once it's resolved.
            if (IPAddress.TryParse(host, out IPAddress literal) && IsBlockedAddress(literal)) throw new FetchFailure("local-address");
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) throw new FetchFailure("local-address");
            return url;
        }

        private static string HostOf(Uri url) => url.IdnHost.Trim('[', ']');

        private static async Task<IPAddress[]> ResolveWithDns(string host, CancellationToken token)
        {
            Task<IPAddress[]> lookup = Dns.GetHostAddressesAsync(host);
            // The lookup can't be canceled; stop waiting for it instead.
            Task finished = await Task.WhenAny(lookup, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);
            if (finished != lookup) token.ThrowIfCancellationRequested();
            return await lookup.ConfigureAwait(false);
        }

        private static async Task<Stream> ConnectWithTls(IPAddress address, int port, string host, CancellationToken token)
        {
            var client = new TcpClient(address.AddressFamily);
            try
            {
                using (token.Register(() => client.Close()))
                    await client.ConnectAsync(address, port).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var tls = new SslStream(client.GetStream(), false);
                using (token.Register(() => tls.Dispose()))
                    await tls.AuthenticateAsClientAsync(host, null, SslProtocols.None, false).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return tls;
            }
            catch
            {
                client.Close();
                throw;
            }
        }

        // ---------- Fetching ----------

        /// <summary>
        /// Fetches one image. Never throws: a failure comes back with a reason
        /// (@mdzip/editor's MdzipWebImageFailureReason).
        /// </summary>
        public async Task<WebImageFetchResult> FetchAsync(string rawUrl, CancellationToken canceled)
        {
            using (var timeout = new CancellationTokenSource(TimeoutMs))
            using (var both = CancellationTokenSource.CreateLinkedTokenSource(canceled, timeout.Token))
            {
                try
                {
                    Uri url = CheckUrl(rawUrl);
                    bool retried = false;
                    for (int hop = 0; ; hop++)
                    {
                        Response response;
                        try
                        {
                            response = await RequestOnceAsync(url, both.Token).ConfigureAwait(false);
                        }
                        catch (FetchFailure failure) when (failure.Status == 429 && !retried)
                        {
                            retried = true;
                            await Task.Delay(RetryWaitMs(failure.RetryAfter), both.Token).ConfigureAwait(false);
                            hop--;
                            continue;
                        }
                        if (response.Bytes != null) return WebImageFetchResult.Success(response.Bytes);
                        if (hop >= MaxRedirects) throw new FetchFailure("refused");
                        url = CheckUrl(response.Redirect);
                    }
                }
                catch (Exception error)
                {
                    if (canceled.IsCancellationRequested) return WebImageFetchResult.Failure("canceled");
                    if (timeout.IsCancellationRequested) return WebImageFetchResult.Failure("timeout");
                    if (error is FetchFailure failure) return WebImageFetchResult.Failure(failure.Reason, failure.Status);
                    return WebImageFetchResult.Failure("network");
                }
            }
        }

        private int RetryWaitMs(string retryAfter)
        {
            if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds >= 0)
                return (int)Math.Min(seconds * 1000, MaxRetryWaitMs);
            if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset date))
                return (int)Math.Min(Math.Max(0, (date - DateTimeOffset.UtcNow).TotalMilliseconds), MaxRetryWaitMs);
            return DefaultRetryWaitMs;
        }

        private struct Response
        {
            public byte[] Bytes;
            public string Redirect;
        }

        private static string StatusReason(int status) =>
            status == 404 || status == 410 ? "not-found" : status >= 500 ? "server-error" : "refused";

        private async Task<Response> RequestOnceAsync(Uri url, CancellationToken token)
        {
            string host = HostOf(url);
            IPAddress[] addresses = IPAddress.TryParse(host, out IPAddress literal)
                ? new[] { literal }
                : await Resolve(host, token).ConfigureAwait(false);
            if (addresses == null || addresses.Length == 0) throw new FetchFailure("network");
            if (addresses.Any(IsBlockedAddress)) throw new FetchFailure("local-address");

            Stream stream = null;
            Exception lastError = null;
            foreach (IPAddress address in addresses)
            {
                try
                {
                    stream = await Connect(address, url.Port, url.IdnHost.Trim('[', ']'), token).ConfigureAwait(false);
                    break;
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    lastError = error;
                }
            }
            token.ThrowIfCancellationRequested();
            if (stream == null) throw lastError is FetchFailure ? lastError : new FetchFailure("network");

            using (stream)
            using (token.Register(() => stream.Dispose()))
            {
                string hostHeader = url.IsDefaultPort ? url.IdnHost : url.IdnHost + ":" + url.Port;
                string request =
                    "GET " + url.PathAndQuery + " HTTP/1.1\r\n" +
                    "Host: " + hostHeader + "\r\n" +
                    "User-Agent: " + UserAgent + "\r\n" +
                    "Accept: image/avif,image/webp,image/png,image/svg+xml,image/*;q=0.8\r\n" +
                    "Accept-Encoding: identity\r\n" +
                    "Connection: close\r\n\r\n";
                byte[] head = Encoding.ASCII.GetBytes(request);
                await stream.WriteAsync(head, 0, head.Length, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);

                var reader = new HttpReader(stream, token);
                string statusLine = await reader.ReadLineAsync().ConfigureAwait(false);
                string[] parts = statusLine?.Split(new[] { ' ' }, 3);
                if (parts == null || parts.Length < 2 || !parts[0].StartsWith("HTTP/1.", StringComparison.Ordinal) || !int.TryParse(parts[1], out int status))
                    throw new FetchFailure("network");
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (string line = await reader.ReadLineAsync().ConfigureAwait(false); !string.IsNullOrEmpty(line); line = await reader.ReadLineAsync().ConfigureAwait(false))
                {
                    int colon = line.IndexOf(':');
                    if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }

                if (status >= 300 && status < 400 && headers.TryGetValue("Location", out string location))
                    return new Response { Redirect = new Uri(url, location).AbsoluteUri };
                if (status < 200 || status >= 300)
                {
                    headers.TryGetValue("Retry-After", out string retryAfter);
                    throw new FetchFailure(StatusReason(status), status) { RetryAfter = retryAfter };
                }

                bool chunked = headers.TryGetValue("Transfer-Encoding", out string encoding) && encoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;
                long? length = !chunked && headers.TryGetValue("Content-Length", out string lengthText) && long.TryParse(lengthText, out long parsed) ? parsed : (long?)null;
                if (length > MaxBytes) throw new FetchFailure("too-large");
                byte[] body = chunked
                    ? await reader.ReadChunkedAsync(MaxBytes).ConfigureAwait(false)
                    : await reader.ReadBodyAsync(length, MaxBytes).ConfigureAwait(false);
                if (body == null) throw new FetchFailure("too-large");
                return new Response { Bytes = body };
            }
        }

        /// <summary>Reads an HTTP/1.1 response from a stream: lines, then a body.</summary>
        private sealed class HttpReader
        {
            private const int MaxLine = 16 * 1024;
            private readonly Stream stream;
            private readonly CancellationToken token;
            private readonly byte[] buffer = new byte[64 * 1024];
            private int start, end;

            public HttpReader(Stream stream, CancellationToken token)
            {
                this.stream = stream;
                this.token = token;
            }

            private async Task<bool> FillAsync()
            {
                if (start < end) return true;
                start = 0;
                end = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                return end > 0;
            }

            /// <summary>A line without its CRLF, or null at the end of the stream.</summary>
            public async Task<string> ReadLineAsync()
            {
                var line = new List<byte>();
                while (await FillAsync().ConfigureAwait(false))
                {
                    byte b = buffer[start++];
                    if (b == '\n')
                    {
                        if (line.Count > 0 && line[line.Count - 1] == '\r') line.RemoveAt(line.Count - 1);
                        return Encoding.ASCII.GetString(line.ToArray());
                    }
                    line.Add(b);
                    if (line.Count > MaxLine) throw new FetchFailure("network");
                }
                return line.Count > 0 ? Encoding.ASCII.GetString(line.ToArray()) : null;
            }

            /// <summary>The body: <paramref name="length"/> bytes, or up to the end. Null if over <paramref name="max"/>.</summary>
            public async Task<byte[]> ReadBodyAsync(long? length, int max)
            {
                var body = new MemoryStream();
                while ((length == null || body.Length < length) && await FillAsync().ConfigureAwait(false))
                {
                    int take = end - start;
                    if (length != null) take = (int)Math.Min(take, length.Value - body.Length);
                    if (body.Length + take > max) return null;
                    body.Write(buffer, start, take);
                    start += take;
                }
                if (length != null && body.Length < length) throw new FetchFailure("network");
                return body.ToArray();
            }

            public async Task<byte[]> ReadChunkedAsync(int max)
            {
                var body = new MemoryStream();
                while (true)
                {
                    string sizeLine = await ReadLineAsync().ConfigureAwait(false);
                    if (sizeLine == null) throw new FetchFailure("network");
                    int semicolon = sizeLine.IndexOf(';');
                    if (semicolon >= 0) sizeLine = sizeLine.Substring(0, semicolon);
                    if (!long.TryParse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long size) || size < 0)
                        throw new FetchFailure("network");
                    if (size == 0) return body.ToArray();
                    if (body.Length + size > max) return null;
                    byte[] chunk = await ReadBodyAsync(size, max).ConfigureAwait(false);
                    body.Write(chunk, 0, chunk.Length);
                    await ReadLineAsync().ConfigureAwait(false); // the CRLF after the chunk
                }
            }
        }
    }
}
