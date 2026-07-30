using System;
using System.Threading;
using System.Threading.Tasks;

namespace UartBle.Bridge.Internal
{
    /// <summary>
    /// The little of a WebSocket the bridge client needs. Two implementations:
    /// <see cref="ClientWebSocketTransport"/> everywhere, and
    /// <see cref="WebGLWebSocketTransport"/> in the browser, where
    /// <c>System.Net.WebSockets</c> does not exist.
    /// </summary>
    /// <remarks>
    /// Callbacks may fire on any thread. The buffer handed to
    /// <see cref="MessageReceived"/> is rented from <see cref="System.Buffers.ArrayPool{T}.Shared"/>
    /// and ownership passes to the handler, which must return it.
    /// </remarks>
    internal interface IWebSocketTransport : IDisposable
    {
        /// <summary>True when the handshake can carry headers — false in the browser.</summary>
        bool SupportsRequestHeaders { get; }

        Task ConnectAsync(Uri uri, string authorizationHeader, CancellationToken cancellationToken);

        /// <summary>
        /// Send one frame. Callers serialise their own sends; implementations need
        /// not be reentrant.
        /// </summary>
        Task SendAsync(ArraySegment<byte> payload, bool isText, CancellationToken cancellationToken);

        Task CloseAsync(CancellationToken cancellationToken);

        /// <summary>(isText, rented buffer, length). The handler owns the buffer.</summary>
        event Action<bool, byte[], int> MessageReceived;

        /// <summary>(closeCode, reason). Fires once.</summary>
        event Action<int, string> Closed;

        /// <summary>The socket failed rather than closed. Fires once, instead of <see cref="Closed"/>.</summary>
        event Action<Exception> Faulted;
    }
}
