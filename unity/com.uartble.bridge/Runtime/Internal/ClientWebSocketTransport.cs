#if !UNITY_WEBGL || UNITY_EDITOR
using System;
using System.Buffers;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace UartBle.Bridge.Internal
{
    /// <summary>
    /// <see cref="ClientWebSocket"/>-backed transport. Works on every player
    /// except WebGL, and in the editor.
    /// </summary>
    internal sealed class ClientWebSocketTransport : IWebSocketTransport
    {
        const int ReceiveChunkSize = 8 * 1024;

        readonly ClientWebSocket _socket = new ClientWebSocket();
        readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        Task _receiveLoop;
        int _finished;
        int _disposed;

        public bool SupportsRequestHeaders => true;

        public event Action<bool, byte[], int> MessageReceived;
        public event Action<int, string> Closed;
        public event Action<Exception> Faulted;

        public async Task ConnectAsync(Uri uri, string authorizationHeader, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(authorizationHeader))
            {
                try
                {
                    _socket.Options.SetRequestHeader("Authorization", authorizationHeader);
                }
                catch (PlatformNotSupportedException)
                {
                    // Some IL2CPP backends refuse handshake headers. The caller
                    // should have used TokenPlacement.Query; say so plainly.
                    throw new NotSupportedException(
                        "this platform cannot set WebSocket handshake headers; " +
                        "set UartBridgeOptions.TokenPlacement to Query");
                }
            }

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token))
            {
                await _socket.ConnectAsync(uri, linked.Token).ConfigureAwait(false);
            }

            _receiveLoop = Task.Run(ReceiveLoopAsync);
        }

        public async Task SendAsync(ArraySegment<byte> payload, bool isText, CancellationToken cancellationToken)
        {
            var type = isText ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_socket.State != WebSocketState.Open)
                {
                    throw new InvalidOperationException($"socket is {_socket.State}, not Open");
                }
                await _socket.SendAsync(payload, type, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task CloseAsync(CancellationToken cancellationToken)
        {
            if (_socket.State != WebSocketState.Open) return;
            try
            {
                await _socket
                    .CloseAsync(WebSocketCloseStatus.NormalClosure, "client closing", cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A close that fails is still a close; the receive loop reports it.
            }
        }

        async Task ReceiveLoopAsync()
        {
            byte[] chunk = ArrayPool<byte>.Shared.Rent(ReceiveChunkSize);
            byte[] message = null;
            int messageLength = 0;

            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    WebSocketReceiveResult result;
                    try
                    {
                        result = await _socket
                            .ReceiveAsync(new ArraySegment<byte>(chunk), _lifetime.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return; // Dispose() pulled the rug; the client already knows.
                    }

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Finish(() => Closed?.Invoke(
                            (int?)result.CloseStatus ?? 1005,
                            result.CloseStatusDescription));
                        return;
                    }

                    // Frames larger than the chunk arrive in pieces; stitch them
                    // back together so the client sees whole messages.
                    if (message == null && result.EndOfMessage)
                    {
                        Deliver(result.MessageType == WebSocketMessageType.Text, chunk, result.Count);
                        chunk = ArrayPool<byte>.Shared.Rent(ReceiveChunkSize);
                        continue;
                    }

                    if (message == null)
                    {
                        message = ArrayPool<byte>.Shared.Rent(ReceiveChunkSize * 2);
                        messageLength = 0;
                    }
                    if (messageLength + result.Count > message.Length)
                    {
                        byte[] grown = ArrayPool<byte>.Shared.Rent(
                            Math.Max(message.Length * 2, messageLength + result.Count));
                        Buffer.BlockCopy(message, 0, grown, 0, messageLength);
                        ArrayPool<byte>.Shared.Return(message);
                        message = grown;
                    }
                    Buffer.BlockCopy(chunk, 0, message, messageLength, result.Count);
                    messageLength += result.Count;

                    if (result.EndOfMessage)
                    {
                        Deliver(result.MessageType == WebSocketMessageType.Text, message, messageLength);
                        message = null;
                        messageLength = 0;
                    }
                }
            }
            catch (Exception exception)
            {
                Finish(() => Faulted?.Invoke(exception));
            }
            finally
            {
                if (chunk != null) ArrayPool<byte>.Shared.Return(chunk);
                if (message != null) ArrayPool<byte>.Shared.Return(message);
                // A loop that exits without a close frame still ended the session.
                Finish(() => Closed?.Invoke(1006, "connection lost"));
            }
        }

        void Deliver(bool isText, byte[] buffer, int count)
        {
            var handler = MessageReceived;
            if (handler == null)
            {
                ArrayPool<byte>.Shared.Return(buffer);
                return;
            }
            handler(isText, buffer, count); // ownership of buffer transfers
        }

        /// <summary>Runs the first terminal notification and swallows the rest.</summary>
        void Finish(Action notify)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            notify();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _lifetime.Cancel();
            try { _socket.Abort(); } catch (Exception) { /* already dead */ }
            _socket.Dispose();
            _lifetime.Dispose();
            _sendLock.Dispose();
        }
    }
}
#endif
