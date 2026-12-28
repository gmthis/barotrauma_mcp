using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;

namespace BarotraumaMcp.Core.Transport;

/// <summary>
/// Pure .NET 8 BCL Streamable HTTP MCP server built directly on <see cref="TcpListener"/>.
/// Avoids Windows http.sys / URLACL permission issues and requires zero external NuGet dependencies.
/// </summary>
public sealed class McpHttpServer : IDisposable
{
    private const string SessionIdHeader = "Mcp-Session-Id";
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxBodyBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan KeepAliveIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly byte[] Continue100Bytes = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly McpServerOptions _options;
    private readonly McpToolRegistry _toolRegistry;
    private readonly McpRequestProcessor _processor;
    private readonly object _lifecycleLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;
    private bool _disposed;

    public bool IsRunning => _listener is not null && _cts is { IsCancellationRequested: false };
    public McpServerOptions Options => _options;

    public McpHttpServer(McpToolRegistry toolRegistry, McpServerOptions? options = null)
    {
        _toolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        _options = options ?? new McpServerOptions();
        _processor = new McpRequestProcessor(_toolRegistry, _options);
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning)
            {
                return;
            }

            var ip = ResolveBindAddress(_options.Host);
            var listener = new TcpListener(ip, _options.Port);
            listener.Start();

            _listener = listener;
            _cts = new CancellationTokenSource();
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));

            _options.LogInfo?.Invoke($"MCP Streamable HTTP server listening on {_options.EndpointUrl}");
        }
    }

    public void Stop()
    {
        Task? loopTask;
        CancellationTokenSource? cts;
        TcpListener? listener;

        lock (_lifecycleLock)
        {
            listener = _listener;
            cts = _cts;
            loopTask = _acceptLoopTask;
            _listener = null;
            _cts = null;
            _acceptLoopTask = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
        }

        if (listener is not null)
        {
            try { listener.Stop(); } catch { /* ignore */ }
        }

        if (loopTask is not null)
        {
            try { loopTask.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignore */ }
        }

        cts?.Dispose();
        _options.LogInfo?.Invoke("MCP Streamable HTTP server stopped.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private static IPAddress ResolveBindAddress(string host)
    {
        if (string.IsNullOrWhiteSpace(host) ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            return ip;
        }

        return IPAddress.Loopback;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _options.LogError?.Invoke($"MCP TCP accept error: {ex.Message}", ex);
                continue;
            }

            _ = Task.Run(() => HandleConnectionSafeAsync(client, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleConnectionSafeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            var connBuffer = new ConnectionReadBuffer();

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    HttpRequestPayload? request;
                    using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        idleCts.CancelAfter(KeepAliveIdleTimeout);
                        try
                        {
                            request = await ReadHttpRequestAsync(stream, connBuffer, idleCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // Keep-alive idle timeout expired cleanly
                            break;
                        }
                    }

                    if (request is null)
                    {
                        break;
                    }

                    var keepAlive = ShouldKeepAlive(request);
                    var response = await RouteRequestAsync(request, cancellationToken).ConfigureAwait(false);
                    await WriteHttpResponseAsync(stream, response, keepAlive, cancellationToken).ConfigureAwait(false);

                    if (!keepAlive)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Server shutting down
            }
            catch (IOException)
            {
                // Client disconnected
            }
            catch (Exception ex)
            {
                _options.LogError?.Invoke($"Unhandled MCP HTTP error: {ex.Message}", ex);
                try
                {
                    var err = HttpResponsePayload.Json(
                        HttpStatusCode.InternalServerError,
                        JsonRpcResponse.Failure(null, JsonRpcErrorCodes.InternalError, "Internal server error."));
                    await WriteHttpResponseAsync(stream, err, keepAlive: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore write failures on broken socket
                }
            }
            finally
            {
                connBuffer.Dispose();
            }
        }
    }

    private static bool ShouldKeepAlive(HttpRequestPayload request)
    {
        if (request.Headers.TryGetValue("Connection", out var connHeader))
        {
            if (connHeader.Contains("close", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (connHeader.Contains("keep-alive", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return !string.Equals(request.HttpVersion, "HTTP/1.0", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponsePayload> RouteRequestAsync(HttpRequestPayload request, CancellationToken cancellationToken)
    {
        var path = NormalizePath(request.Path);
        var method = request.Method.ToUpperInvariant();

        if (method == "OPTIONS")
        {
            return HttpResponsePayload.Empty(HttpStatusCode.NoContent);
        }

        if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase) && method == "GET")
        {
            return HttpResponsePayload.Json(HttpStatusCode.OK, new
            {
                status = "ok",
                server = _options.ServerInfo.Name,
                version = _options.ServerInfo.Version,
                endpoint = _options.EndpointUrl,
                toolsCount = _toolRegistry.Count
            });
        }

        if (!string.Equals(path, _options.NormalizedEndpointPath, StringComparison.OrdinalIgnoreCase))
        {
            return HttpResponsePayload.Json(HttpStatusCode.NotFound, new
            {
                error = "Not Found",
                endpoint = _options.NormalizedEndpointPath
            });
        }

        switch (method)
        {
            case "POST":
                return await HandleMcpPostAsync(request, cancellationToken).ConfigureAwait(false);

            case "GET":
                return HandleMcpGet(request);

            case "DELETE":
                return HandleMcpDelete(request);

            default:
                var res = HttpResponsePayload.Empty(HttpStatusCode.MethodNotAllowed);
                res.Headers["Allow"] = "POST, GET, DELETE, OPTIONS";
                return res;
        }
    }

    private HttpResponsePayload HandleMcpGet(HttpRequestPayload request)
    {
        request.Headers.TryGetValue("Accept", out var accept);
        if (!string.IsNullOrEmpty(accept) &&
            accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            // Per MCP Streamable HTTP spec, servers without a standalone SSE stream return 405.
            var res = HttpResponsePayload.Empty(HttpStatusCode.MethodNotAllowed);
            res.Headers["Allow"] = "POST, DELETE, OPTIONS";
            return res;
        }

        return HttpResponsePayload.Json(HttpStatusCode.OK, new
        {
            status = "ok",
            transport = "streamable-http",
            server = _options.ServerInfo.Name,
            version = _options.ServerInfo.Version,
            toolsCount = _toolRegistry.Count
        });
    }

    private HttpResponsePayload HandleMcpDelete(HttpRequestPayload request)
    {
        if (request.Headers.TryGetValue(SessionIdHeader, out var sessionId) &&
            !string.IsNullOrWhiteSpace(sessionId))
        {
            _processor.RemoveSession(sessionId);
        }

        return HttpResponsePayload.Empty(HttpStatusCode.NoContent);
    }

    private async Task<HttpResponsePayload> HandleMcpPostAsync(HttpRequestPayload request, CancellationToken cancellationToken)
    {
        if (IsWhitespaceOnlyUtf8(request.BodyBytes.Span))
        {
            return HttpResponsePayload.Json(
                HttpStatusCode.BadRequest,
                JsonRpcResponse.Failure(null, JsonRpcErrorCodes.InvalidRequest, "Empty request body."));
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(request.BodyBytes);
        }
        catch (JsonException ex)
        {
            return HttpResponsePayload.Json(
                HttpStatusCode.BadRequest,
                JsonRpcResponse.Failure(null, JsonRpcErrorCodes.ParseError, $"Invalid JSON: {ex.Message}"));
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var responses = new List<JsonRpcResponse>();
                string? assignedSessionId = null;

                foreach (var element in root.EnumerateArray())
                {
                    var req = DeserializeRequest(element);
                    if (req is null)
                    {
                        responses.Add(JsonRpcResponse.Failure(null, JsonRpcErrorCodes.InvalidRequest, "Invalid JSON-RPC request object."));
                        continue;
                    }

                    var outcome = await _processor.ProcessAsync(req, cancellationToken).ConfigureAwait(false);
                    assignedSessionId ??= outcome.AssignedSessionId;
                    if (outcome.Response is not null)
                    {
                        responses.Add(outcome.Response);
                    }
                }

                var batchResponse = responses.Count == 0
                    ? HttpResponsePayload.Empty(HttpStatusCode.Accepted)
                    : HttpResponsePayload.Json(HttpStatusCode.OK, responses);

                AttachSessionHeader(request, batchResponse, assignedSessionId);
                return batchResponse;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                return HttpResponsePayload.Json(
                    HttpStatusCode.BadRequest,
                    JsonRpcResponse.Failure(null, JsonRpcErrorCodes.InvalidRequest, "JSON-RPC payload must be an object or array."));
            }

            var singleRequest = DeserializeRequest(root);
            if (singleRequest is null)
            {
                return HttpResponsePayload.Json(
                    HttpStatusCode.BadRequest,
                    JsonRpcResponse.Failure(null, JsonRpcErrorCodes.InvalidRequest, "Invalid JSON-RPC request object."));
            }

            var singleOutcome = await _processor.ProcessAsync(singleRequest, cancellationToken).ConfigureAwait(false);
            var response = singleOutcome.Response is null
                ? HttpResponsePayload.Empty(HttpStatusCode.Accepted)
                : HttpResponsePayload.Json(HttpStatusCode.OK, singleOutcome.Response);

            AttachSessionHeader(request, response, singleOutcome.AssignedSessionId);
            return response;
        }
    }

    private static void AttachSessionHeader(HttpRequestPayload request, HttpResponsePayload response, string? assignedSessionId)
    {
        if (!string.IsNullOrWhiteSpace(assignedSessionId))
        {
            response.Headers[SessionIdHeader] = assignedSessionId;
            return;
        }

        if (request.Headers.TryGetValue(SessionIdHeader, out var incomingSessionId) &&
            !string.IsNullOrWhiteSpace(incomingSessionId))
        {
            response.Headers[SessionIdHeader] = incomingSessionId;
        }
    }

    private static string NormalizePath(string target)
    {
        var queryIdx = target.IndexOf('?');
        var pathOnly = queryIdx >= 0 ? target[..queryIdx] : target;
        if (string.IsNullOrEmpty(pathOnly))
        {
            return "/";
        }

        return pathOnly.Length > 1 ? pathOnly.TrimEnd('/') : pathOnly;
    }

    private static JsonRpcRequest? DeserializeRequest(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        try
        {
            return element.Deserialize<JsonRpcRequest>(JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsWhitespaceOnlyUtf8(ReadOnlySpan<byte> span)
    {
        for (var i = 0; i < span.Length; i++)
        {
            var b = span[i];
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }
        return true;
    }

    private static async Task<HttpRequestPayload?> ReadHttpRequestAsync(
        NetworkStream stream,
        ConnectionReadBuffer connBuffer,
        CancellationToken cancellationToken)
    {
        var headerEnd = FindHeaderTerminator(connBuffer.Buffer, connBuffer.Offset, connBuffer.Count);

        while (headerEnd < 0)
        {
            var read = await connBuffer.FillFromStreamAsync(stream, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            if (connBuffer.Count > MaxHeaderBytes)
            {
                throw new InvalidOperationException("HTTP headers exceed maximum allowed size.");
            }

            headerEnd = FindHeaderTerminator(connBuffer.Buffer, connBuffer.Offset, connBuffer.Count);
        }

        var headerLength = headerEnd - connBuffer.Offset;
        var headerText = Encoding.ASCII.GetString(connBuffer.Buffer, connBuffer.Offset, headerLength);
        connBuffer.Consume(headerLength + 4);

        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        var requestLineParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length < 2)
        {
            return null;
        }

        var method = requestLineParts[0];
        var path = requestLineParts[1];
        var httpVersion = requestLineParts.Length >= 3 ? requestLineParts[2] : "HTTP/1.1";
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[key] = value;
        }

        if (headers.TryGetValue("Expect", out var expect) &&
            expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
        {
            await stream.WriteAsync(Continue100Bytes, cancellationToken).ConfigureAwait(false);
        }

        ReadOnlyMemory<byte> bodyBytes = ReadOnlyMemory<byte>.Empty;

        if (headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            bodyBytes = await ReadChunkedBodyAsync(stream, connBuffer, cancellationToken).ConfigureAwait(false);
        }
        else if (headers.TryGetValue("Content-Length", out var clText) &&
                 int.TryParse(clText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLength) &&
                 contentLength > 0)
        {
            if (contentLength > MaxBodyBytes)
            {
                throw new InvalidOperationException("HTTP request body exceeds maximum allowed size.");
            }

            var bodyArr = new byte[contentLength];
            var offset = connBuffer.TakeAvailable(bodyArr, 0, contentLength);
            while (offset < contentLength)
            {
                var read = await stream.ReadAsync(bodyArr.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                offset += read;
            }
            bodyBytes = bodyArr.AsMemory(0, offset);
        }

        return new HttpRequestPayload(method, path, httpVersion, headers, bodyBytes);
    }

    private static async Task<byte[]> ReadChunkedBodyAsync(
        NetworkStream stream,
        ConnectionReadBuffer connBuffer,
        CancellationToken cancellationToken)
    {
        using var decoded = new MemoryStream();

        async Task EnsureBytesAsync(int needed)
        {
            while (connBuffer.Count < needed)
            {
                var n = await connBuffer.FillFromStreamAsync(stream, cancellationToken).ConfigureAwait(false);
                if (n == 0)
                {
                    throw new EndOfStreamException("Unexpected EOF while reading chunked HTTP body.");
                }
                if (decoded.Length + connBuffer.Count > MaxBodyBytes)
                {
                    throw new InvalidOperationException("Chunked HTTP body exceeds maximum allowed size.");
                }
            }
        }

        async Task<string> ReadLineAsync()
        {
            while (true)
            {
                var buf = connBuffer.Buffer;
                var start = connBuffer.Offset;
                var end = start + connBuffer.Count;
                for (var i = start; i < end - 1; i++)
                {
                    if (buf[i] == '\r' && buf[i + 1] == '\n')
                    {
                        var line = Encoding.ASCII.GetString(buf, start, i - start);
                        connBuffer.Consume((i - start) + 2);
                        return line;
                    }
                }

                var n = await connBuffer.FillFromStreamAsync(stream, cancellationToken).ConfigureAwait(false);
                if (n == 0)
                {
                    throw new EndOfStreamException("Unexpected EOF while reading chunked line.");
                }
                if (connBuffer.Count > MaxHeaderBytes)
                {
                    throw new InvalidOperationException("Chunked line exceeds maximum allowed size.");
                }
            }
        }

        while (true)
        {
            var sizeLine = await ReadLineAsync().ConfigureAwait(false);
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0)
            {
                sizeLine = sizeLine[..semi];
            }

            if (!int.TryParse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var chunkSize))
            {
                throw new InvalidOperationException($"Invalid chunk size: '{sizeLine}'");
            }

            if (chunkSize == 0)
            {
                // Consume optional trailers until empty CRLF line so the stream stays aligned for keep-alive
                while (true)
                {
                    var trailer = await ReadLineAsync().ConfigureAwait(false);
                    if (trailer.Length == 0)
                    {
                        break;
                    }
                }
                break;
            }

            if (decoded.Length + chunkSize > MaxBodyBytes)
            {
                throw new InvalidOperationException("Chunked HTTP body exceeds maximum allowed size.");
            }

            await EnsureBytesAsync(chunkSize + 2).ConfigureAwait(false);
            decoded.Write(connBuffer.Buffer, connBuffer.Offset, chunkSize);
            connBuffer.Consume(chunkSize + 2); // skip trailing CRLF
        }

        return decoded.ToArray();
    }

    private static int FindHeaderTerminator(byte[] buffer, int offset, int count)
    {
        var end = offset + count - 4;
        for (var i = offset; i <= end; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' &&
                buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        HttpResponsePayload response,
        bool keepAlive,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(384);
        sb.Append("HTTP/1.1 ")
          .Append((int)response.StatusCode)
          .Append(' ')
          .Append(GetReasonPhrase(response.StatusCode))
          .Append("\r\n");

        if (keepAlive)
        {
            sb.Append("Connection: keep-alive\r\n");
            sb.Append("Keep-Alive: timeout=30\r\n");
        }
        else
        {
            sb.Append("Connection: close\r\n");
        }

        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: POST, GET, DELETE, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: Content-Type, Accept, Mcp-Session-Id, MCP-Protocol-Version\r\n");
        sb.Append("Access-Control-Expose-Headers: Mcp-Session-Id\r\n");

        if (!string.IsNullOrEmpty(response.ContentType))
        {
            sb.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
        }

        sb.Append("Content-Length: ").Append(response.BodyBytes.Length).Append("\r\n");

        foreach (var kvp in response.Headers)
        {
            sb.Append(kvp.Key).Append(": ").Append(kvp.Value).Append("\r\n");
        }

        sb.Append("\r\n");

        var headerStr = sb.ToString();
        var headerLen = Encoding.ASCII.GetByteCount(headerStr);
        var totalLen = headerLen + response.BodyBytes.Length;

        if (totalLen <= 256 * 1024)
        {
            var rented = ArrayPool<byte>.Shared.Rent(totalLen);
            try
            {
                Encoding.ASCII.GetBytes(headerStr, 0, headerStr.Length, rented, 0);
                if (response.BodyBytes.Length > 0)
                {
                    Buffer.BlockCopy(response.BodyBytes, 0, rented, headerLen, response.BodyBytes.Length);
                }
                await stream.WriteAsync(rented.AsMemory(0, totalLen), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        else
        {
            var headerBytes = Encoding.ASCII.GetBytes(headerStr);
            await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
            if (response.BodyBytes.Length > 0)
            {
                await stream.WriteAsync(response.BodyBytes, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class ConnectionReadBuffer : IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(8192);
        private int _offset;
        private int _count;

        public byte[] Buffer => _buffer;
        public int Offset => _offset;
        public int Count => _count;

        public async ValueTask<int> FillFromStreamAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            if (_offset > 0)
            {
                if (_count > 0)
                {
                    System.Buffer.BlockCopy(_buffer, _offset, _buffer, 0, _count);
                }
                _offset = 0;
            }

            if (_count == _buffer.Length)
            {
                var next = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                System.Buffer.BlockCopy(_buffer, 0, next, 0, _count);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = next;
            }

            var read = await stream.ReadAsync(_buffer.AsMemory(_count, _buffer.Length - _count), cancellationToken).ConfigureAwait(false);
            _count += read;
            return read;
        }

        public void Consume(int byteCount)
        {
            _offset += byteCount;
            _count -= byteCount;
            if (_count <= 0)
            {
                _offset = 0;
                _count = 0;
            }
        }

        public int TakeAvailable(byte[] destination, int destOffset, int maxBytes)
        {
            var toCopy = Math.Min(_count, maxBytes);
            if (toCopy > 0)
            {
                System.Buffer.BlockCopy(_buffer, _offset, destination, destOffset, toCopy);
                Consume(toCopy);
            }
            return toCopy;
        }

        public void Dispose()
        {
            var buf = _buffer;
            _buffer = Array.Empty<byte>();
            _offset = 0;
            _count = 0;
            if (buf.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private static string GetReasonPhrase(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.OK => "OK",
        HttpStatusCode.Accepted => "Accepted",
        HttpStatusCode.NoContent => "No Content",
        HttpStatusCode.BadRequest => "Bad Request",
        HttpStatusCode.NotFound => "Not Found",
        HttpStatusCode.MethodNotAllowed => "Method Not Allowed",
        HttpStatusCode.InternalServerError => "Internal Server Error",
        _ => statusCode.ToString()
    };

    private sealed record HttpRequestPayload(
        string Method,
        string Path,
        string HttpVersion,
        Dictionary<string, string> Headers,
        ReadOnlyMemory<byte> BodyBytes);

    private sealed class HttpResponsePayload
    {
        public HttpStatusCode StatusCode { get; init; }
        public string? ContentType { get; init; }
        public byte[] BodyBytes { get; init; } = Array.Empty<byte>();
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static HttpResponsePayload Empty(HttpStatusCode statusCode) => new()
        {
            StatusCode = statusCode
        };

        public static HttpResponsePayload Json(HttpStatusCode statusCode, object payload) => new()
        {
            StatusCode = statusCode,
            ContentType = "application/json; charset=utf-8",
            BodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions)
        };
    }
}
