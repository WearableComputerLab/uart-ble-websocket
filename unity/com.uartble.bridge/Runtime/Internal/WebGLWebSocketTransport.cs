#if UNITY_WEBGL && !UNITY_EDITOR
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AOT;

namespace UartBle.Bridge.Internal
{
    /// <summary>
    /// Browser transport, backed by the page's own <c>WebSocket</c> through
    /// <c>UartBleBridge.jslib</c>. <c>System.Net.WebSockets</c> does not exist in
    /// WebGL, and the browser will not let us set handshake headers — so the token
    /// has to travel as a query parameter here.
    /// </summary>
    internal sealed class WebGLWebSocketTransport : IWebSocketTransport
    {
        [DllImport("__Internal")]
        static extern void UartBleBridge_SetCallbacks(
            Action<int> onOpen,
            Action<int, IntPtr, int, int> onMessage,
            Action<int, int, IntPtr> onClose,
            Action<int, IntPtr> onError);

        [DllImport("__Internal")]
        static extern int UartBleBridge_Create(string url);

        [DllImport("__Internal")]
        static extern int UartBleBridge_Connect(int handle);

        [DllImport("__Internal")]
        static extern int UartBleBridge_Send(int handle, byte[] data, int offset, int length, int isText);

        [DllImport("__Internal")]
        static extern void UartBleBridge_Close(int handle);

        [DllImport("__Internal")]
        static extern void UartBleBridge_Destroy(int handle);

        static readonly Dictionary<int, WebGLWebSocketTransport> Instances =
            new Dictionary<int, WebGLWebSocketTransport>();
        static bool _callbacksInstalled;

        int _handle;
        TaskCompletionSource<bool> _openTcs;
        int _finished;
        int _disposed;

        public bool SupportsRequestHeaders => false;

        public event Action<bool, byte[], int> MessageReceived;
        public event Action<int, string> Closed;
        public event Action<Exception> Faulted;

        public Task ConnectAsync(Uri uri, string authorizationHeader, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(authorizationHeader))
            {
                throw new NotSupportedException(
                    "browsers cannot set WebSocket handshake headers; " +
                    "set UartBridgeOptions.TokenPlacement to Query or Auto");
            }

            InstallCallbacks();

            // AbsoluteUri, not ToString(): ToString() unescapes, which would undo
            // the escaping on a token carried in the query.
            _handle = UartBleBridge_Create(uri.AbsoluteUri);
            if (_handle == 0) throw new InvalidOperationException("could not create a WebSocket");
            Instances[_handle] = this;

            _openTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => _openTcs.TrySetCanceled());

            if (UartBleBridge_Connect(_handle) == 0)
            {
                throw new InvalidOperationException($"the browser refused to open '{uri}'");
            }
            return _openTcs.Task;
        }

        public Task SendAsync(ArraySegment<byte> payload, bool isText, CancellationToken cancellationToken)
        {
            int sent = UartBleBridge_Send(_handle, payload.Array, payload.Offset, payload.Count, isText ? 1 : 0);
            if (sent == 0) return Task.FromException(new InvalidOperationException("socket is not open"));
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken cancellationToken)
        {
            if (_handle != 0) UartBleBridge_Close(_handle);
            return Task.CompletedTask;
        }

        static void InstallCallbacks()
        {
            if (_callbacksInstalled) return;
            UartBleBridge_SetCallbacks(OnOpen, OnMessage, OnClose, OnError);
            _callbacksInstalled = true;
        }

        static WebGLWebSocketTransport Lookup(int handle) =>
            Instances.TryGetValue(handle, out var instance) ? instance : null;

        [MonoPInvokeCallback(typeof(Action<int>))]
        static void OnOpen(int handle)
        {
            Lookup(handle)?._openTcs?.TrySetResult(true);
        }

        [MonoPInvokeCallback(typeof(Action<int, IntPtr, int, int>))]
        static void OnMessage(int handle, IntPtr data, int length, int isText)
        {
            var instance = Lookup(handle);
            if (instance == null) return;

            var handler = instance.MessageReceived;
            if (handler == null) return;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
            if (length > 0) Marshal.Copy(data, buffer, 0, length);
            handler(isText != 0, buffer, length);
        }

        [MonoPInvokeCallback(typeof(Action<int, int, IntPtr>))]
        static void OnClose(int handle, int code, IntPtr reason)
        {
            var instance = Lookup(handle);
            if (instance == null) return;
            string text = reason == IntPtr.Zero ? null : Marshal.PtrToStringAnsi(reason);
            instance._openTcs?.TrySetException(new InvalidOperationException($"closed before opening ({code})"));
            instance.Finish(() => instance.Closed?.Invoke(code, text));
        }

        [MonoPInvokeCallback(typeof(Action<int, IntPtr>))]
        static void OnError(int handle, IntPtr message)
        {
            var instance = Lookup(handle);
            if (instance == null) return;
            string text = message == IntPtr.Zero ? "websocket error" : Marshal.PtrToStringAnsi(message);
            var exception = new InvalidOperationException(text);
            instance._openTcs?.TrySetException(exception);
            instance.Finish(() => instance.Faulted?.Invoke(exception));
        }

        void Finish(Action notify)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            notify();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_handle != 0)
            {
                Instances.Remove(_handle);
                UartBleBridge_Destroy(_handle);
                _handle = 0;
            }
        }
    }
}
#endif
