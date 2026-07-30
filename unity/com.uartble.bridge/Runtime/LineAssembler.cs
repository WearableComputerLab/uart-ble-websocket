using System;
using System.Text;

namespace UartBle.Bridge
{
    /// <summary>
    /// Turns a byte stream into lines.
    /// <para>
    /// BLE UART gives you notifications, not messages: one line can arrive across
    /// three notifications and three lines can share one. This buffers until a
    /// terminator shows up. <c>\r\n</c> and <c>\n</c> both end a line, and a
    /// trailing <c>\r</c> is stripped; set <see cref="LineOptions.SplitOnCarriageReturn"/>
    /// for firmware that only ever sends <c>\r</c>.
    /// </para>
    /// <para>Not thread-safe — <see cref="UartBridgeClient"/> only touches it from the main thread.</para>
    /// </summary>
    public sealed class LineAssembler
    {
        readonly Encoding _encoding;
        readonly bool _splitOnCr;
        readonly int _maxLength;

        byte[] _buffer;
        int _length;

        /// <summary>Set while discarding the remainder of a line that blew the length limit.</summary>
        bool _overflowed;

        public LineAssembler(Encoding encoding, bool splitOnCarriageReturn = false, int maxLineLength = 8192)
        {
            _encoding = encoding ?? throw new ArgumentNullException(nameof(encoding));
            _splitOnCr = splitOnCarriageReturn;
            _maxLength = Math.Max(1, maxLineLength);
            _buffer = new byte[Math.Min(256, _maxLength)];
        }

        /// <summary>Bytes held for the line currently being assembled.</summary>
        public int Pending => _length;

        /// <summary>Raised once per line that exceeded the length limit; the line itself is discarded.</summary>
        public event Action<int> LineOverflowed;

        /// <summary>
        /// Feed a chunk of device output. <paramref name="onLine"/> is invoked once
        /// per completed line, in order, before this returns.
        /// </summary>
        public void Append(ReadOnlySpan<byte> data, Action<string> onLine)
        {
            if (onLine == null) throw new ArgumentNullException(nameof(onLine));

            int start = 0;
            for (int i = 0; i < data.Length; i++)
            {
                byte b = data[i];
                bool isBreak = b == (byte)'\n' || (_splitOnCr && b == (byte)'\r');
                if (!isBreak) continue;

                Accumulate(data.Slice(start, i - start));
                start = i + 1;

                if (_splitOnCr && b == (byte)'\r' && i + 1 < data.Length && data[i + 1] == (byte)'\n')
                {
                    // Consume the LF of a CRLF pair so it does not emit an empty line.
                    i++;
                    start = i + 1;
                }

                Emit(onLine);
            }

            Accumulate(data.Slice(start));
        }

        /// <summary>
        /// Emit whatever has been buffered without waiting for a terminator. For
        /// prompts like <c>"OK&gt; "</c> that a device sends without a newline.
        /// Returns false when nothing was buffered.
        /// </summary>
        public bool Flush(Action<string> onLine)
        {
            if (onLine == null) throw new ArgumentNullException(nameof(onLine));
            if (_length == 0 && !_overflowed) return false;
            bool hadContent = _length > 0;
            Emit(onLine);
            return hadContent;
        }

        /// <summary>Drop any partial line. Use after a device reconnect, so stale bytes do not prefix the next line.</summary>
        public void Reset()
        {
            _length = 0;
            _overflowed = false;
        }

        void Accumulate(ReadOnlySpan<byte> chunk)
        {
            if (chunk.Length == 0) return;
            if (_overflowed) return;

            if (_length + chunk.Length > _maxLength)
            {
                _overflowed = true;
                int lost = _length + chunk.Length;
                _length = 0;
                LineOverflowed?.Invoke(lost);
                return;
            }

            if (_length + chunk.Length > _buffer.Length)
            {
                int capacity = Math.Max(_buffer.Length * 2, _length + chunk.Length);
                Array.Resize(ref _buffer, Math.Min(capacity, _maxLength));
            }

            chunk.CopyTo(new Span<byte>(_buffer, _length, chunk.Length));
            _length += chunk.Length;
        }

        void Emit(Action<string> onLine)
        {
            if (_overflowed)
            {
                // The line was already reported as lost; swallow its tail.
                _overflowed = false;
                _length = 0;
                return;
            }

            int end = _length;
            if (end > 0 && _buffer[end - 1] == (byte)'\r') end--; // CRLF
            string line = end == 0 ? string.Empty : _encoding.GetString(_buffer, 0, end);
            _length = 0;
            onLine(line);
        }
    }
}
