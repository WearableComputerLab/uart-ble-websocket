using System;

namespace UartBle.Bridge
{
    /// <summary>Our link to the bridge process — not to the BLE device.</summary>
    public enum BridgeConnectionState
    {
        /// <summary>No socket, and none being opened.</summary>
        Disconnected,

        /// <summary>Opening the socket, or waiting for the <c>hello</c> frame.</summary>
        Connecting,

        /// <summary>Socket open and <c>hello</c> received.</summary>
        Connected,

        /// <summary>
        /// The socket dropped and the client is working on it — whether a retry is
        /// waiting out its backoff or already dialling. It stays in this state
        /// until it succeeds, rather than flickering once per attempt.
        /// </summary>
        Reconnecting,
    }

    /// <summary>The bridge's view of the BLE device. Mirrors the protocol's <c>state</c> values.</summary>
    public enum DeviceState
    {
        Disconnected,
        Scanning,
        Connecting,

        /// <summary>The only state in which writes reach the device.</summary>
        Connected,
    }

    /// <summary>A device the bridge has seen or connected to.</summary>
    [Serializable]
    public struct DeviceInfo : IEquatable<DeviceInfo>
    {
        /// <summary>Platform-specific address string. On macOS this is a UUID, not a MAC.</summary>
        public string Address;

        /// <summary>Advertised name, or <c>null</c> — plenty of peripherals do not advertise one.</summary>
        public string Name;

        /// <summary>Signal strength in dBm, present on scan results only.</summary>
        public int? Rssi;

        public bool Equals(DeviceInfo other) =>
            string.Equals(Address, other.Address, StringComparison.Ordinal) &&
            string.Equals(Name, other.Name, StringComparison.Ordinal) &&
            Rssi == other.Rssi;

        public override bool Equals(object obj) => obj is DeviceInfo other && Equals(other);

        public override int GetHashCode() => Address == null ? 0 : Address.GetHashCode();

        public override string ToString()
        {
            string label = string.IsNullOrEmpty(Name) ? "<unnamed>" : Name;
            return Rssi.HasValue ? $"{Address} {Rssi.Value} dBm {label}" : $"{Address} {label}";
        }
    }

    /// <summary>A device state transition, as reported by a <c>state</c> message.</summary>
    public readonly struct DeviceStateChange
    {
        public readonly DeviceState State;

        /// <summary>The device involved, when one is known.</summary>
        public readonly DeviceInfo? Device;

        /// <summary>
        /// Largest payload a single BLE write accepts. Non-null only while connected.
        /// Useful for pre-splitting; the bridge splits oversized writes anyway.
        /// </summary>
        public readonly int? MaxWrite;

        /// <summary>Set only when the transition was caused by a failure.</summary>
        public readonly string Error;

        public DeviceStateChange(DeviceState state, DeviceInfo? device, int? maxWrite, string error)
        {
            State = state;
            Device = device;
            MaxWrite = maxWrite;
            Error = error;
        }

        public bool IsFailure => !string.IsNullOrEmpty(Error);

        public override string ToString() =>
            IsFailure ? $"{State} ({Error})" : State.ToString();
    }

    /// <summary>An <c>error</c> control message. Errors never close the connection.</summary>
    public readonly struct BridgeError
    {
        /// <summary>Machine-readable code, e.g. <c>not_connected</c>. See <see cref="BridgeErrorCodes"/>.</summary>
        public readonly string Code;

        public readonly string Message;

        public BridgeError(string code, string message)
        {
            Code = code;
            Message = message;
        }

        public override string ToString() => $"{Code}: {Message}";
    }

    /// <summary>The error codes the bridge defines, as constants worth comparing against.</summary>
    public static class BridgeErrorCodes
    {
        public const string BadRequest = "bad_request";
        public const string UnsupportedType = "unsupported_type";
        public const string NotConnected = "not_connected";
        public const string Busy = "busy";
        public const string ScanFailed = "scan_failed";
        public const string ConnectFailed = "connect_failed";
        public const string WriteFailed = "write_failed";
        public const string InternalError = "internal_error";

        /// <summary>Raised locally when a line exceeds <see cref="LineOptions.MaxLineLength"/>.</summary>
        public const string LineTooLong = "line_too_long";
    }

    /// <summary>The bridge's <c>hello</c>, captured when the socket opens.</summary>
    public readonly struct BridgeHello
    {
        public readonly int Protocol;

        /// <summary>Server identification, e.g. <c>uart-ble-websocket/0.1.0</c>.</summary>
        public readonly string Server;

        /// <summary>The device the bridge was configured to target, if any.</summary>
        public readonly string TargetAddress;

        public readonly string TargetName;

        public BridgeHello(int protocol, string server, string targetAddress, string targetName)
        {
            Protocol = protocol;
            Server = server;
            TargetAddress = targetAddress;
            TargetName = targetName;
        }
    }

    /// <summary>Why the socket to the bridge went away.</summary>
    public readonly struct BridgeDisconnectInfo
    {
        /// <summary>WebSocket close code. <c>1013</c> means we could not drain device output fast enough.</summary>
        public readonly int CloseCode;

        public readonly string Reason;

        /// <summary>Set when the socket failed rather than closed cleanly.</summary>
        public readonly Exception Exception;

        /// <summary>True when the client asked for the close, so no reconnect is coming.</summary>
        public readonly bool Requested;

        public BridgeDisconnectInfo(int closeCode, string reason, Exception exception, bool requested)
        {
            CloseCode = closeCode;
            Reason = reason;
            Exception = exception;
            Requested = requested;
        }

        /// <summary>The bridge dropped us for falling behind on device output.</summary>
        public bool WasTooSlow => CloseCode == 1013;

        public override string ToString()
        {
            if (Exception != null) return $"{Exception.GetType().Name}: {Exception.Message}";
            return string.IsNullOrEmpty(Reason) ? $"close {CloseCode}" : $"close {CloseCode}: {Reason}";
        }
    }

    /// <summary>An <c>error</c> reply to a command we sent.</summary>
    public sealed class BridgeException : Exception
    {
        public BridgeException(string code, string message) : base($"{code}: {message}")
        {
            Code = code;
            Detail = message;
        }

        /// <summary>See <see cref="BridgeErrorCodes"/>.</summary>
        public string Code { get; }

        /// <summary>The server's message, without the code prefix.</summary>
        public string Detail { get; }
    }

    /// <summary>The bridge speaks a protocol version this package does not know.</summary>
    public sealed class BridgeProtocolException : Exception
    {
        public BridgeProtocolException(int received, int expected)
            : base($"bridge speaks protocol {received}, this client speaks {expected}")
        {
            Received = received;
            Expected = expected;
        }

        public int Received { get; }
        public int Expected { get; }
    }

    /// <summary>
    /// Receives raw device output. The span is valid only for the duration of the
    /// call — copy with <c>ToArray()</c> if you need to keep it.
    /// </summary>
    public delegate void UartDataHandler(ReadOnlySpan<byte> data);
}
