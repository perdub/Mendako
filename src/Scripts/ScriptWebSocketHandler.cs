using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Mendako.Scripts
{
    public static class ScriptWebSocketHandler
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private static readonly HashSet<string> SupersedingTypes = new(StringComparer.Ordinal)
        {
            "sync",
            "semanticTokens",
            "completion",
            "completionResolve",
            "hover",
            "signatureHelp",
            "definition",
            "codeActions",
            "format",
            "rename",
        };

        public static async Task HandleAsync(
            WebSocket socket,
            ScriptLanguageService languageService,
            CancellationToken cancellationToken)
        {
            using var session = languageService.CreateSession();
            using var sendLock = new SemaphoreSlim(1, 1);
            using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var inflightById = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
            var latestByType = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
            var runningTasks = new ConcurrentDictionary<Task, byte>();
            var buffer = new byte[64 * 1024];

            try
            {
                while (socket.State == WebSocketState.Open && !connectionCts.IsCancellationRequested)
                {
                    var payload = await ReceiveTextMessageAsync(socket, buffer, connectionCts.Token).ConfigureAwait(false);
                    if (payload is null)
                    {
                        break;
                    }

                    if (TryHandleCancelMessage(payload, inflightById))
                    {
                        continue;
                    }

                    var requestTask = DispatchRequestAsync(
                        socket,
                        sendLock,
                        session,
                        payload,
                        inflightById,
                        latestByType,
                        connectionCts.Token);

                    runningTasks.TryAdd(requestTask, 0);
                    _ = requestTask.ContinueWith(
                        t => runningTasks.TryRemove(t, out _),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException) when (connectionCts.IsCancellationRequested)
            {
                // Request aborted normally.
            }
            catch (WebSocketException)
            {
                // Client disconnected abruptly without close handshake.
            }
            finally
            {
                await connectionCts.CancelAsync().ConfigureAwait(false);
                if (!runningTasks.IsEmpty)
                {
                    try
                    {
                        await Task.WhenAll(runningTasks.Keys).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Individual tasks already observe cancellation/connection closure.
                    }
                }

                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (WebSocketException)
                    {
                        // Client already gone.
                    }
                }
            }
        }

        private static bool TryHandleCancelMessage(
            string payload,
            ConcurrentDictionary<string, CancellationTokenSource> inflightById)
        {
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                if (!string.Equals(type, "cancel", StringComparison.Ordinal))
                {
                    return false;
                }

                var targetId = root.TryGetProperty("targetId", out var targetEl) ? targetEl.GetString() : null;
                if (!string.IsNullOrEmpty(targetId) && inflightById.TryGetValue(targetId, out var cts))
                {
                    cts.Cancel();
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static async Task DispatchRequestAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            ScriptLanguageSession session,
            string payload,
            ConcurrentDictionary<string, CancellationTokenSource> inflightById,
            ConcurrentDictionary<string, CancellationTokenSource> latestByType,
            CancellationToken connectionToken)
        {
            string? requestId = null;
            string? type = null;
            CancellationTokenSource? requestCts = null;

            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;

                requestId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String
                    ? codeEl.GetString()
                    : null;
                var line = GetInt(root, "line", 1);
                var column = GetInt(root, "column", 1);
                var startLine = GetInt(root, "startLine", line);
                var startColumn = GetInt(root, "startColumn", column);
                var endLine = GetInt(root, "endLine", startLine);
                var endColumn = GetInt(root, "endColumn", startColumn);
                var trigger = root.TryGetProperty("triggerChar", out var trigEl) ? trigEl.GetString() : null;
                var itemId = root.TryGetProperty("itemId", out var itemEl) ? itemEl.GetString() : null;
                var newName = root.TryGetProperty("newName", out var nameEl) ? nameEl.GetString() : null;
                var includeRefactorings = !root.TryGetProperty("includeRefactorings", out var refEl)
                    || refEl.ValueKind != JsonValueKind.False;

                requestCts = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
                if (!string.IsNullOrEmpty(requestId))
                {
                    inflightById[requestId] = requestCts;
                }

                if (!string.IsNullOrEmpty(type) && SupersedingTypes.Contains(type))
                {
                    var previous = latestByType.AddOrUpdate(type, requestCts, (_, _) => requestCts);
                    if (!ReferenceEquals(previous, requestCts))
                    {
                        await previous.CancelAsync().ConfigureAwait(false);
                    }
                }

                var ct = requestCts.Token;
                object response = await Task.Run<object>(async () => type switch
                {
                    "sync" => new
                    {
                        id = requestId,
                        type = "diagnostics",
                        diagnostics = await session.GetDiagnosticsAsync(code ?? string.Empty, ct).ConfigureAwait(false),
                    },
                    "semanticTokens" => new
                    {
                        id = requestId,
                        type = "semanticTokens",
                        data = (await session.GetSemanticTokensAsync(code, ct).ConfigureAwait(false)).Data,
                    },
                    "completion" => new
                    {
                        id = requestId,
                        type = "completion",
                        items = await session.GetCompletionsAsync(code, line, column, trigger, ct).ConfigureAwait(false),
                    },
                    "completionResolve" => new
                    {
                        id = requestId,
                        type = "completionResolve",
                        item = await session.ResolveCompletionAsync(itemId ?? string.Empty, ct).ConfigureAwait(false),
                    },
                    "hover" => new
                    {
                        id = requestId,
                        type = "hover",
                        hover = await session.GetHoverAsync(code, line, column, ct).ConfigureAwait(false),
                    },
                    "signatureHelp" => new
                    {
                        id = requestId,
                        type = "signatureHelp",
                        signatureHelp = await session.GetSignatureHelpAsync(code, line, column, ct).ConfigureAwait(false),
                    },
                    "definition" => new
                    {
                        id = requestId,
                        type = "definition",
                        definition = await session.GetDefinitionAsync(code, line, column, ct).ConfigureAwait(false),
                    },
                    "codeActions" => new
                    {
                        id = requestId,
                        type = "codeActions",
                        actions = await session.GetCodeActionsAsync(
                                code,
                                startLine,
                                startColumn,
                                endLine,
                                endColumn,
                                ct,
                                includeRefactorings)
                            .ConfigureAwait(false),
                    },
                    "format" => new
                    {
                        id = requestId,
                        type = "format",
                        edits = await session.FormatDocumentAsync(code, ct).ConfigureAwait(false),
                    },
                    "rename" => new
                    {
                        id = requestId,
                        type = "rename",
                        edits = await session.GetRenameEditsAsync(code, line, column, newName ?? string.Empty, ct)
                            .ConfigureAwait(false),
                    },
                    _ => new
                    {
                        id = requestId,
                        type = "error",
                        error = $"Unknown language message type '{type}'.",
                    },
                }, ct).ConfigureAwait(false);

                await SendJsonAsync(socket, sendLock, response, connectionToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!connectionToken.IsCancellationRequested && !string.IsNullOrEmpty(requestId))
                {
                    await TrySendJsonSafeAsync(
                        socket,
                        sendLock,
                        new { id = requestId, type = "cancelled", cancelled = true },
                        connectionToken).ConfigureAwait(false);
                }
            }
            catch (WebSocketException)
            {
                // Socket disconnected while sending response.
            }
            catch (Exception ex)
            {
                await TrySendJsonSafeAsync(
                    socket,
                    sendLock,
                    new { id = requestId, type = "error", error = ex.Message },
                    connectionToken).ConfigureAwait(false);
            }
            finally
            {
                if (!string.IsNullOrEmpty(requestId))
                {
                    inflightById.TryRemove(requestId, out _);
                }

                if (requestCts is not null && !string.IsNullOrEmpty(type))
                {
                    latestByType.TryRemove(new KeyValuePair<string, CancellationTokenSource>(type, requestCts));
                }

                requestCts?.Dispose();
            }
        }

        private static int GetInt(JsonElement root, string name, int fallback)
        {
            return root.TryGetProperty(name, out var el) && el.TryGetInt32(out var value) ? value : fallback;
        }

        private static async Task<string?> ReceiveTextMessageAsync(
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

        private static async Task TrySendJsonSafeAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            object payload,
            CancellationToken cancellationToken)
        {
            if (socket.State != WebSocketState.Open || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await SendJsonAsync(socket, sendLock, payload, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore send failures during shutdown.
            }
        }

        private static async Task SendJsonAsync(
            WebSocket socket,
            SemaphoreSlim sendLock,
            object payload,
            CancellationToken cancellationToken)
        {
            if (socket.State != WebSocketState.Open)
            {
                return;
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (socket.State == WebSocketState.Open)
                {
                    await socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                sendLock.Release();
            }
        }
    }
}
