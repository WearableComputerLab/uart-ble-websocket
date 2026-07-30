using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace UartBle.Bridge.Samples
{
    /// <summary>
    /// Binary traffic two ways.
    /// <para>
    /// <b>Packets</b> — <see cref="LengthPrefixFramer"/> turns the BLE byte stream
    /// back into discrete messages.
    /// </para>
    /// <para>
    /// <b>Bulk</b> — <c>SendChunkedAsync</c> pushes a large payload a write at a
    /// time, sized to the negotiated MTU, and reports progress.
    /// </para>
    /// <para>
    /// Both need firmware that speaks the same framing. Point this at a device
    /// that echoes, or read it as a worked example rather than running it.
    /// </para>
    /// </summary>
    public sealed class BinaryTransferSample : MonoBehaviour
    {
        [SerializeField] string _url = "ws://127.0.0.1:8765";

        [Tooltip("Bytes in the payload the U key uploads.")]
        [SerializeField] int _uploadSize = 64 * 1024;

        readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

        UartBridgeClient _client;
        LengthPrefixFramer _framer;
        float _uploadProgress = -1f;
        int _packetsReceived;
        long _bytesReceived;

        async void Start()
        {
            var options = new UartBridgeOptions { Url = _url, LogToConsole = true };
            // Nothing here is text, so skip the line assembler entirely.
            options.Line.Enabled = false;

            _client = new UartBridgeClient(options);
            _framer = new LengthPrefixFramer(maxPayload: 4096);
            _framer.Desynchronised += size =>
                Debug.LogWarning($"[uart] dropped the buffer: a header claimed {size} bytes");

            _client.DataReceived += OnData;
            _client.DeviceStateChanged += change =>
            {
                // Bytes from the old session must not be read as the start of a
                // packet in the new one.
                if (change.State != DeviceState.Connected) _framer.Reset();
            };

            try
            {
                await _client.StartAsync(_lifetime.Token);
                await _client.WaitForDeviceAsync(TimeSpan.FromSeconds(30), _lifetime.Token);
                Debug.Log($"[uart] ready — MTU write size {_client.MaxWrite}");
            }
            catch (OperationCanceledException)
            {
            }
            catch (TimeoutException exception)
            {
                Debug.LogWarning($"[uart] {exception.Message}");
            }
        }

        void OnData(ReadOnlySpan<byte> data)
        {
            _bytesReceived += data.Length;

            // One notification is not one message: feed everything in, then take
            // out whatever complete packets that produced.
            _framer.Append(data);
            while (_framer.TryRead(out byte[] packet))
            {
                _packetsReceived++;
                Handle(packet);
            }
        }

        void Handle(byte[] packet)
        {
            Debug.Log($"[uart] packet #{_packetsReceived}, {packet.Length} bytes");
        }

        void SendOnePacket()
        {
            var payload = new byte[] { 0x01, 0x00, 0xAB, 0xCD };
            _client.SendPacket(payload);
            Debug.Log($"[uart] sent a {payload.Length}-byte packet");
        }

        async Task UploadAsync()
        {
            var payload = new byte[_uploadSize];
            new System.Random(42).NextBytes(payload);

            _uploadProgress = 0f;
            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                await _client.SendChunkedAsync(
                    payload,
                    chunkSize: 0, // 0 means "whatever the negotiated MTU allows"
                    progress: new Progress<float>(p => _uploadProgress = p),
                    cancellationToken: _lifetime.Token);

                double seconds = started.Elapsed.TotalSeconds;
                Debug.Log($"[uart] uploaded {payload.Length} bytes in {seconds:0.0}s " +
                          $"({payload.Length / seconds / 1024:0.0} KiB/s)");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                Debug.LogError($"[uart] upload failed: {exception.Message}");
            }
            finally
            {
                _uploadProgress = -1f;
            }
        }

        void OnGUI()
        {
            if (_client == null) return;

            GUILayout.BeginArea(new Rect(10, 10, 360, 150), GUI.skin.box);
            GUILayout.Label($"bridge: {_client.Connection}    device: {_client.Device}");
            GUILayout.Label($"max write: {_client.MaxWrite?.ToString() ?? "—"}");
            GUILayout.Label($"received: {_bytesReceived} bytes in {_packetsReceived} packets");

            GUI.enabled = _client.IsDeviceConnected && _uploadProgress < 0f;
            if (GUILayout.Button("Send one packet")) SendOnePacket();
            if (GUILayout.Button($"Upload {_uploadSize} bytes")) _ = UploadAsync();
            GUI.enabled = true;

            if (_uploadProgress >= 0f) GUILayout.Label($"uploading… {_uploadProgress:P0}");
            GUILayout.EndArea();
        }

        void OnDestroy()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            _client?.Dispose();
        }
    }
}
