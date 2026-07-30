using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace UartBle.Bridge.Samples
{
    /// <summary>
    /// A serial terminal: scan, connect, type a line, see what comes back.
    /// <para>
    /// Wire the four UI fields in the inspector, or leave them empty and read the
    /// transcript in the Console. Nothing here needs a bridge configured with a
    /// target device — the Scan button finds one.
    /// </para>
    /// </summary>
    public sealed class LineConsoleSample : MonoBehaviour
    {
        [Header("Bridge")]
        [SerializeField] string _url = "ws://127.0.0.1:8765";
        [SerializeField] string _token = "";

        [Header("UI (all optional)")]
        [SerializeField] Text _transcript;
        [SerializeField] Text _status;
        [SerializeField] InputField _input;
        [SerializeField] Button _scanButton;

        readonly Queue<string> _history = new Queue<string>();
        readonly CancellationTokenSource _lifetime = new CancellationTokenSource();

        UartBridgeClient _client;

        async void Start()
        {
            var options = new UartBridgeOptions
            {
                Url = _url,
                Token = _token,
                LogToConsole = true,
            };
            options.Line.Terminator = LineTerminator.CrLf;

            _client = new UartBridgeClient(options);
            _client.LineReceived += line => Write($"< {line}");
            _client.ErrorReceived += error => Write($"! {error}");
            _client.ConnectionStateChanged += _ => RefreshStatus();
            _client.DeviceStateChanged += change =>
            {
                Write(change.IsFailure ? $"! {change.Error}" : $"* device {change.State}");
                RefreshStatus();
            };

            // onSubmit, not onEndEdit: the latter also fires on focus loss.
            if (_input != null) _input.onSubmit.AddListener(OnSubmit);
            if (_scanButton != null) _scanButton.onClick.AddListener(() => _ = ScanAndConnect());

            RefreshStatus();
            Write($"connecting to {_url}…");

            try
            {
                await _client.StartAsync(_lifetime.Token);
                Write($"* bridge {_client.Hello.Server}");
            }
            catch (OperationCanceledException)
            {
                // The scene went away while we were still trying.
            }
        }

        void OnSubmit(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            if (!_client.TrySendLine(text))
            {
                Write("! not connected");
                return;
            }

            Write($"> {text}");
            _input.text = "";
            _input.ActivateInputField();
        }

        async Task ScanAndConnect()
        {
            try
            {
                Write("* scanning…");
                DeviceInfo[] devices = await _client.ScanAsync(5f, _lifetime.Token);
                foreach (var device in devices) Write($"  {device}");

                if (devices.Length == 0)
                {
                    Write("! nothing found — is Bluetooth on?");
                    return;
                }

                // Strongest signal first, so the nearest device is a fair guess.
                Write($"* connecting to {devices[0]}");
                await _client.ConnectDeviceAsync(devices[0].Address, cancellationToken: _lifetime.Token);
                await _client.WaitForDeviceAsync(TimeSpan.FromSeconds(20), _lifetime.Token);
                Write("* ready");
            }
            catch (BridgeException exception)
            {
                Write($"! {exception.Code}: {exception.Detail}");
            }
            catch (TimeoutException exception)
            {
                Write($"! {exception.Message}");
            }
            catch (OperationCanceledException)
            {
            }
        }

        void RefreshStatus()
        {
            if (_status == null) return;
            _status.text = _client == null
                ? "—"
                : $"bridge: {_client.Connection}    device: {_client.Device}";
        }

        void Write(string line)
        {
            Debug.Log($"[uart] {line}");
            if (_transcript == null) return;

            _history.Enqueue(line);
            while (_history.Count > 200) _history.Dequeue();
            _transcript.text = string.Join("\n", _history);
        }

        void OnDestroy()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
            _client?.Dispose();
        }
    }
}
