using System;

namespace UartBle.Bridge
{
    /// <summary>
    /// Message framing for binary traffic, the counterpart to
    /// <see cref="LineAssembler"/> for text.
    /// <para>
    /// BLE UART is a stream: one WebSocket frame is not one device message. If
    /// your firmware sends structured binary, both ends need a framing rule. This
    /// implements the simplest one that works — a little-endian <c>uint16</c>
    /// length followed by that many payload bytes — and reassembles it from
    /// however the notifications happen to land.
    /// </para>
    /// <para>
    /// Your firmware must write the same shape. There is nothing magic about this
    /// choice; if your device already uses COBS or a length-and-CRC header, write
    /// the equivalent of this class for it.
    /// </para>
    /// <example><code>
    /// var framer = new LengthPrefixFramer();
    /// client.DataReceived += data =>
    /// {
    ///     framer.Append(data);
    ///     while (framer.TryRead(out var packet)) Handle(packet);
    /// };
    /// client.Send(LengthPrefixFramer.Frame(payload));
    /// </code></example>
    /// <para>Not thread-safe; feed it from the main thread, like everything else here.</para>
    /// </summary>
    public sealed class LengthPrefixFramer
    {
        /// <summary>Largest payload a <c>uint16</c> prefix can describe.</summary>
        public const int AbsoluteMaxPayload = ushort.MaxValue;

        const int HeaderSize = 2;

        readonly int _maxPayload;
        byte[] _buffer;
        int _length;
        int _read;

        /// <param name="maxPayload">
        /// Payloads larger than this are treated as a desynchronised stream rather
        /// than a real packet, which stops a corrupt length from making the framer
        /// allocate wildly.
        /// </param>
        public LengthPrefixFramer(int maxPayload = 4096)
        {
            if (maxPayload < 1 || maxPayload > AbsoluteMaxPayload)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxPayload), $"must be between 1 and {AbsoluteMaxPayload}");
            }
            _maxPayload = maxPayload;
            _buffer = new byte[Math.Min(512, maxPayload + HeaderSize)];
        }

        /// <summary>Bytes held for a packet that has not fully arrived.</summary>
        public int Pending => _length - _read;

        /// <summary>
        /// Raised with the offending length when a header claims a payload larger
        /// than <c>maxPayload</c>. The buffer is dropped, since there is no way to
        /// tell where the next real header starts.
        /// </summary>
        public event Action<int> Desynchronised;

        /// <summary>Wrap a payload for sending.</summary>
        public static byte[] Frame(ReadOnlySpan<byte> payload)
        {
            if (payload.Length > AbsoluteMaxPayload)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(payload), $"a uint16 prefix cannot describe {payload.Length} bytes");
            }

            var framed = new byte[HeaderSize + payload.Length];
            framed[0] = (byte)(payload.Length & 0xFF);
            framed[1] = (byte)((payload.Length >> 8) & 0xFF);
            payload.CopyTo(new Span<byte>(framed, HeaderSize, payload.Length));
            return framed;
        }

        /// <summary>Add received bytes. Follow with <see cref="TryRead"/> until it returns false.</summary>
        public void Append(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) return;

            Compact();
            if (_length + data.Length > _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + data.Length));
            }
            data.CopyTo(new Span<byte>(_buffer, _length, data.Length));
            _length += data.Length;
        }

        /// <summary>Take the next complete packet, or return false if one has not arrived yet.</summary>
        public bool TryRead(out byte[] payload)
        {
            payload = null;
            int available = _length - _read;
            if (available < HeaderSize) return false;

            int size = _buffer[_read] | (_buffer[_read + 1] << 8);
            if (size > _maxPayload)
            {
                Reset();
                Desynchronised?.Invoke(size);
                return false;
            }
            if (available < HeaderSize + size) return false;

            payload = new byte[size];
            Buffer.BlockCopy(_buffer, _read + HeaderSize, payload, 0, size);
            _read += HeaderSize + size;
            return true;
        }

        /// <summary>Discard everything buffered. Use after a device reconnect.</summary>
        public void Reset()
        {
            _length = 0;
            _read = 0;
        }

        void Compact()
        {
            if (_read == 0) return;
            int remaining = _length - _read;
            if (remaining > 0) Buffer.BlockCopy(_buffer, _read, _buffer, 0, remaining);
            _length = remaining;
            _read = 0;
        }
    }

    /// <summary>Convenience wrappers that pair the client with a framing scheme.</summary>
    public static class UartBridgeClientExtensions
    {
        /// <summary>Send a length-prefixed packet. See <see cref="LengthPrefixFramer"/>.</summary>
        public static void SendPacket(this UartBridgeClient client, ReadOnlySpan<byte> payload)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            client.Send(LengthPrefixFramer.Frame(payload));
        }

        /// <summary>Send a length-prefixed packet and await the moment it leaves the socket.</summary>
        public static System.Threading.Tasks.Task SendPacketAsync(
            this UartBridgeClient client,
            byte[] payload,
            System.Threading.CancellationToken cancellationToken = default)
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            return client.SendAsync(LengthPrefixFramer.Frame(payload), cancellationToken);
        }
    }
}
