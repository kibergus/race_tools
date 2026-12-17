using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BrBrDbTelemetry.LiveFeedback
{
    public sealed class LiveStreamServer : IDisposable
    {
        private readonly int _requestedPort;
        private readonly Action<string, Dictionary<string, string>, List<Brt1Channel>, string> _onHeader;
        private readonly Action<string, List<DecodedSample>> _onSamples;
        private readonly Action<string, List<DecodedGazeSample>> _onGazeSamples;
        private readonly Func<Dictionary<string, object>> _statusProvider;
        private readonly Action _onShutdownRequest;

        private readonly object _callbackLock = new object();
        private readonly object _connLock = new object();
        private int _activeConnections = 0;

        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private Task _acceptTask;

        public OverlayStateHub OverlayHub { get; }
        public int RequestedPort => _requestedPort;

        public int BoundPort
        {
            get
            {
                var l = _listener;
                if (l != null && l.LocalEndpoint is IPEndPoint ep)
                    return ep.Port;
                return _requestedPort;
            }
        }

        public int ActiveConnections
        {
            get
            {
                lock (_connLock)
                    return _activeConnections;
            }
        }

        public LiveStreamServer(
            int port = LiveFeedbackConfig.DefaultPort,
            Action<string, Dictionary<string, string>, List<Brt1Channel>, string> onHeader = null,
            Action<string, List<DecodedSample>> onSamples = null,
            Action<string, List<DecodedGazeSample>> onGazeSamples = null,
            OverlayStateHub overlayHub = null,
            Func<Dictionary<string, object>> statusProvider = null,
            Action onShutdownRequest = null)
        {
            _requestedPort = port;
            _onHeader = onHeader;
            _onSamples = onSamples;
            _onGazeSamples = onGazeSamples;
            OverlayHub = overlayHub;
            _statusProvider = statusProvider;
            _onShutdownRequest = onShutdownRequest;
        }

        public void Start()
        {
            if (_listener != null)
                return;

            // Bind strictly on loopback (127.0.0.1) so the local stream server is never externally accessible.
            var listener = new TcpListener(IPAddress.Loopback, _requestedPort);
            listener.ExclusiveAddressUse = true;
            listener.Start();

            _listener = listener;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, token));
        }

        public void Stop()
        {
            var cts = _cts;
            var listener = _listener;
            var acceptTask = _acceptTask;
            _cts = null;
            _listener = null;
            _acceptTask = null;

            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }

            OverlayHub?.CloseAllClients();

            if (listener != null)
            {
                try { listener.Stop(); } catch { }
            }

            if (acceptTask != null)
            {
                try { acceptTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            }

            cts?.Dispose();
        }

        public void Dispose() => Stop();

        public static bool ProbeHealth(int port)
        {
            if (port <= 0)
                return false;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
                using var resp = http.GetAsync($"http://127.0.0.1:{port}/health").GetAwaiter().GetResult();
                return (int)resp.StatusCode == 200;
            }
            catch
            {
                return false;
            }
        }

        public static bool RequestLocalShutdown(int port)
        {
            if (port <= 0)
                return false;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(800) };
                using var content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var resp = http.PostAsync($"http://127.0.0.1:{port}/api/shutdown", content).GetAwaiter().GetResult();
                return (int)resp.StatusCode == 200;
            }
            catch
            {
                return false;
            }
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (token.IsCancellationRequested)
                        break;
                    continue;
                }

                // Defense-in-depth: reject any non-loopback peer.
                if (client.Client.RemoteEndPoint is not IPEndPoint remoteEp ||
                    !IPAddress.IsLoopback(remoteEp.Address))
                {
                    try { client.Dispose(); } catch { }
                    continue;
                }

                try { client.NoDelay = true; } catch { }
                _ = Task.Run(() => HandleClientAsync(client, token));
            }
        }

        private void OnStreamOpen()
        {
            lock (_connLock)
                _activeConnections++;
        }

        private void OnStreamClose()
        {
            lock (_connLock)
                _activeConnections = Math.Max(0, _activeConnections - 1);
        }

        private void DispatchHeader(
            string sessionKey,
            Dictionary<string, string> metadata,
            List<Brt1Channel> channels,
            string apiKey)
        {
            if (_onHeader == null)
                return;
            lock (_callbackLock)
                _onHeader(sessionKey, metadata, channels, apiKey);
        }

        private void DispatchSamples(string sessionKey, List<DecodedSample> samples)
        {
            if (_onSamples == null || samples == null || samples.Count == 0)
                return;
            lock (_callbackLock)
                _onSamples(sessionKey, samples);
        }

        private void DispatchGazeSamples(string sessionKey, List<DecodedGazeSample> samples)
        {
            if (_onGazeSamples == null || samples == null || samples.Count == 0)
                return;
            lock (_callbackLock)
                _onGazeSamples(sessionKey, samples);
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken token)
        {
            using (client)
            {
                try
                {
                    using var netStream = client.GetStream();
                    var reader = new BufferedHttpStreamReader(netStream);
                    var req = await reader.ReadRequestHeaderAsync(token).ConfigureAwait(false);
                    if (req == null)
                        return;

                    string path = ExtractPath(req.Target);

                    if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        if (path == "/health")
                        {
                            var payload = new Dictionary<string, object> { ["status"] = "ok" };
                            if (_statusProvider != null)
                            {
                                try
                                {
                                    var extra = _statusProvider();
                                    if (extra != null)
                                    {
                                        foreach (var kvp in extra)
                                            payload[kvp.Key] = kvp.Value;
                                    }
                                }
                                catch { }
                            }
                            await SendJsonAsync(netStream, 200, JsonSerializer.Serialize(payload), token).ConfigureAwait(false);
                            return;
                        }
                        if (path == "/overlay" || path == "/overlay/")
                        {
                            await SendHtmlAsync(netStream, OverlayStateHub.OverlayHtml, token).ConfigureAwait(false);
                            return;
                        }
                        if (path == "/events")
                        {
                            await ServeSseAsync(netStream, token).ConfigureAwait(false);
                            return;
                        }
                        await SendJsonAsync(netStream, 404, "{\"error\":\"Not found\"}", token).ConfigureAwait(false);
                        return;
                    }

                    if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
                    {
                        if (path == "/api/shutdown")
                        {
                            await SendJsonAsync(netStream, 200, "{\"status\":\"shutting_down\"}", token).ConfigureAwait(false);
                            Action target = _onShutdownRequest ?? Stop;
                            _ = Task.Run(target);
                            return;
                        }

                        if (path != "/api/upload/stream")
                        {
                            await SendJsonAsync(netStream, 404, "{\"error\":\"Not found\"}", token).ConfigureAwait(false);
                            return;
                        }

                        await HandleUploadStreamAsync(netStream, reader, req, token).ConfigureAwait(false);
                        return;
                    }

                    await SendJsonAsync(netStream, 405, "{\"error\":\"Method not allowed\"}", token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
            }
        }

        private async Task HandleUploadStreamAsync(
            NetworkStream netStream,
            BufferedHttpStreamReader reader,
            HttpRequestHeader req,
            CancellationToken token)
        {
            string apiKey = req.GetHeader("X-API-Key").Trim();
            string contentEncoding = req.GetHeader("Content-Encoding").Trim().ToLowerInvariant();

            if (contentEncoding != "" &&
                contentEncoding != "identity" &&
                contentEncoding != "br" &&
                contentEncoding != "brotli" &&
                contentEncoding != "gzip" &&
                contentEncoding != "x-gzip" &&
                contentEncoding != "deflate" &&
                contentEncoding != "zlib")
            {
                await SendJsonAsync(
                    netStream,
                    400,
                    JsonSerializer.Serialize(new { error = $"Unsupported Content-Encoding: {contentEncoding}" }),
                    token).ConfigureAwait(false);
                return;
            }

            var decoder = new Brt1IncrementalDecoder();
            string sessionKey = null;
            int seenSamples = 0;
            bool eosSeen = false;

            void ProcessPlainBytes(ReadOnlySpan<byte> plain)
            {
                if (plain.IsEmpty)
                    return;
                decoder.Feed(plain);
                var (newMeta, samples, eos) = decoder.PopChunks();
                var gazeSamples = decoder.PopGazeSamples();
                if (newMeta != null)
                {
                    sessionKey = Brt1IncrementalDecoder.ComputeSessionKey(newMeta);
                    if (string.IsNullOrEmpty(decoder.StreamName))
                        DispatchHeader(sessionKey, newMeta, decoder.Channels, apiKey);
                }
                if (sessionKey != null)
                {
                    if (samples.Count > 0)
                        DispatchSamples(sessionKey, samples);
                    if (gazeSamples.Count > 0)
                        DispatchGazeSamples(sessionKey, gazeSamples);
                }
                seenSamples += decoder.LastRowCount;
                if (eos)
                    eosSeen = true;
            }

            OnStreamOpen();
            try
            {
                if (contentEncoding == "" || contentEncoding == "identity")
                {
                    await foreach (var chunk in reader.ReadBodyChunksAsync(req, token).ConfigureAwait(false))
                    {
                        if (token.IsCancellationRequested)
                            break;
                        if (eosSeen)
                            continue;
                        ProcessPlainBytes(chunk.Span);
                    }
                }
                else if (contentEncoding == "br" || contentEncoding == "brotli")
                {
                    using var brotli = new BrotliDecoder();
                    var outBuf = new byte[16384];
                    await foreach (var chunk in reader.ReadBodyChunksAsync(req, token).ConfigureAwait(false))
                    {
                        if (token.IsCancellationRequested)
                            break;
                        if (eosSeen)
                            continue;

                        ReadOnlyMemory<byte> remaining = chunk;
                        while (!remaining.IsEmpty)
                        {
                            var status = brotli.Decompress(
                                remaining.Span,
                                outBuf,
                                out int bytesConsumed,
                                out int bytesWritten);

                            if (bytesWritten > 0)
                                ProcessPlainBytes(outBuf.AsSpan(0, bytesWritten));

                            if (bytesConsumed > 0)
                                remaining = remaining.Slice(bytesConsumed);

                            if (status == OperationStatus.InvalidData)
                            {
                                throw new InvalidDataException("Invalid Brotli compressed stream.");
                            }
                            if (status == OperationStatus.Done || status == OperationStatus.NeedMoreData)
                            {
                                if (bytesConsumed == 0 && bytesWritten == 0)
                                    break;
                            }
                        }
                    }

                    if (!token.IsCancellationRequested && !eosSeen)
                    {
                        while (true)
                        {
                            var status = brotli.Decompress(
                                ReadOnlySpan<byte>.Empty,
                                outBuf,
                                out _,
                                out int bytesWritten);
                            if (bytesWritten > 0)
                                ProcessPlainBytes(outBuf.AsSpan(0, bytesWritten));
                            if (status != OperationStatus.DestinationTooSmall || bytesWritten == 0)
                                break;
                        }
                    }
                }
                else
                {
                    using var bodyStream = new AsyncChunkBodyStream(reader, req, token);
                    Stream decompStream;
                    if (contentEncoding == "gzip" || contentEncoding == "x-gzip")
                    {
                        decompStream = new GZipStream(bodyStream, CompressionMode.Decompress, leaveOpen: true);
                    }
                    else
                    {
                        decompStream = CreateDeflateOrZlibStream(bodyStream);
                    }

                    using (decompStream)
                    {
                        var outBuf = new byte[16384];
                        while (!token.IsCancellationRequested)
                        {
                            int n = decompStream.Read(outBuf, 0, outBuf.Length);
                            if (n <= 0)
                                break;
                            if (!eosSeen)
                                ProcessPlainBytes(outBuf.AsSpan(0, n));
                        }
                    }
                }
            }
            catch (EndOfStreamException)
            {
                await SendJsonAsync(netStream, 400, "{\"error\":\"Incomplete stream.\"}", token).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not IOException && ex is not SocketException && ex is not OperationCanceledException)
            {
                await SendJsonAsync(
                    netStream,
                    400,
                    JsonSerializer.Serialize(new { error = ex.Message }),
                    token).ConfigureAwait(false);
                return;
            }
            finally
            {
                OnStreamClose();
            }

            await SendJsonAsync(
                netStream,
                200,
                JsonSerializer.Serialize(new { status = "ok", samples = seenSamples }),
                token).ConfigureAwait(false);
        }

        private static Stream CreateDeflateOrZlibStream(Stream inner)
        {
            var peekBuf = new byte[2];
            int totalRead = 0;
            while (totalRead < 2)
            {
                int n = inner.Read(peekBuf, totalRead, 2 - totalRead);
                if (n <= 0)
                    break;
                totalRead += n;
            }

            var prefixed = new PrefixedStream(peekBuf, totalRead, inner);
            if (totalRead == 2 && (peekBuf[0] & 0x0F) == 8 && (((peekBuf[0] << 8) + peekBuf[1]) % 31 == 0))
                return new ZLibStream(prefixed, CompressionMode.Decompress, leaveOpen: false);
            return new DeflateStream(prefixed, CompressionMode.Decompress, leaveOpen: false);
        }

        private async Task ServeSseAsync(NetworkStream netStream, CancellationToken token)
        {
            string headers =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/event-stream; charset=utf-8\r\n" +
                "Cache-Control: no-cache\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Connection: close\r\n\r\n";

            byte[] hdrBytes = Encoding.ASCII.GetBytes(headers);
            await netStream.WriteAsync(hdrBytes, token).ConfigureAwait(false);
            await netStream.FlushAsync(token).ConfigureAwait(false);

            if (OverlayHub == null)
            {
                byte[] initLine = Encoding.UTF8.GetBytes("data: {\"type\":\"init\"}\n\n");
                await netStream.WriteAsync(initLine, token).ConfigureAwait(false);
                await netStream.FlushAsync(token).ConfigureAwait(false);
                try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                return;
            }

            var (ch, initPayload) = OverlayHub.RegisterClient();
            try
            {
                byte[] initBytes = Encoding.UTF8.GetBytes($"data: {initPayload}\n\n");
                await netStream.WriteAsync(initBytes, token).ConfigureAwait(false);
                await netStream.FlushAsync(token).ConfigureAwait(false);

                while (!token.IsCancellationRequested)
                {
                    if (!await ch.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                        break;
                    while (ch.Reader.TryRead(out string msg))
                    {
                        byte[] line = Encoding.UTF8.GetBytes($"data: {msg}\n\n");
                        await netStream.WriteAsync(line, token).ConfigureAwait(false);
                    }
                    await netStream.FlushAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            finally
            {
                OverlayHub.UnregisterClient(ch);
            }
        }

        private static string ExtractPath(string target)
        {
            if (string.IsNullOrEmpty(target))
                return "/";
            int qIdx = target.IndexOf('?');
            string path = qIdx >= 0 ? target.Substring(0, qIdx) : target;
            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
                    return uri.AbsolutePath;
            }
            return path;
        }

        private static async Task SendJsonAsync(NetworkStream stream, int statusCode, string json, CancellationToken token)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            await SendResponseAsync(stream, statusCode, "application/json", null, body, token).ConfigureAwait(false);
        }

        private static async Task SendHtmlAsync(NetworkStream stream, string html, CancellationToken token)
        {
            byte[] body = Encoding.UTF8.GetBytes(html);
            await SendResponseAsync(stream, 200, "text/html; charset=utf-8", "no-store", body, token).ConfigureAwait(false);
        }

        private static async Task SendResponseAsync(
            NetworkStream stream,
            int statusCode,
            string contentType,
            string cacheControl,
            byte[] body,
            CancellationToken token)
        {
            string reason = statusCode switch
            {
                200 => "OK",
                400 => "Bad Request",
                403 => "Forbidden",
                404 => "Not Found",
                405 => "Method Not Allowed",
                _ => "Error",
            };

            var sb = new StringBuilder();
            sb.Append($"HTTP/1.1 {statusCode} {reason}\r\n");
            sb.Append($"Content-Type: {contentType}\r\n");
            if (!string.IsNullOrEmpty(cacheControl))
                sb.Append($"Cache-Control: {cacheControl}\r\n");
            sb.Append($"Content-Length: {body.Length}\r\n");
            sb.Append("Connection: close\r\n\r\n");

            byte[] hdr = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(hdr, token).ConfigureAwait(false);
            if (body.Length > 0)
                await stream.WriteAsync(body, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        private sealed class HttpRequestHeader
        {
            public string Method { get; init; }
            public string Target { get; init; }
            public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public string GetHeader(string name) =>
                Headers.TryGetValue(name, out string v) ? v : "";
        }

        private sealed class BufferedHttpStreamReader
        {
            private readonly Stream _stream;
            private readonly byte[] _buf = new byte[8192];
            private int _pos = 0;
            private int _len = 0;

            public BufferedHttpStreamReader(Stream stream)
            {
                _stream = stream;
            }

            public async Task<HttpRequestHeader> ReadRequestHeaderAsync(CancellationToken token)
            {
                var headerBytes = new MemoryStream();
                int matchState = 0;
                while (headerBytes.Length < 65536)
                {
                    if (_pos >= _len)
                    {
                        _pos = 0;
                        _len = await _stream.ReadAsync(_buf, 0, _buf.Length, token).ConfigureAwait(false);
                        if (_len == 0)
                            return null;
                    }

                    byte b = _buf[_pos++];
                    headerBytes.WriteByte(b);

                    if (b == '\r' && (matchState == 0 || matchState == 2))
                        matchState++;
                    else if (b == '\n' && (matchState == 1 || matchState == 3))
                    {
                        matchState++;
                        if (matchState == 4)
                            break;
                    }
                    else if (b == '\n' && matchState == 0)
                    {
                        // Handle bare \n\n defensively
                        matchState = 2;
                    }
                    else
                    {
                        matchState = 0;
                    }
                }

                string raw = Encoding.ASCII.GetString(headerBytes.ToArray());
                string[] lines = raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
                    return null;

                string[] reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (reqParts.Length < 2)
                    return null;

                var req = new HttpRequestHeader
                {
                    Method = reqParts[0],
                    Target = reqParts[1],
                };

                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (string.IsNullOrEmpty(line))
                        break;
                    int colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        string k = line.Substring(0, colon).Trim();
                        string v = line.Substring(colon + 1).Trim();
                        req.Headers[k] = v;
                    }
                }

                return req;
            }

            private async ValueTask<int> ReadByteAsync(CancellationToken token)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, 0, _buf.Length, token).ConfigureAwait(false);
                    if (_len == 0)
                        return -1;
                }
                return _buf[_pos++];
            }

            private async Task<string> ReadLineAsync(CancellationToken token)
            {
                var sb = new StringBuilder();
                while (sb.Length < 65536)
                {
                    int b = await ReadByteAsync(token).ConfigureAwait(false);
                    if (b < 0)
                        break;
                    if (b == '\n')
                        break;
                    if (b != '\r')
                        sb.Append((char)b);
                }
                return sb.ToString();
            }

            private async Task<byte[]> ReadExactAsync(int count, CancellationToken token)
            {
                var result = new byte[count];
                int offset = 0;
                while (offset < count)
                {
                    if (_pos < _len)
                    {
                        int avail = Math.Min(_len - _pos, count - offset);
                        Buffer.BlockCopy(_buf, _pos, result, offset, avail);
                        _pos += avail;
                        offset += avail;
                        continue;
                    }
                    int read = await _stream.ReadAsync(result, offset, count - offset, token).ConfigureAwait(false);
                    if (read == 0)
                        throw new EndOfStreamException("Unexpected EOF while reading HTTP body.");
                    offset += read;
                }
                return result;
            }

            private async Task<int> ReadSomeAsync(byte[] dst, int maxBytes, CancellationToken token)
            {
                if (_pos < _len)
                {
                    int avail = Math.Min(_len - _pos, maxBytes);
                    Buffer.BlockCopy(_buf, _pos, dst, 0, avail);
                    _pos += avail;
                    return avail;
                }
                return await _stream.ReadAsync(dst, 0, Math.Min(dst.Length, maxBytes), token).ConfigureAwait(false);
            }

            public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadBodyChunksAsync(
                HttpRequestHeader req,
                [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
            {
                string te = req.GetHeader("Transfer-Encoding").ToLowerInvariant();
                if (te.Contains("chunked"))
                {
                    while (true)
                    {
                        string line = await ReadLineAsync(token).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            if (_len == 0 && _pos == 0)
                                break;
                            continue;
                        }
                        int semi = line.IndexOf(';');
                        string sizePart = (semi >= 0 ? line.Substring(0, semi) : line).Trim();
                        if (string.IsNullOrEmpty(sizePart))
                            continue;
                        int chunkSize = Convert.ToInt32(sizePart, 16);
                        if (chunkSize == 0)
                        {
                            while (true)
                            {
                                string trailer = await ReadLineAsync(token).ConfigureAwait(false);
                                if (string.IsNullOrEmpty(trailer))
                                    break;
                            }
                            break;
                        }
                        byte[] data = await ReadExactAsync(chunkSize, token).ConfigureAwait(false);
                        await ReadLineAsync(token).ConfigureAwait(false); // CRLF after chunk
                        yield return data;
                    }
                    yield break;
                }

                string clRaw = req.GetHeader("Content-Length");
                if (!string.IsNullOrEmpty(clRaw) && long.TryParse(clRaw, out long remaining))
                {
                    var tmp = new byte[4096];
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(4096, remaining);
                        int n = await ReadSomeAsync(tmp, toRead, token).ConfigureAwait(false);
                        if (n <= 0)
                            break;
                        remaining -= n;
                        var copy = new byte[n];
                        Buffer.BlockCopy(tmp, 0, copy, 0, n);
                        yield return copy;
                    }
                    yield break;
                }

                var eofBuf = new byte[4096];
                while (true)
                {
                    int n = await ReadSomeAsync(eofBuf, eofBuf.Length, token).ConfigureAwait(false);
                    if (n <= 0)
                        break;
                    var copy = new byte[n];
                    Buffer.BlockCopy(eofBuf, 0, copy, 0, n);
                    yield return copy;
                }
            }
        }

        private sealed class AsyncChunkBodyStream : Stream
        {
            private readonly IAsyncEnumerator<ReadOnlyMemory<byte>> _enum;
            private ReadOnlyMemory<byte> _curr = ReadOnlyMemory<byte>.Empty;
            private int _offset = 0;

            public AsyncChunkBodyStream(BufferedHttpStreamReader reader, HttpRequestHeader req, CancellationToken token)
            {
                _enum = reader.ReadBodyChunksAsync(req, token).GetAsyncEnumerator(token);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                while (_offset >= _curr.Length)
                {
                    if (!_enum.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                        return 0;
                    _curr = _enum.Current;
                    _offset = 0;
                }
                int copyLen = Math.Min(count, _curr.Length - _offset);
                _curr.Span.Slice(_offset, copyLen).CopyTo(buffer.AsSpan(offset, copyLen));
                _offset += copyLen;
                return copyLen;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _enum.DisposeAsync().AsTask().GetAwaiter().GetResult();
                base.Dispose(disposing);
            }
        }

        private sealed class PrefixedStream : Stream
        {
            private readonly byte[] _prefix;
            private readonly int _prefixLen;
            private int _prefixPos;
            private readonly Stream _inner;

            public PrefixedStream(byte[] prefix, int prefixLen, Stream inner)
            {
                _prefix = prefix;
                _prefixLen = prefixLen;
                _inner = inner;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_prefixPos < _prefixLen)
                {
                    int n = Math.Min(count, _prefixLen - _prefixPos);
                    Buffer.BlockCopy(_prefix, _prefixPos, buffer, offset, n);
                    _prefixPos += n;
                    return n;
                }
                return _inner.Read(buffer, offset, count);
            }
        }
    }
}
