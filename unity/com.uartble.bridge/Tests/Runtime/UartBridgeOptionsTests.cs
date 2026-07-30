using System;
using NUnit.Framework;

namespace UartBle.Bridge.Tests
{
    public class UartBridgeOptionsTests
    {
        [Test]
        public void NoTokenMeansNoHeaderAndNoQuery()
        {
            var options = new UartBridgeOptions { Url = "ws://127.0.0.1:8765" };

            Assert.AreEqual("ws://127.0.0.1:8765/", options.BuildUri(true).AbsoluteUri);
            Assert.IsNull(options.BuildAuthorizationHeader(true));
        }

        [Test]
        public void AutoPrefersTheHeaderWhereHeadersWork()
        {
            var options = new UartBridgeOptions { Url = "ws://host:8765", Token = "s3cret" };

            Assert.AreEqual("Bearer s3cret", options.BuildAuthorizationHeader(true));
            StringAssert.DoesNotContain("token=", options.BuildUri(true).AbsoluteUri);
        }

        [Test]
        public void AutoFallsBackToTheQueryWhereHeadersDoNot()
        {
            // The WebGL case: browsers cannot set handshake headers.
            var options = new UartBridgeOptions { Url = "ws://host:8765", Token = "s3cret" };

            Assert.IsNull(options.BuildAuthorizationHeader(false));
            StringAssert.Contains("token=s3cret", options.BuildUri(false).AbsoluteUri);
        }

        [Test]
        public void QueryPlacementIsHonouredEvenWhereHeadersWork()
        {
            var options = new UartBridgeOptions
            {
                Url = "ws://host:8765",
                Token = "s3cret",
                TokenPlacement = TokenPlacement.Query,
            };

            Assert.IsNull(options.BuildAuthorizationHeader(true));
            StringAssert.Contains("token=s3cret", options.BuildUri(true).AbsoluteUri);
        }

        [Test]
        public void TheTokenIsEscapedAndAppendedToAnExistingQuery()
        {
            var options = new UartBridgeOptions
            {
                Url = "ws://host:8765/?room=lab1",
                Token = "a&c",
                TokenPlacement = TokenPlacement.Query,
            };

            string uri = options.BuildUri(true).AbsoluteUri;

            StringAssert.Contains("room=lab1", uri);
            StringAssert.Contains("token=a%26c", uri);
        }

        [Test]
        public void ValidateRejectsNonWebSocketUrls()
        {
            Assert.Throws<ArgumentException>(() => new UartBridgeOptions { Url = "http://host:8765" }.Validate());
            Assert.Throws<ArgumentException>(() => new UartBridgeOptions { Url = "" }.Validate());
            Assert.DoesNotThrow(() => new UartBridgeOptions { Url = "wss://host/uart" }.Validate());
        }

        [Test]
        public void CloneIsDeepSoOneOptionsObjectCanSeedSeveralClients()
        {
            var original = new UartBridgeOptions();
            var copy = original.Clone();

            copy.Line.Terminator = LineTerminator.Lf;
            copy.Url = "ws://elsewhere:1234";

            Assert.AreEqual(LineTerminator.CrLf, original.Line.Terminator);
            Assert.AreEqual("ws://127.0.0.1:8765", original.Url);
        }

        [Test]
        public void TerminatorsMapToTheExpectedBytes()
        {
            Assert.AreEqual("\r\n", new LineOptions { Terminator = LineTerminator.CrLf }.ResolveTerminator());
            Assert.AreEqual("\n", new LineOptions { Terminator = LineTerminator.Lf }.ResolveTerminator());
            Assert.AreEqual("\r", new LineOptions { Terminator = LineTerminator.Cr }.ResolveTerminator());
            Assert.AreEqual("", new LineOptions { Terminator = LineTerminator.None }.ResolveTerminator());
        }

        [Test]
        public void Utf8EncodingNeverEmitsAByteOrderMark()
        {
            byte[] preamble = new LineOptions().ResolveEncoding().GetPreamble();

            Assert.AreEqual(0, preamble.Length, "a BOM would be the first thing the device saw");
        }
    }
}
