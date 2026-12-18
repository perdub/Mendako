using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Mendako.Services;

namespace Mendako.Endpoints
{
    public static class LogsWebSocketEndpoints
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public static IEndpointRouteBuilder MapLogsWebSocket(this IEndpointRouteBuilder app)
        {
            // GET for HTTP/1.1 WebSocket upgrade; CONNECT for HTTP/2 (RFC 8441) and HTTP/3 (RFC 9220) WebSockets.
            app.MapMethods("/api/logs/ws", ["GET", "CONNECT"], async (HttpContext context, InMemoryLogStore logStore) =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                var initialLevel = ParseLevel(context.Request.Query["level"].FirstOrDefault());
                var initialSearch = context.Request.Query["search"].FirstOrDefault() ?? string.Empty;
                var initialLimit = int.TryParse(context.Request.Query["limit"].FirstOrDefault(), out var parsedLimit)
                    ? Math.Clamp(parsedLimit, 1, InMemoryLogStore.MaxEntries)
                    : 1000;

                using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                await StreamLogsAsync(socket, logStore, initialLevel, initialSearch, initialLimit, context.RequestAborted)
                    .ConfigureAwait(false);
            });

            app.MapMethods("/api/dns-logs/ws", ["GET", "CONNECT"], async (HttpContext context) =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                var dnsLogStore = context.RequestServices.GetService<DnsQueryLogStore>();
                if (dnsLogStore is null)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                var initialStatus = context.Request.Query["status"].FirstOrDefault() ?? "all";
                var initialProtocol = context.Request.Query["protocol"].FirstOrDefault() ?? "all";
                var initialSearch = context.Request.Query["search"].FirstOrDefault() ?? string.Empty;
                var initialLimit = int.TryParse(context.Request.Query["limit"].FirstOrDefault(), out var parsedLimit)
                    ? Math.Clamp(parsedLimit, 1, DnsQueryLogStore.MaxEntries)
                    : 500;

                using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
                await StreamDnsLogsAsync(
                    socket,
                    dnsLogStore,
                    initialStatus,
                    initialProtocol,
                    initialSearch,
                    initialLimit,
                    context.RequestAborted).ConfigureAwait(false);
            });

            return app;
        }

        private static async Task StreamLogsAsync(
            WebSocket socket,
            InMemoryLogStore logStore,
            LogLevel? initialLevel,
            string initialSearch,
            int initialLimit,
            CancellationToken cancellationToken)
        {
            var filter = new LogFilterState(initialLevel, initialSearch, initialLimit);
            var sendLock = new SemaphoreSlim(1, 1);
            var (subId, reader) = logStore.Subscribe();

            try
            {
                await SendSnapshotAsync(socket, sendLock, logStore, filter, cancellationToken).ConfigureAwait(false);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var writeTask = ForwardEntriesAsync(socket, sendLock, reader, filter, linkedCts.Token);
                var readTask = ReceiveFilterUpdatesAsync(socket, sendLock, logStore, filter, linkedCts);

                await Task.WhenAny(writeTask, readTask).ConfigureAwait(false);
                await linkedCts.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(IgnoreCancellationAsync(writeTask), IgnoreCancellationAsync(readTask)).ConfigureAwait(false);
            }
            finally
            {
                logStore.Unsubscribe(subId);
                sendLock.Dispose();
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (WebSocketException)
                    {
                        // Client disconnected abruptly without close handshake.
                    }
                }
            }
        }

        private static async Task ForwardEntriesAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            System.Threading.Channels.ChannelReader<InMemoryLogStore.LogStreamEvent> reader,
            LogFilterState filter,
            CancellationToken cancellationToken)
        {
            await foreach (var evt in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (evt.Cleared)
                {
                    await SendJsonAsync(socket, sendLock, new { type = "cleared", totalCount = 0 }, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (evt.Entry is null)
                {
                    continue;
                }

                var (minLevel, search, _) = filter.Snapshot();
                if (!InMemoryLogStore.MatchesFilter(evt.Entry, minLevel, search))
                {
                    continue;
                }

                await SendJsonAsync(
                    socket,
                    sendLock,
                    new { type = "entry", totalCount = evt.TotalCount, entry = evt.Entry },
                    cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task ReceiveFilterUpdatesAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            InMemoryLogStore logStore,
            LogFilterState filter,
            CancellationTokenSource linkedCts)
        {
            var buffer = new byte[16 * 1024];
            while (socket.State == WebSocketState.Open && !linkedCts.IsCancellationRequested)
            {
                var payload = await ReceiveTextAsync(socket, buffer, linkedCts.Token).ConfigureAwait(false);
                if (payload is null)
                {
                    break;
                }

                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                    if (!string.Equals(type, "filter", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var levelRaw = root.TryGetProperty("level", out var lvlEl) ? lvlEl.GetString() : null;
                    var searchRaw = root.TryGetProperty("search", out var searchEl) ? searchEl.GetString() : null;
                    var limit = root.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out var l)
                        ? Math.Clamp(l, 1, InMemoryLogStore.MaxEntries)
                        : filter.Snapshot().Limit;

                    filter.Update(ParseLevel(levelRaw), searchRaw ?? string.Empty, limit);
                    await SendSnapshotAsync(socket, sendLock, logStore, filter, linkedCts.Token).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    // Ignore malformed client messages
                }
            }
        }

        private static async Task<string?> ReceiveTextAsync(
            WebSocket socket,
            byte[] buffer,
            CancellationToken cancellationToken)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }
        }

        private static Task SendSnapshotAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            InMemoryLogStore logStore,
            LogFilterState filter,
            CancellationToken cancellationToken)
        {
            var (minLevel, search, limit) = filter.Snapshot();
            var snapshot = logStore.Query(limit, minLevel, search);
            return SendJsonAsync(
                socket,
                sendLock,
                new
                {
                    type = "snapshot",
                    capacity = snapshot.Capacity,
                    totalCount = snapshot.TotalCount,
                    entries = snapshot.Entries,
                },
                cancellationToken);
        }

        private static async Task SendJsonAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            object payload,
            CancellationToken cancellationToken)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }

        private static async Task IgnoreCancellationAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown
            }
            catch (WebSocketException)
            {
                // Expected on abrupt client disconnect
            }
        }

        private static LogLevel? ParseLevel(string? raw)
        {
            return Enum.TryParse<LogLevel>(raw, ignoreCase: true, out var parsed) ? parsed : null;
        }

        private sealed class LogFilterState(LogLevel? minLevel, string search, int limit)
        {
            private readonly Lock _lock = new();
            private LogLevel? _minLevel = minLevel;
            private string _search = search;
            private int _limit = limit;

            public (LogLevel? MinLevel, string Search, int Limit) Snapshot()
            {
                lock (_lock)
                {
                    return (_minLevel, _search, _limit);
                }
            }

            public void Update(LogLevel? minLevel, string search, int limit)
            {
                lock (_lock)
                {
                    _minLevel = minLevel;
                    _search = search;
                    _limit = limit;
                }
            }
        }

        private static async Task StreamDnsLogsAsync(
            WebSocket socket,
            DnsQueryLogStore store,
            string initialStatus,
            string initialProtocol,
            string initialSearch,
            int initialLimit,
            CancellationToken cancellationToken)
        {
            var filter = new DnsFilterState(initialStatus, initialProtocol, initialSearch, initialLimit);
            var sendLock = new SemaphoreSlim(1, 1);
            var (subId, reader) = store.Subscribe();

            try
            {
                await SendDnsSnapshotAsync(socket, sendLock, store, filter, cancellationToken).ConfigureAwait(false);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var writeTask = ForwardDnsEntriesAsync(socket, sendLock, reader, filter, linkedCts.Token);
                var readTask = ReceiveDnsFilterUpdatesAsync(socket, sendLock, store, filter, linkedCts);

                await Task.WhenAny(writeTask, readTask).ConfigureAwait(false);
                await linkedCts.CancelAsync().ConfigureAwait(false);
                await Task.WhenAll(IgnoreCancellationAsync(writeTask), IgnoreCancellationAsync(readTask)).ConfigureAwait(false);
            }
            finally
            {
                store.Unsubscribe(subId);
                sendLock.Dispose();
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (WebSocketException)
                    {
                        // Client disconnected abruptly without close handshake.
                    }
                }
            }
        }

        private static async Task ForwardDnsEntriesAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            System.Threading.Channels.ChannelReader<DnsQueryLogStore.DnsQueryStreamEvent> reader,
            DnsFilterState filter,
            CancellationToken cancellationToken)
        {
            await foreach (var evt in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (evt.Cleared)
                {
                    await SendJsonAsync(socket, sendLock, new { type = "cleared", totalCount = 0 }, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (evt.Entry is null)
                {
                    continue;
                }

                var (status, protocol, search, _) = filter.Snapshot();
                if (!DnsQueryLogStore.MatchesFilter(evt.Entry, status, protocol, search))
                {
                    continue;
                }

                await SendJsonAsync(
                    socket,
                    sendLock,
                    new { type = "entry", totalCount = evt.TotalCount, entry = evt.Entry },
                    cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task ReceiveDnsFilterUpdatesAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            DnsQueryLogStore store,
            DnsFilterState filter,
            CancellationTokenSource linkedCts)
        {
            var buffer = new byte[16 * 1024];
            while (socket.State == WebSocketState.Open && !linkedCts.IsCancellationRequested)
            {
                var payload = await ReceiveTextAsync(socket, buffer, linkedCts.Token).ConfigureAwait(false);
                if (payload is null)
                {
                    break;
                }

                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                    if (!string.Equals(type, "filter", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var statusRaw = root.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
                    var protocolRaw = root.TryGetProperty("protocol", out var protoEl) ? protoEl.GetString() : null;
                    var searchRaw = root.TryGetProperty("search", out var searchEl) ? searchEl.GetString() : null;
                    var limit = root.TryGetProperty("limit", out var limEl) && limEl.TryGetInt32(out var l)
                        ? Math.Clamp(l, 1, DnsQueryLogStore.MaxEntries)
                        : filter.Snapshot().Limit;

                    filter.Update(statusRaw ?? "all", protocolRaw ?? "all", searchRaw ?? string.Empty, limit);
                    await SendDnsSnapshotAsync(socket, sendLock, store, filter, linkedCts.Token).ConfigureAwait(false);
                }
                catch (JsonException)
                {
                    // Ignore malformed client messages
                }
            }
        }

        private static Task SendDnsSnapshotAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            DnsQueryLogStore store,
            DnsFilterState filter,
            CancellationToken cancellationToken)
        {
            var (status, protocol, search, limit) = filter.Snapshot();
            var snapshot = store.Query(limit, status, protocol, search);
            return SendJsonAsync(
                socket,
                sendLock,
                new
                {
                    type = "snapshot",
                    capacity = snapshot.Capacity,
                    totalCount = snapshot.TotalCount,
                    totalQueries = snapshot.TotalQueries,
                    blockedQueries = snapshot.BlockedQueries,
                    cachedQueries = snapshot.CachedQueries,
                    avgElapsedMs = snapshot.AvgElapsedMs,
                    entries = snapshot.Entries,
                },
                cancellationToken);
        }

        private sealed class DnsFilterState(string status, string protocol, string search, int limit)
        {
            private readonly Lock _lock = new();
            private string _status = status;
            private string _protocol = protocol;
            private string _search = search;
            private int _limit = limit;

            public (string Status, string Protocol, string Search, int Limit) Snapshot()
            {
                lock (_lock)
                {
                    return (_status, _protocol, _search, _limit);
                }
            }

            public void Update(string status, string protocol, string search, int limit)
            {
                lock (_lock)
                {
                    _status = status;
                    _protocol = protocol;
                    _search = search;
                    _limit = limit;
                }
            }
        }
    }
}
