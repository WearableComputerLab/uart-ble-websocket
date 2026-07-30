using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UartBle.Bridge.Internal;
using Debug = UnityEngine.Debug;

namespace UartBle.Bridge
{
    /// <summary>
    /// A client for the uart-ble-websocket bridge.
    /// <para>
    /// Binary WebSocket frames are raw UART bytes in both directions; text frames
    /// are JSON control messages. This class hides that split behind
    /// <see cref="Send(ReadOnlySpan{byte})"/> / <see cref="DataReceived"/> for
    /// bytes, <see cref="SendLine"/> / <see cref="LineReceived"/> for text, and
    /// ordinary awaitable methods for the control commands.
    /// </para>
    /// <para>
    /// Frames arrive on a background thread and are queued. Every event fires on
    /// the Unity main thread, from <see cref="Pump"/> — which the player loop
    /// calls for you unless <see cref="UartBridgeOptions.AutoPump"/> is off.
    /// </para>
    /// <example><code>
    /// var client = new UartBridgeClient();
    /// client.LineReceived += line => Debug.Log(line);
    /// await client.StartAsync();
    /// await client.WaitForDeviceAsync(TimeSpan.FromSeconds(30));
    /// client.SendLine("AT");
    /// </code></example>
    /// </summary>
    public sealed class UartBridgeClient : IDisposable
    {
        enum FrameKind { Binary, Text, Closed, Faulted }

        readonly struct Inbound
        {
            public readonly FrameKind Kind;
            public readonly byte[] Buffer;
            public readonly int Length;
            public readonly int Code;
            public readonly string Text;
            public readonly Exception Error;
            public readonly int Generation;

            public Inbound(FrameKind kind, byte[] buffer, int length, int code, string text,
                Exception error, int generation)
            {
                Kind = kind;
                Buffer = buffer;
                Length = length;
                Code = code;
                Text = text;
                Error = error;
                Generation = generation;
            }
        }

        sealed class Outbound
        {
            public byte[] Buffer;
            public int Offset;
            public int Count;
            public bool IsText;
            public bool Rented;
            public TaskCompletionSource<bool> Completion;
        }

        sealed class Pending
        {
            public TaskCompletionSource<JsonValue> Completion;
            public long DeadlineTicks;
            public long StartTicks;
            public string Description;
        }

        readonly UartBridgeOptions _options;
        readonly Encoding _encoding;
        readonly string _terminator;
        readonly LineAssembler _lines;
        readonly Queue<string> _lineQueue = new Queue<string>();

        readonly ConcurrentQueue<Inbound> _inbox = new ConcurrentQueue<Inbound>();
        readonly ConcurrentQueue<Outbound> _outbox = new ConcurrentQueue<Outbound>();
        readonly SemaphoreSlim _outboxSignal = new SemaphoreSlim(0);

        readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(StringComparer.Ordinal);
        readonly object _pendingLock = new object();

        readonly Random _jitter = new Random();

        IWebSocketTransport _transport;
        CancellationTokenSource _sessionCts;
        TaskCompletionSource<bool> _helloTcs;
        volatile int _generation;
        int _nextRequestId;
        bool _pumping;
        bool _disposed;
        bool _closeRequested;
        int _reconnectAttempt;
        long _reconnectAtTicks;
        Task _connectInFlight;

        /// <summary>True while <see cref="MaybeReconnect"/>, rather than a caller, owns retrying.</summary>
        bool _reconnectOwned;

        /// <summary>Creates a client with default options — a bridge on <c>ws://127.0.0.1:8765</c>.</summary>
        public UartBridgeClient() : this(null) { }

        /// <param name="options">Copied on construction; later edits to the caller's instance are ignored.</param>
        public UartBridgeClient(UartBridgeOptions options)
        {
            _options = (options ?? new UartBridgeOptions()).Clone();
            _options.Validate();

            _encoding = _options.Line.ResolveEncoding();
            _terminator = _options.Line.ResolveTerminator();
            _lines = new LineAssembler(
                _encoding, _options.Line.SplitOnCarriageReturn, _options.Line.MaxLineLength);
            _lines.LineOverflowed += bytes => RaiseError(new BridgeError(
                BridgeErrorCodes.LineTooLong,
                $"discarded {bytes} bytes: no line terminator within {_options.Line.MaxLineLength} bytes"));

            if (_options.AutoPump) BridgePump.Register(this);
        }

        // ---- state ------------------------------------------------------------

        /// <summary>A copy of the options in force. Mutating it has no effect.</summary>
        public UartBridgeOptions Options => _options;

        /// <summary>Our link to the bridge process.</summary>
        public BridgeConnectionState Connection { get; private set; } = BridgeConnectionState.Disconnected;

        /// <summary>The bridge's link to the BLE device.</summary>
        public DeviceState Device { get; private set; } = DeviceState.Disconnected;

        /// <summary>The device the bridge is talking to, when it knows.</summary>
        public DeviceInfo? DeviceInfo { get; private set; }

        /// <summary>Largest single BLE write, known only while the device is connected.</summary>
        public int? MaxWrite { get; private set; }

        /// <summary>The bridge's <c>hello</c>, valid once <see cref="Connection"/> is Connected.</summary>
        public BridgeHello Hello { get; private set; }

        /// <summary>True when writes will actually reach the device.</summary>
        public bool IsDeviceConnected =>
            Connection == BridgeConnectionState.Connected && Device == DeviceState.Connected;

        // ---- events (main thread) ----------------------------------------------

        /// <summary>The socket is open and <c>hello</c> has been validated.</summary>
        public event Action<BridgeHello> BridgeConnected;

        /// <summary>The socket went away. A reconnect may already be scheduled — see <see cref="Connection"/>.</summary>
        public event Action<BridgeDisconnectInfo> BridgeDisconnected;

        public event Action<BridgeConnectionState> ConnectionStateChanged;

        /// <summary>The bridge's device link changed state.</summary>
        public event Action<DeviceStateChange> DeviceStateChanged;

        /// <summary>Raw device output. The span is only valid inside the handler.</summary>
        public event UartDataHandler DataReceived;

        /// <summary>One completed line of device output. Requires <see cref="LineOptions.Enabled"/>.</summary>
        public event Action<string> LineReceived;

        /// <summary>An <c>error</c> message that was not a reply to one of our commands.</summary>
        public event Action<BridgeError> ErrorReceived;

        // ---- connecting ---------------------------------------------------------

        /// <summary>
        /// Open the socket and wait for <c>hello</c>. One attempt: throws if it
        /// fails. Once connected, drops are retried in the background when
        /// <see cref="UartBridgeOptions.AutoReconnect"/> is set.
        /// </summary>
        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (Connection == BridgeConnectionState.Connected) return Task.CompletedTask;
            if (_connectInFlight != null && !_connectInFlight.IsCompleted) return _connectInFlight;

            // An explicit call takes retrying back off the pump.
            _closeRequested = false;
            _reconnectOwned = false;
            _reconnectAtTicks = 0;

            _connectInFlight = AttemptAsync(cancellationToken);
            return _connectInFlight;
        }

        /// <summary>
        /// Connect, and keep retrying with exponential backoff until it works or
        /// the token is cancelled. Returns once <c>hello</c> has arrived.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            _closeRequested = false;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_disposed) throw new ObjectDisposedException(nameof(UartBridgeClient));

                try
                {
                    await ConnectAsync(cancellationToken).ConfigureAwait(true);
                    return;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    TimeSpan delay = NextBackoff();
                    Log($"connect failed ({exception.Message}); retrying in {delay.TotalSeconds:0.0}s");
                    SetConnection(BridgeConnectionState.Reconnecting);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(true);
                }
            }
        }

        /// <summary>Fire-and-forget <see cref="StartAsync"/>, for callers with nothing to await.</summary>
        public void Start()
        {
            _ = StartAndLogAsync();
        }

        async Task StartAndLogAsync()
        {
            try
            {
                await StartAsync().ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[UartBridge] gave up connecting: {exception.Message}");
            }
        }

        /// <summary>Close the socket and stop reconnecting. Safe to call when already closed.</summary>
        public async Task CloseAsync()
        {
            _closeRequested = true;
            _reconnectOwned = false;
            _reconnectAtTicks = 0;

            var transport = _transport;
            if (transport != null)
            {
                try
                {
                    await transport.CloseAsync(CancellationToken.None).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    Log($"close failed: {exception.Message}");
                }
            }
            TeardownSession(new BridgeDisconnectInfo(1000, "client closing", null, true));
        }

        async Task AttemptAsync(CancellationToken cancellationToken)
        {
            TeardownTransport();
            // While the pump owns retrying, stay Reconnecting: a UI should not
            // flicker between two states once per backoff interval.
            if (!_reconnectOwned) SetConnection(BridgeConnectionState.Connecting);

            int generation = unchecked(++_generation);
            var transport = CreateTransport();
            var hello = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _helloTcs = hello;
            _transport = transport;

            transport.MessageReceived += (isText, buffer, length) =>
                _inbox.Enqueue(new Inbound(isText ? FrameKind.Text : FrameKind.Binary,
                    buffer, length, 0, null, null, generation));
            transport.Closed += (code, reason) =>
                _inbox.Enqueue(new Inbound(FrameKind.Closed, null, 0, code, reason, null, generation));
            transport.Faulted += exception =>
                _inbox.Enqueue(new Inbound(FrameKind.Faulted, null, 0, 0, null, exception, generation));

            var uri = _options.BuildUri(transport.SupportsRequestHeaders);
            string authorization = _options.BuildAuthorizationHeader(transport.SupportsRequestHeaders);

            try
            {
                await transport.ConnectAsync(uri, authorization, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception)
            {
                AbandonAttempt();
                throw;
            }

            _sessionCts = new CancellationTokenSource();
            _ = SendLoopAsync(transport, _sessionCts.Token);

            // hello is resolved by Pump, so the caller must not block the main thread here.
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_options.RequestTimeout)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
            using (linked.Token.Register(() => hello.TrySetCanceled()))
            {
                try
                {
                    await hello.Task.ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    AbandonAttempt();
                    throw new TimeoutException(
                        $"the bridge at {uri} did not send hello within {_options.RequestTimeout}s");
                }
                catch (Exception)
                {
                    AbandonAttempt();
                    throw;
                }
            }

            _reconnectAttempt = 0;
            _reconnectOwned = false;
        }

        /// <summary>
        /// Roll back a connect that never completed, without stepping on a
        /// reconnect the pump has already scheduled.
        /// </summary>
        void AbandonAttempt()
        {
            TeardownTransport();
            // Neither a scheduled retry nor one the pump is about to schedule
            // should be interrupted by a moment of Disconnected.
            if (_reconnectAtTicks == 0 && !_reconnectOwned)
            {
                SetConnection(BridgeConnectionState.Disconnected);
            }
        }

        static IWebSocketTransport CreateTransport()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return new WebGLWebSocketTransport();
#else
            return new ClientWebSocketTransport();
#endif
        }

        // ---- sending ------------------------------------------------------------

        /// <summary>
        /// Queue raw bytes for the device. Returns immediately; the payload is
        /// copied, and ordering with other sends is preserved.
        /// <para>
        /// Nothing is buffered across a disconnect — matching the bridge, which
        /// fails writes rather than queueing them, so your application decides what
        /// to do about it. Use <see cref="TrySend"/> if you would rather not handle
        /// an exception.
        /// </para>
        /// </summary>
        /// <exception cref="InvalidOperationException">The bridge socket is not open.</exception>
        public void Send(ReadOnlySpan<byte> data)
        {
            EnsureSendable();
            if (data.Length == 0) return;
            Enqueue(CopyToOutbound(data), null);
        }

        /// <summary>
        /// <see cref="Send(ReadOnlySpan{byte})"/> that reports rather than throws.
        /// Returns false when the bridge socket is not open.
        /// </summary>
        public bool TrySend(ReadOnlySpan<byte> data)
        {
            if (_disposed || Connection != BridgeConnectionState.Connected) return false;
            if (data.Length == 0) return true;
            Enqueue(CopyToOutbound(data), null);
            return true;
        }

        /// <summary><see cref="SendLine"/> that reports rather than throws.</summary>
        public bool TrySendLine(string line)
        {
            if (_disposed || Connection != BridgeConnectionState.Connected) return false;
            Enqueue(Adopt(EncodeLine(line), false), null);
            return true;
        }

        /// <summary>Queue raw bytes and await the moment they leave the socket.</summary>
        public Task SendAsync(byte[] data, CancellationToken cancellationToken = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return SendAsync(data, 0, data.Length, cancellationToken);
        }

        /// <inheritdoc cref="SendAsync(byte[], CancellationToken)"/>
        public Task SendAsync(byte[] data, int offset, int count, CancellationToken cancellationToken = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || count < 0 || offset + count > data.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(count), "offset/count fall outside the array");
            }
            EnsureSendable();
            if (count == 0) return Task.CompletedTask;

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(CopyToOutbound(new ReadOnlySpan<byte>(data, offset, count)), completion);
            return WithCancellation(completion.Task, cancellationToken);
        }

        /// <summary>
        /// Send one line, with <see cref="LineOptions.Terminator"/> appended.
        /// Returns immediately.
        /// </summary>
        /// <exception cref="InvalidOperationException">The bridge socket is not open.</exception>
        public void SendLine(string line)
        {
            EnsureSendable();
            Enqueue(Adopt(EncodeLine(line), false), null);
        }

        /// <summary>Send one line and await the moment it leaves the socket.</summary>
        public Task SendLineAsync(string line, CancellationToken cancellationToken = default)
        {
            EnsureSendable();
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Enqueue(Adopt(EncodeLine(line), false), completion);
            return WithCancellation(completion.Task, cancellationToken);
        }

        /// <summary>
        /// Send a large payload in pieces, awaiting each. The bridge splits
        /// oversized writes anyway, but going a chunk at a time keeps the socket's
        /// send buffer bounded and gives you progress.
        /// </summary>
        /// <param name="chunkSize">
        /// Bytes per write. Zero uses <see cref="MaxWrite"/> when the device has
        /// reported it, and 180 otherwise — a safe payload for a 23-byte MTU.
        /// </param>
        /// <param name="progress">Reports 0..1 after each chunk.</param>
        public async Task SendChunkedAsync(
            byte[] data,
            int chunkSize = 0,
            IProgress<float> progress = null,
            CancellationToken cancellationToken = default)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (data.Length == 0) return;

            int size = chunkSize > 0 ? chunkSize : MaxWrite ?? 180;
            for (int offset = 0; offset < data.Length; offset += size)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(size, data.Length - offset);
                await SendAsync(data, offset, count, cancellationToken).ConfigureAwait(true);
                progress?.Report((float)(offset + count) / data.Length);
            }
        }

        byte[] EncodeLine(string line)
        {
            string text = (line ?? string.Empty) + _terminator;
            return _encoding.GetBytes(text);
        }

        Outbound CopyToOutbound(ReadOnlySpan<byte> data)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(data.Length);
            data.CopyTo(new Span<byte>(buffer, 0, data.Length));
            return new Outbound { Buffer = buffer, Offset = 0, Count = data.Length, IsText = false, Rented = true };
        }

        static Outbound Adopt(byte[] buffer, bool isText) =>
            new Outbound { Buffer = buffer, Offset = 0, Count = buffer.Length, IsText = isText, Rented = false };

        void Enqueue(Outbound item, TaskCompletionSource<bool> completion)
        {
            item.Completion = completion;
            _outbox.Enqueue(item);
            _outboxSignal.Release();
        }

        void EnsureSendable()
        {
            ThrowIfDisposed();
            if (Connection != BridgeConnectionState.Connected)
            {
                throw new InvalidOperationException(
                    $"not connected to the bridge (state: {Connection}); nothing is buffered while it is down");
            }
        }

        async Task SendLoopAsync(IWebSocketTransport transport, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await _outboxSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (!_outbox.TryDequeue(out var item)) continue;

                    try
                    {
                        await transport
                            .SendAsync(new ArraySegment<byte>(item.Buffer, item.Offset, item.Count),
                                item.IsText, cancellationToken)
                            .ConfigureAwait(false);
                        item.Completion?.TrySetResult(true);
                    }
                    catch (Exception exception)
                    {
                        item.Completion?.TrySetException(exception);
                        if (item.Completion == null) Log($"send failed: {exception.Message}");
                    }
                    finally
                    {
                        if (item.Rented) ArrayPool<byte>.Shared.Return(item.Buffer);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Session ended; anything still queued is failed by TeardownSession.
            }
        }

        // ---- control commands ----------------------------------------------------

        /// <summary>
        /// Ask the bridge to scan. Returns devices strongest-signal first. Many
        /// UART peripherals do not advertise their service UUIDs, so the list is
        /// everything nearby, not just UART devices.
        /// </summary>
        /// <param name="timeoutSeconds">Zero uses <see cref="UartBridgeOptions.ScanTimeout"/>.</param>
        public async Task<DeviceInfo[]> ScanAsync(
            float timeoutSeconds = 0f, CancellationToken cancellationToken = default)
        {
            float timeout = timeoutSeconds > 0f ? timeoutSeconds : _options.ScanTimeout;
            var reply = await RequestAsync(
                id => ControlMessages.Scan(id, timeout),
                "scan",
                timeout + _options.RequestTimeout,
                cancellationToken).ConfigureAwait(true);
            return ControlMessages.ParseScanResult(reply);
        }

        /// <summary>
        /// Ask the bridge to connect to a device. Returns as soon as the request is
        /// <em>accepted</em> — which is not a connection. Await
        /// <see cref="WaitForDeviceAsync"/> or watch <see cref="DeviceStateChanged"/>
        /// for the outcome.
        /// </summary>
        /// <param name="address">Device address, or null.</param>
        /// <param name="name">Advertised name, or null. With neither, the bridge uses its configured target.</param>
        public Task ConnectDeviceAsync(
            string address = null, string name = null, CancellationToken cancellationToken = default)
        {
            return RequestAsync(
                id => ControlMessages.Connect(id, address, name),
                "connect",
                _options.RequestTimeout,
                cancellationToken);
        }

        /// <summary>Drop the device and stop the bridge from reconnecting to it.</summary>
        public Task DisconnectDeviceAsync(CancellationToken cancellationToken = default)
        {
            return RequestAsync(
                id => ControlMessages.Disconnect(id), "disconnect", _options.RequestTimeout, cancellationToken);
        }

        /// <summary>Ask for the current device state rather than waiting for a transition.</summary>
        public async Task<DeviceStateChange> RequestStatusAsync(CancellationToken cancellationToken = default)
        {
            var reply = await RequestAsync(
                id => ControlMessages.Status(id), "status", _options.RequestTimeout, cancellationToken)
                .ConfigureAwait(true);
            return ControlMessages.ParseStateChange(reply);
        }

        /// <summary>
        /// Application-level round trip to the bridge. Independent of the WebSocket
        /// ping frames the bridge already sends.
        /// </summary>
        public async Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
        {
            long start = Stopwatch.GetTimestamp();
            await RequestAsync(id => ControlMessages.Ping(id), "ping", _options.RequestTimeout, cancellationToken)
                .ConfigureAwait(true);
            return TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency);
        }

        /// <summary>
        /// Wait until the device is connected. Returns immediately if it already is.
        /// The bridge reconnects on its own, so this is usually all the retry logic
        /// an application needs.
        /// </summary>
        /// <exception cref="TimeoutException">The device did not connect in time.</exception>
        public async Task WaitForDeviceAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (IsDeviceConnected) return;

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<DeviceStateChange> handler = change =>
            {
                if (change.State == DeviceState.Connected) completion.TrySetResult(true);
            };

            DeviceStateChanged += handler;
            try
            {
                if (IsDeviceConnected) return; // it may have connected while we subscribed

                using (var timeoutCts = new CancellationTokenSource(timeout))
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                           cancellationToken, timeoutCts.Token))
                using (linked.Token.Register(() => completion.TrySetCanceled()))
                {
                    try
                    {
                        await completion.Task.ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            $"the device did not connect within {timeout.TotalSeconds:0.#}s (state: {Device})");
                    }
                }
            }
            finally
            {
                DeviceStateChanged -= handler;
            }
        }

        Task<JsonValue> RequestAsync(
            Func<string, string> build, string description, float timeoutSeconds, CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (Connection != BridgeConnectionState.Connected)
            {
                return Task.FromException<JsonValue>(
                    new InvalidOperationException($"not connected to the bridge (state: {Connection})"));
            }

            string id = Interlocked.Increment(ref _nextRequestId).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            var completion = new TaskCompletionSource<JsonValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = new Pending
            {
                Completion = completion,
                StartTicks = Stopwatch.GetTimestamp(),
                DeadlineTicks = Stopwatch.GetTimestamp() + (long)(timeoutSeconds * Stopwatch.Frequency),
                Description = description,
            };

            lock (_pendingLock) _pending[id] = pending;

            byte[] payload = Encoding.UTF8.GetBytes(build(id));
            Enqueue(Adopt(payload, true), null);

            return WithCancellation(completion.Task, cancellationToken);
        }

        static Task<T> WithCancellation<T>(Task<T> task, CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled || task.IsCompleted) return task;

            var proxy = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = cancellationToken.Register(() => proxy.TrySetCanceled(cancellationToken));
            task.ContinueWith(completed =>
            {
                registration.Dispose();
                if (completed.IsFaulted) proxy.TrySetException(completed.Exception.InnerExceptions);
                else if (completed.IsCanceled) proxy.TrySetCanceled();
                else proxy.TrySetResult(completed.Result);
            }, TaskScheduler.Default);
            return proxy.Task;
        }

        // ---- line polling ---------------------------------------------------------

        /// <summary>
        /// Take the oldest buffered line, for callers that would rather poll in
        /// <c>Update</c> than subscribe to <see cref="LineReceived"/>. Both work at
        /// once. Requires <see cref="LineOptions.PollQueueCapacity"/> above zero.
        /// </summary>
        public bool TryReadLine(out string line)
        {
            if (_lineQueue.Count == 0)
            {
                line = null;
                return false;
            }
            line = _lineQueue.Dequeue();
            return true;
        }

        /// <summary>Lines waiting in the polling queue.</summary>
        public int QueuedLineCount => _lineQueue.Count;

        /// <summary>
        /// Emit whatever bytes are buffered as a line, without waiting for a
        /// terminator. For devices that print a prompt like <c>"&gt; "</c> and then
        /// stop. Returns false when nothing was buffered.
        /// </summary>
        public bool FlushPartialLine() => _lines.Flush(DeliverLine);

        /// <summary>Bytes held for a line that has not been terminated yet.</summary>
        public int PendingLineBytes => _lines.Pending;

        // ---- pumping ---------------------------------------------------------------

        /// <summary>
        /// Deliver everything that arrived since the last call, on the calling
        /// thread. The player loop calls this each frame unless
        /// <see cref="UartBridgeOptions.AutoPump"/> is off.
        /// </summary>
        public void Pump()
        {
            if (_pumping || _disposed) return;
            _pumping = true;
            try
            {
                while (_inbox.TryDequeue(out var frame)) Handle(frame);
                ExpirePendingRequests();
                MaybeReconnect();
            }
            finally
            {
                _pumping = false;
            }
        }

        void Handle(Inbound frame)
        {
            bool stale = frame.Generation != _generation;

            try
            {
                if (stale) return; // a previous session's tail; state has moved on

                switch (frame.Kind)
                {
                    case FrameKind.Binary:
                        HandleBinary(frame.Buffer, frame.Length);
                        break;
                    case FrameKind.Text:
                        HandleText(frame.Buffer, frame.Length);
                        break;
                    case FrameKind.Closed:
                        TeardownSession(new BridgeDisconnectInfo(
                            frame.Code, frame.Text, null, _closeRequested));
                        break;
                    case FrameKind.Faulted:
                        TeardownSession(new BridgeDisconnectInfo(
                            0, null, frame.Error, _closeRequested));
                        break;
                }
            }
            catch (Exception exception)
            {
                // A handler that throws must not stall the queue behind it, and
                // must not leak the pooled buffer. Report it the way Unity would.
                Debug.LogException(exception);
            }
            finally
            {
                if (frame.Buffer != null) ArrayPool<byte>.Shared.Return(frame.Buffer);
            }
        }

        void HandleBinary(byte[] buffer, int length)
        {
            var span = new ReadOnlySpan<byte>(buffer, 0, length);
            DataReceived?.Invoke(span);
            if (_options.Line.Enabled) _lines.Append(span, DeliverLine);
        }

        void DeliverLine(string line)
        {
            if (_options.Line.PollQueueCapacity > 0)
            {
                while (_lineQueue.Count >= _options.Line.PollQueueCapacity) _lineQueue.Dequeue();
                _lineQueue.Enqueue(line);
            }
            LineReceived?.Invoke(line);
        }

        void HandleText(byte[] buffer, int length)
        {
            string text = Encoding.UTF8.GetString(buffer, 0, length);
            JsonValue message;
            try
            {
                message = JsonValue.Parse(text);
            }
            catch (JsonParseException exception)
            {
                RaiseError(new BridgeError(BridgeErrorCodes.BadRequest,
                    $"unreadable control frame: {exception.Message}"));
                return;
            }

            string type = message["type"].AsString();
            string id = message["id"].AsIdKey();

            switch (type)
            {
                case "hello":
                    HandleHello(message);
                    return;

                case "state":
                {
                    var change = ControlMessages.ParseStateChange(message);
                    bool changed = ApplyDeviceState(change);
                    Complete(id, message);
                    if (id == null || changed) DeviceStateChanged?.Invoke(change);
                    return;
                }

                case "scan_result":
                case "pong":
                case "ok":
                    Complete(id, message);
                    return;

                case "error":
                {
                    var error = new BridgeError(
                        message["code"].AsString(BridgeErrorCodes.InternalError),
                        message["message"].AsString(""));
                    if (id != null && Fail(id, new BridgeException(error.Code, error.Message))) return;
                    RaiseError(error);
                    return;
                }

                default:
                    Log($"ignoring unknown control message '{type}'");
                    return;
            }
        }

        void HandleHello(JsonValue message)
        {
            var hello = ControlMessages.ParseHello(message);

            if (_options.EnforceProtocolVersion && hello.Protocol != UartBridgeOptions.SupportedProtocolVersion)
            {
                var mismatch = new BridgeProtocolException(
                    hello.Protocol, UartBridgeOptions.SupportedProtocolVersion);
                _helloTcs?.TrySetException(mismatch);
                _closeRequested = true; // a version we cannot speak is not worth retrying
                TeardownSession(new BridgeDisconnectInfo(1002, mismatch.Message, mismatch, true));
                return;
            }

            Hello = hello;
            // hello carries the device state too, so the first state event is not
            // needed before the client knows where it stands.
            ApplyDeviceState(ControlMessages.ParseStateChange(message));

            SetConnection(BridgeConnectionState.Connected);
            _helloTcs?.TrySetResult(true);
            BridgeConnected?.Invoke(hello);

            if (_options.AutoConnectDevice && Device != DeviceState.Connected) _ = AutoConnectAsync();
        }

        async Task AutoConnectAsync()
        {
            try
            {
                // ConfigureAwait(true): the failure path raises an event, which
                // belongs on the main thread like every other event here.
                await ConnectDeviceAsync(_options.DeviceAddress, _options.DeviceName).ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                RaiseError(new BridgeError(
                    BridgeErrorCodes.ConnectFailed, $"auto-connect failed: {exception.Message}"));
            }
        }

        bool ApplyDeviceState(DeviceStateChange change)
        {
            bool changed = change.State != Device
                           || !Nullable.Equals(change.Device, this.DeviceInfo)
                           || change.MaxWrite != MaxWrite
                           || change.IsFailure;

            // Bytes buffered from the previous session must not prefix the next line.
            if (change.State != Device && Device == DeviceState.Connected) _lines.Reset();

            Device = change.State;
            DeviceInfo = change.Device;
            MaxWrite = change.MaxWrite;
            return changed;
        }

        void Complete(string id, JsonValue message)
        {
            if (id == null) return;
            Pending pending;
            lock (_pendingLock)
            {
                if (!_pending.TryGetValue(id, out pending)) return;
                _pending.Remove(id);
            }
            pending.Completion.TrySetResult(message);
        }

        bool Fail(string id, Exception exception)
        {
            Pending pending;
            lock (_pendingLock)
            {
                if (!_pending.TryGetValue(id, out pending)) return false;
                _pending.Remove(id);
            }
            pending.Completion.TrySetException(exception);
            return true;
        }

        void ExpirePendingRequests()
        {
            long now = Stopwatch.GetTimestamp();
            List<Pending> expired = null;

            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;

                List<string> keys = null;
                foreach (var entry in _pending)
                {
                    if (entry.Value.DeadlineTicks > now) continue;
                    (keys ??= new List<string>()).Add(entry.Key);
                    (expired ??= new List<Pending>()).Add(entry.Value);
                }
                if (keys == null) return;
                foreach (string key in keys) _pending.Remove(key);
            }

            foreach (var pending in expired)
            {
                double waited = (now - pending.StartTicks) / (double)Stopwatch.Frequency;
                pending.Completion.TrySetException(new TimeoutException(
                    $"'{pending.Description}' got no reply in {waited:0.#}s"));
            }
        }

        // ---- session teardown / reconnect ---------------------------------------------

        void TeardownSession(BridgeDisconnectInfo info)
        {
            bool wasLive = Connection != BridgeConnectionState.Disconnected || _transport != null;
            TeardownTransport();

            if (Device != DeviceState.Disconnected)
            {
                Device = DeviceState.Disconnected;
                DeviceInfo = null;
                MaxWrite = null;
                _lines.Reset();
                DeviceStateChanged?.Invoke(new DeviceStateChange(
                    DeviceState.Disconnected, null, null, "the bridge connection went away"));
            }

            FailAllPending(new InvalidOperationException($"the bridge connection went away ({info})"));
            DrainOutbox(new InvalidOperationException("the bridge connection went away"));

            bool retry = _options.AutoReconnect && !_closeRequested && !_disposed;
            if (retry) ScheduleReconnect($"disconnected ({info})");
            else SetConnection(BridgeConnectionState.Disconnected);

            if (wasLive) BridgeDisconnected?.Invoke(info);
        }

        void TeardownTransport()
        {
            _helloTcs?.TrySetCanceled();
            _helloTcs = null;

            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = null;

            var transport = _transport;
            _transport = null;
            transport?.Dispose();

            unchecked { _generation++; }
        }

        /// <summary>
        /// Drives reconnection from the pump rather than from a task continuation,
        /// so every state change still happens on the main thread and there is one
        /// place that owns the retry schedule.
        /// </summary>
        void MaybeReconnect()
        {
            if (_disposed) return;

            if (_connectInFlight != null && _connectInFlight.IsCompleted)
            {
                var finished = _connectInFlight;
                _connectInFlight = null;

                // Observe the exception either way, so it is not reported as
                // unobserved when nobody awaited the attempt.
                if (finished.IsFaulted && _reconnectOwned)
                {
                    var failure = finished.Exception?.GetBaseException();
                    if (failure is BridgeProtocolException)
                    {
                        _reconnectOwned = false;
                    }
                    else if (_options.AutoReconnect && !_closeRequested)
                    {
                        ScheduleReconnect($"reconnect failed ({failure?.Message})");
                    }
                }
            }

            if (_reconnectAtTicks == 0) return;
            if (Stopwatch.GetTimestamp() < _reconnectAtTicks) return;
            if (_connectInFlight != null && !_connectInFlight.IsCompleted) return;

            _reconnectAtTicks = 0;
            _reconnectOwned = true;
            _connectInFlight = AttemptAsync(CancellationToken.None);
        }

        void ScheduleReconnect(string why)
        {
            TimeSpan delay = NextBackoff();
            _reconnectAtTicks = Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);
            _reconnectOwned = true;
            SetConnection(BridgeConnectionState.Reconnecting);
            Log($"{why}; retrying in {delay.TotalSeconds:0.0}s");
        }

        TimeSpan NextBackoff()
        {
            double baseDelay = _options.ReconnectInitialDelay * Math.Pow(2, Math.Min(_reconnectAttempt, 8));
            _reconnectAttempt++;
            double capped = Math.Min(baseDelay, _options.ReconnectMaxDelay);
            // Jitter keeps several clients from stampeding a restarted bridge.
            double jittered = capped * (0.8 + _jitter.NextDouble() * 0.4);
            return TimeSpan.FromSeconds(jittered);
        }

        void FailAllPending(Exception exception)
        {
            List<Pending> aborted;
            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;
                aborted = new List<Pending>(_pending.Values);
                _pending.Clear();
            }
            foreach (var pending in aborted) pending.Completion.TrySetException(exception);
        }

        void DrainOutbox(Exception exception)
        {
            while (_outbox.TryDequeue(out var item))
            {
                item.Completion?.TrySetException(exception);
                if (item.Rented) ArrayPool<byte>.Shared.Return(item.Buffer);
            }
            // Drop the credits that belonged to the items we just discarded.
            while (_outboxSignal.CurrentCount > 0)
            {
                if (!_outboxSignal.Wait(0)) break;
            }
        }

        void SetConnection(BridgeConnectionState state)
        {
            if (Connection == state) return;
            Connection = state;
            ConnectionStateChanged?.Invoke(state);
        }

        void RaiseError(BridgeError error)
        {
            if (ErrorReceived != null) ErrorReceived.Invoke(error);
            else Log($"bridge error {error}");
        }

        void Log(string message)
        {
            if (_options.LogToConsole) Debug.Log($"[UartBridge] {message}");
        }

        void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(UartBridgeClient));
        }

        /// <summary>
        /// Close the socket and release everything. The client cannot be reused;
        /// build another. Safe to call twice.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _closeRequested = true;
            _reconnectOwned = false;
            _reconnectAtTicks = 0;

            BridgePump.Unregister(this);

            var transport = _transport;
            if (transport != null)
            {
                // Best-effort courtesy close; Dispose aborts regardless.
                try { _ = transport.CloseAsync(CancellationToken.None); } catch (Exception) { }
            }
            TeardownTransport();

            FailAllPending(new ObjectDisposedException(nameof(UartBridgeClient)));
            DrainOutbox(new ObjectDisposedException(nameof(UartBridgeClient)));
            while (_inbox.TryDequeue(out var frame))
            {
                if (frame.Buffer != null) ArrayPool<byte>.Shared.Return(frame.Buffer);
            }

            _outboxSignal.Dispose();
            Connection = BridgeConnectionState.Disconnected;
            Device = DeviceState.Disconnected;
        }
    }
}
