using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace UartBle.Bridge.Tests
{
    public class LengthPrefixFramerTests
    {
        static List<byte[]> Drain(LengthPrefixFramer framer)
        {
            var packets = new List<byte[]>();
            while (framer.TryRead(out var packet)) packets.Add(packet);
            return packets;
        }

        [Test]
        public void FrameWritesALittleEndianLength()
        {
            byte[] framed = LengthPrefixFramer.Frame(new byte[] { 0xDE, 0xAD, 0xBE });

            CollectionAssert.AreEqual(new byte[] { 0x03, 0x00, 0xDE, 0xAD, 0xBE }, framed);
        }

        [Test]
        public void RoundTripsThroughTheFramer()
        {
            var framer = new LengthPrefixFramer();
            framer.Append(LengthPrefixFramer.Frame(new byte[] { 1, 2, 3 }));

            var packets = Drain(framer);

            Assert.AreEqual(1, packets.Count);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, packets[0]);
            Assert.AreEqual(0, framer.Pending);
        }

        [Test]
        public void ReassemblesAPacketSplitAcrossNotifications()
        {
            var framer = new LengthPrefixFramer();
            byte[] framed = LengthPrefixFramer.Frame(new byte[] { 9, 8, 7, 6, 5 });

            // One byte at a time: nothing should surface until the last.
            for (int i = 0; i < framed.Length - 1; i++)
            {
                framer.Append(new ReadOnlySpan<byte>(framed, i, 1));
                Assert.IsFalse(framer.TryRead(out _), $"packet surfaced early at byte {i}");
            }
            framer.Append(new ReadOnlySpan<byte>(framed, framed.Length - 1, 1));

            Assert.IsTrue(framer.TryRead(out var packet));
            CollectionAssert.AreEqual(new byte[] { 9, 8, 7, 6, 5 }, packet);
        }

        [Test]
        public void SeveralPacketsInOneNotification()
        {
            var framer = new LengthPrefixFramer();
            var buffer = new List<byte>();
            buffer.AddRange(LengthPrefixFramer.Frame(new byte[] { 1 }));
            buffer.AddRange(LengthPrefixFramer.Frame(new byte[] { 2, 2 }));
            buffer.AddRange(LengthPrefixFramer.Frame(Array.Empty<byte>()));
            buffer.AddRange(LengthPrefixFramer.Frame(new byte[] { 3, 3, 3 }));

            framer.Append(buffer.ToArray());
            var packets = Drain(framer);

            Assert.AreEqual(4, packets.Count);
            CollectionAssert.AreEqual(new byte[] { 1 }, packets[0]);
            CollectionAssert.AreEqual(new byte[] { 2, 2 }, packets[1]);
            Assert.AreEqual(0, packets[2].Length);
            CollectionAssert.AreEqual(new byte[] { 3, 3, 3 }, packets[3]);
        }

        [Test]
        public void ATrailingPartialPacketStaysBuffered()
        {
            var framer = new LengthPrefixFramer();
            var buffer = new List<byte>();
            buffer.AddRange(LengthPrefixFramer.Frame(new byte[] { 1, 1 }));
            buffer.AddRange(new byte[] { 0x10, 0x00, 0xAA }); // header says 16, only 1 arrived

            framer.Append(buffer.ToArray());
            var packets = Drain(framer);

            Assert.AreEqual(1, packets.Count);
            Assert.AreEqual(3, framer.Pending);
        }

        [Test]
        public void AnImpossibleLengthDesynchronisesRatherThanAllocating()
        {
            var framer = new LengthPrefixFramer(maxPayload: 16);
            int reported = -1;
            framer.Desynchronised += size => reported = size;

            framer.Append(new byte[] { 0xFF, 0xFF, 1, 2, 3 });

            Assert.IsFalse(framer.TryRead(out _));
            Assert.AreEqual(0xFFFF, reported);
            Assert.AreEqual(0, framer.Pending, "the unusable buffer is dropped");
        }

        [Test]
        public void SurvivesManyPacketsWithoutUnboundedGrowth()
        {
            var framer = new LengthPrefixFramer();
            var payload = new byte[64];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)i;

            for (int round = 0; round < 500; round++)
            {
                framer.Append(LengthPrefixFramer.Frame(payload));
                Assert.IsTrue(framer.TryRead(out var packet));
                CollectionAssert.AreEqual(payload, packet);
                Assert.AreEqual(0, framer.Pending);
            }
        }

        [Test]
        public void RejectsAnOversizedPayload()
        {
            Assert.Throws<ArgumentOutOfRangeException>(
                () => LengthPrefixFramer.Frame(new byte[LengthPrefixFramer.AbsoluteMaxPayload + 1]));
            Assert.Throws<ArgumentOutOfRangeException>(() => new LengthPrefixFramer(maxPayload: 0));
        }
    }
}
