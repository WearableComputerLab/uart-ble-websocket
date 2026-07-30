using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Events;

namespace UartBle.Bridge
{
    /// <summary>
    /// Drop-in component wrapping a <see cref="UartBridgeClient"/>: configure the
    /// bridge in the inspector, wire <see cref="OnLineReceived"/> to something, and
    /// you have a working UART link without writing connection code.
    /// <para>
    /// Everything it does is available on <see cref="Client"/> directly, which is
    /// what you want as soon as the logic grows past a couple of handlers.
    /// </para>
    /// </summary>
    [AddComponentMenu("BLE UART/UART Bridge")]
    [DisallowMultipleComponent]
    public sealed class UartBridgeBehaviour : MonoBehaviour
    {
        [Serializable] public sealed class LineEvent : UnityEvent<string> { }
        [Serializable] public sealed class DeviceStateEvent : UnityEvent<DeviceState> { }
        [Serializable] public sealed class ErrorEvent : UnityEvent<string> { }

        [SerializeField]
        UartBridgeOptions _options = new UartBridgeOptions();

        [SerializeField]
        [Tooltip("Connect on Start. Turn off to call Connect() when your scene is ready.")]
        bool _connectOnStart = true;

        [SerializeField]
        [Tooltip("Keep the client alive across scene loads.")]
        bool _persistAcrossScenes = false;

        [Header("Events")]
        [Tooltip("One completed line of device output.")]
        public LineEvent OnLineReceived = new LineEvent();

        [Tooltip("The bridge's device link changed state.")]
        public DeviceStateEvent OnDeviceStateChanged = new DeviceStateEvent();

        [Tooltip("The device connected and is ready for writes.")]
        public UnityEvent OnDeviceReady = new UnityEvent();

        [Tooltip("An error the bridge reported, formatted as 'code: message'.")]
        public ErrorEvent OnError = new ErrorEvent();

        UartBridgeClient _client;
        CancellationTokenSource _lifetime;

        /// <summary>
        /// The underlying client, created on <c>Awake</c>. Null after the component
        /// is destroyed.
        /// </summary>
        public UartBridgeClient Client => _client;

        /// <summary>True when writes will reach the device.</summary>
        public bool IsDeviceConnected => _client != null && _client.IsDeviceConnected;

        void Awake()
        {
            if (_persistAcrossScenes) DontDestroyOnLoad(gameObject);

            _lifetime = new CancellationTokenSource();
            _client = new UartBridgeClient(_options);
            _client.LineReceived += line => OnLineReceived.Invoke(line);
            _client.ErrorReceived += error => OnError.Invoke(error.ToString());
            _client.DeviceStateChanged += change =>
            {
                OnDeviceStateChanged.Invoke(change.State);
                if (change.State == DeviceState.Connected) OnDeviceReady.Invoke();
            };
        }

        void Start()
        {
            if (_connectOnStart) Connect();
        }

        /// <summary>Connect, retrying with backoff until it works or the component goes away.</summary>
        public void Connect()
        {
            if (_client == null) return;
            _ = ConnectAsync();
        }

        async Task ConnectAsync()
        {
            try
            {
                await _client.StartAsync(_lifetime.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // The component went away mid-attempt.
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"[UartBridge] gave up connecting: {exception.Message}", this);
            }
        }

        /// <summary>Close the socket and stop reconnecting.</summary>
        public void Disconnect()
        {
            if (_client == null) return;
            _ = _client.CloseAsync();
        }

        /// <summary>Send one line, terminator appended. Does nothing when the bridge is not connected.</summary>
        public void SendLine(string line)
        {
            _client?.TrySendLine(line);
        }

        /// <summary>Send raw bytes. Does nothing when the bridge is not connected.</summary>
        public void Send(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            _client?.TrySend(data);
        }

        void OnDestroy()
        {
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            _client?.Dispose();
            _client = null;
        }
    }
}
