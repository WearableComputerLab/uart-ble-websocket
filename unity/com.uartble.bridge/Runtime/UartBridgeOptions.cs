using System;
using System.Text;
using UnityEngine;

namespace UartBle.Bridge
{
    /// <summary>Where the token goes on the handshake.</summary>
    public enum TokenPlacement
    {
        /// <summary>Header everywhere it works, query parameter on WebGL. What you want.</summary>
        Auto,

        /// <summary><c>Authorization: Bearer &lt;token&gt;</c>. Unavailable in the browser.</summary>
        Header,

        /// <summary><c>?token=&lt;token&gt;</c>. Ends up in logs and proxy history.</summary>
        Query,
    }

    /// <summary>Text encoding for the line API.</summary>
    public enum UartTextEncoding
    {
        Utf8,
        Ascii,

        /// <summary>ISO-8859-1. Every byte maps to a character, so nothing is ever lost.</summary>
        Latin1,
    }

    /// <summary>How outgoing lines are terminated.</summary>
    public enum LineTerminator
    {
        /// <summary><c>\r\n</c>. What most AT-style firmware expects.</summary>
        CrLf,

        /// <summary><c>\n</c>.</summary>
        Lf,

        /// <summary><c>\r</c>.</summary>
        Cr,

        /// <summary>Nothing appended — you are terminating lines yourself.</summary>
        None,
    }

    /// <summary>Line-splitting behaviour for the text API.</summary>
    [Serializable]
    public sealed class LineOptions
    {
        [Tooltip("Split incoming bytes into lines and raise LineReceived. Raw DataReceived fires either way.")]
        public bool Enabled = true;

        [Tooltip("Encoding used for both directions of the line API.")]
        public UartTextEncoding Encoding = UartTextEncoding.Utf8;

        [Tooltip("Appended to every SendLine payload.")]
        public LineTerminator Terminator = LineTerminator.CrLf;

        [Tooltip("Treat a lone CR as a line break too, for firmware that only sends \\r.")]
        public bool SplitOnCarriageReturn = false;

        [Tooltip("Bytes buffered before a line is abandoned. Guards against a device that never sends a terminator.")]
        public int MaxLineLength = 8192;

        [Tooltip("Lines kept for TryReadLine polling. Oldest are dropped when full. Zero disables polling.")]
        public int PollQueueCapacity = 1024;

        internal Encoding ResolveEncoding()
        {
            switch (Encoding)
            {
                case UartTextEncoding.Ascii: return System.Text.Encoding.ASCII;
                case UartTextEncoding.Latin1: return System.Text.Encoding.GetEncoding(28591);
                default: return new UTF8Encoding(false); // never emit a BOM down a UART
            }
        }

        internal string ResolveTerminator()
        {
            switch (Terminator)
            {
                case LineTerminator.Lf: return "\n";
                case LineTerminator.Cr: return "\r";
                case LineTerminator.None: return string.Empty;
                default: return "\r\n";
            }
        }
    }

    /// <summary>Everything <see cref="UartBridgeClient"/> needs to know up front.</summary>
    [Serializable]
    public sealed class UartBridgeOptions
    {
        /// <summary>The protocol major version this package implements.</summary>
        public const int SupportedProtocolVersion = 1;

        [Tooltip("Bridge WebSocket endpoint.")]
        public string Url = "ws://127.0.0.1:8765";

        [Tooltip("Bearer token, if the bridge was started with one. Leave empty for a localhost bridge.")]
        public string Token = "";

        public TokenPlacement TokenPlacement = TokenPlacement.Auto;

        [Tooltip("Reopen the socket after an unexpected close.")]
        public bool AutoReconnect = true;

        [Tooltip("Delay before the first reconnect attempt, in seconds.")]
        public float ReconnectInitialDelay = 0.5f;

        [Tooltip("Ceiling for the exponential backoff, in seconds.")]
        public float ReconnectMaxDelay = 10f;

        [Tooltip("Ask the bridge to connect to a device as soon as we get hello.")]
        public bool AutoConnectDevice = false;

        [Tooltip("Device address for AutoConnectDevice. Leave both address and name empty to use the bridge's configured target.")]
        public string DeviceAddress = "";

        [Tooltip("Device name for AutoConnectDevice.")]
        public string DeviceName = "";

        [Tooltip("How long a control command waits for its reply, in seconds.")]
        public float RequestTimeout = 10f;

        [Tooltip("Default timeout passed to ScanAsync when none is given, in seconds.")]
        public float ScanTimeout = 5f;

        [Tooltip("Drain the receive queue from the player loop. Turn off to call Pump() yourself.")]
        public bool AutoPump = true;

        [Tooltip("Refuse to run against a bridge announcing a different protocol version.")]
        public bool EnforceProtocolVersion = true;

        [Tooltip("Route client diagnostics through UnityEngine.Debug.")]
        public bool LogToConsole = false;

        public LineOptions Line = new LineOptions();

        /// <summary>Deep copy, so a caller can reuse one options object for several clients.</summary>
        public UartBridgeOptions Clone()
        {
            return new UartBridgeOptions
            {
                Url = Url,
                Token = Token,
                TokenPlacement = TokenPlacement,
                AutoReconnect = AutoReconnect,
                ReconnectInitialDelay = ReconnectInitialDelay,
                ReconnectMaxDelay = ReconnectMaxDelay,
                AutoConnectDevice = AutoConnectDevice,
                DeviceAddress = DeviceAddress,
                DeviceName = DeviceName,
                RequestTimeout = RequestTimeout,
                ScanTimeout = ScanTimeout,
                AutoPump = AutoPump,
                EnforceProtocolVersion = EnforceProtocolVersion,
                LogToConsole = LogToConsole,
                Line = new LineOptions
                {
                    Enabled = Line.Enabled,
                    Encoding = Line.Encoding,
                    Terminator = Line.Terminator,
                    SplitOnCarriageReturn = Line.SplitOnCarriageReturn,
                    MaxLineLength = Line.MaxLineLength,
                    PollQueueCapacity = Line.PollQueueCapacity,
                },
            };
        }

        /// <summary>
        /// The URL actually dialled, with the token appended when it cannot ride on
        /// a header.
        /// </summary>
        internal Uri BuildUri(bool canSetHeaders)
        {
            var builder = new UriBuilder(Url);
            if (!string.IsNullOrEmpty(Token) && !UseHeader(canSetHeaders))
            {
                string pair = "token=" + Uri.EscapeDataString(Token);
                builder.Query = string.IsNullOrEmpty(builder.Query)
                    ? pair
                    : builder.Query.TrimStart('?') + "&" + pair;
            }
            return builder.Uri;
        }

        /// <summary>The Authorization header value, or null when the token rides in the query.</summary>
        internal string BuildAuthorizationHeader(bool canSetHeaders)
        {
            if (string.IsNullOrEmpty(Token) || !UseHeader(canSetHeaders)) return null;
            return "Bearer " + Token;
        }

        bool UseHeader(bool canSetHeaders)
        {
            switch (TokenPlacement)
            {
                case TokenPlacement.Header: return true;
                case TokenPlacement.Query: return false;
                default: return canSetHeaders;
            }
        }

        internal void Validate()
        {
            if (string.IsNullOrWhiteSpace(Url)) throw new ArgumentException("Url must be set", nameof(Url));
            if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "ws" && uri.Scheme != "wss"))
            {
                throw new ArgumentException($"Url must be a ws:// or wss:// URL, got '{Url}'", nameof(Url));
            }
            if (Line == null) Line = new LineOptions();
            if (Line.MaxLineLength < 1) Line.MaxLineLength = 1;
            if (ReconnectInitialDelay <= 0f) ReconnectInitialDelay = 0.1f;
            if (ReconnectMaxDelay < ReconnectInitialDelay) ReconnectMaxDelay = ReconnectInitialDelay;
            if (RequestTimeout <= 0f) RequestTimeout = 10f;
        }
    }
}
