using System.Collections.Generic;
using System.Text;
using NUnit.Framework;

namespace UartBle.Bridge.Tests
{
    public class LineAssemblerTests
    {
        static LineAssembler Make(bool splitOnCr = false, int max = 8192) =>
            new LineAssembler(new UTF8Encoding(false), splitOnCr, max);

        static List<string> Feed(LineAssembler assembler, params string[] chunks)
        {
            var lines = new List<string>();
            foreach (string chunk in chunks)
            {
                assembler.Append(Encoding.UTF8.GetBytes(chunk), lines.Add);
            }
            return lines;
        }

        [Test]
        public void SplitsOnLineFeedAndStripsCarriageReturn()
        {
            var lines = Feed(Make(), "one\r\ntwo\nthree\r\n");

            CollectionAssert.AreEqual(new[] { "one", "two", "three" }, lines);
        }

        [Test]
        public void ReassemblesLinesSplitAcrossNotifications()
        {
            var assembler = Make();

            // What a real BLE peripheral does: a line arrives in pieces.
            var lines = Feed(assembler, "he", "ll", "o wor", "ld\r", "\nnext\n");

            CollectionAssert.AreEqual(new[] { "hello world", "next" }, lines);
        }

        [Test]
        public void SeveralLinesInOneNotification()
        {
            var lines = Feed(Make(), "a\nb\nc\n");

            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, lines);
        }

        [Test]
        public void HoldsAnUnterminatedTailUntilFlushed()
        {
            var assembler = Make();
            var lines = Feed(assembler, "done\nOK> ");

            CollectionAssert.AreEqual(new[] { "done" }, lines);
            Assert.AreEqual(4, assembler.Pending);

            Assert.IsTrue(assembler.Flush(lines.Add));
            CollectionAssert.AreEqual(new[] { "done", "OK> " }, lines);
            Assert.IsFalse(assembler.Flush(lines.Add));
        }

        [Test]
        public void EmptyLinesSurvive()
        {
            var lines = Feed(Make(), "a\n\n\r\nb\n");

            CollectionAssert.AreEqual(new[] { "a", "", "", "b" }, lines);
        }

        [Test]
        public void CarriageReturnOnlyFirmware()
        {
            var lines = Feed(Make(splitOnCr: true), "a\rb\r\nc\r");

            // The LF of the CRLF pair is consumed, not treated as a second break.
            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, lines);
        }

        [Test]
        public void DecodesMultiByteCharactersSplitAcrossChunks()
        {
            var assembler = Make();
            var lines = new List<string>();
            byte[] encoded = Encoding.UTF8.GetBytes("café\n");

            assembler.Append(new System.ReadOnlySpan<byte>(encoded, 0, 4), lines.Add);
            assembler.Append(new System.ReadOnlySpan<byte>(encoded, 4, encoded.Length - 4), lines.Add);

            CollectionAssert.AreEqual(new[] { "café" }, lines);
        }

        [Test]
        public void OverlongLineIsReportedAndDiscarded()
        {
            var assembler = Make(max: 8);
            int reported = 0;
            assembler.LineOverflowed += _ => reported++;

            var lines = Feed(assembler, "0123456789abcdef", "still the same line\n", "short\n");

            Assert.AreEqual(1, reported, "one overflow per abandoned line");
            CollectionAssert.AreEqual(new[] { "short" }, lines);
        }

        [Test]
        public void ResetDropsThePartialLine()
        {
            var assembler = Make();
            var lines = Feed(assembler, "stale bytes");

            assembler.Reset();
            Assert.AreEqual(0, assembler.Pending);

            assembler.Append(Encoding.UTF8.GetBytes("fresh\n"), lines.Add);
            CollectionAssert.AreEqual(new[] { "fresh" }, lines);
        }
    }
}
