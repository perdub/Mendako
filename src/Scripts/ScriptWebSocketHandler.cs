using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Mendako.Scripts
{
    public static class ScriptWebSocketHandler
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public static async Task HandleAsync(
            WebSocket socket,
            ScriptLanguageService languageService,
            CancellationToken cancellationToken)
        {
            using var session = languageService.CreateSession();
            var buffer = new byte[64 * 1024];

            try
            {
                while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
                {
                    var payload = await ReceiveTextMessageAsync(socket, buffer, cancellationToken).ConfigureAwait(false);
                    if (payload is null)
                    {
                        break;
                    }

                    await ProcessPayloadAsync(socket, session, payload, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Request aborted normally.
            }
            catch (WebSocketException)
            {
                // Client disconnected abruptly without close handshake.
            }
            finally
            {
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

        private static async Task ProcessPayloadAsync(
            WebSocket socket,
            ScriptLanguageSession session,
            string payload,
            CancellationToken cancellationToken)
        {
            string? requestId = null;
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                requestId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
                var code = root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.String
                    ? codeEl.GetString()
                    : null;
                var line = root.TryGetProperty("line", out var lineEl) && lineEl.TryGetInt32(out var l) ? l : 1;
                var column = root.TryGetProperty("column", out var colEl) && colEl.TryGetInt32(out var c) ? c : 1;
                var trigger = root.TryGetProperty("triggerChar", out var trigEl) ? trigEl.GetString() : null;

                object response = type switch
                {
                    "sync" => new
                    {
                        id = requestId,
                        type = "diagnostics",
                        diagnostics = await session.GetDiagnosticsAsync(code ?? string.Empty, cancellationToken)
                            .ConfigureAwait(false),
                    },
                    "completion" => new
                    {
                        id = requestId,
                        type = "completion",
                        items = await session.GetCompletionsAsync(code, line, column, trigger, cancellationToken)
                            .ConfigureAwait(false),
                    },
                    "hover" => new
                    {
                        id = requestId,
                        type = "hover",
                        hover = await session.GetHoverAsync(code, line, column, cancellationToken)
                            .ConfigureAwait(false),
                    },
                    "definition" => new
                    {
                        id = requestId,
                        type = "definition",
                        definition = await session.GetDefinitionAsync(code, line, column, cancellationToken)
                            .ConfigureAwait(false),
                    },
                    _ => new
                    {
                        id = requestId,
                        type = "error",
                        error = $"Unknown language message type '{type}'.",
                    },
                };

                await SendJsonAsync(socket, response, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                await SendJsonAsync(socket, new { id = requestId, type = "error", error = ex.Message }, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        private static Task SendJsonAsync(WebSocket socket, object payload, CancellationToken cancellationToken)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            return socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
    }
}
