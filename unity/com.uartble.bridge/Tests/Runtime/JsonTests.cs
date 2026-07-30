using NUnit.Framework;
using UartBle.Bridge.Internal;

namespace UartBle.Bridge.Tests
{
    public class JsonTests
    {
        [Test]
        public void ParsesTheHelloMessage()
        {
            var value = JsonValue.Parse(
                "{\"type\":\"hello\",\"protocol\":1,\"server\":\"uart-ble-websocket/0.1.0\"," +
                "\"framing\":\"binary\",\"target\":{\"address\":null,\"name\":\"MyDevice\"}," +
                "\"state\":\"disconnected\",\"device\":null,\"max_write\":null}");

            Assert.AreEqual("hello", value["type"].AsString());
            Assert.AreEqual(1, value["protocol"].AsInt());
            Assert.AreEqual("MyDevice", value["target"]["name"].AsString());
            Assert.IsTrue(value["target"]["address"].IsNull);
            Assert.IsTrue(value["device"].IsNull);
            Assert.IsNull(value["max_write"].AsIntOrNull());
        }

        [Test]
        public void MissingMembersReadAsNullRatherThanThrowing()
        {
            var value = JsonValue.Parse("{\"type\":\"pong\"}");

            Assert.IsTrue(value["nope"].IsNull);
            Assert.IsTrue(value["nope"]["deeper"].IsNull);
            Assert.IsNull(value["nope"].AsString());
            Assert.AreEqual(7, value["nope"].AsInt(7));
        }

        [Test]
        public void ParsesNegativeAndExponentialNumbers()
        {
            var value = JsonValue.Parse("{\"rssi\":-83,\"tiny\":1.5e-3,\"big\":2E3}");

            Assert.AreEqual(-83, value["rssi"].AsInt());
            Assert.AreEqual(0.0015d, value["tiny"].AsDouble(), 1e-9);
            Assert.AreEqual(2000, value["big"].AsInt());
        }

        [Test]
        public void ParsesArraysOfObjects()
        {
            var value = JsonValue.Parse(
                "{\"devices\":[{\"address\":\"AA\",\"rssi\":-47},{\"address\":\"BB\",\"name\":null}]}");

            Assert.AreEqual(2, value["devices"].Count);
            Assert.AreEqual("AA", value["devices"][0]["address"].AsString());
            Assert.AreEqual(-47, value["devices"][0]["rssi"].AsInt());
            Assert.IsTrue(value["devices"][1]["name"].IsNull);
            Assert.IsTrue(value["devices"][5].IsNull);
        }

        [Test]
        public void UnescapesStrings()
        {
            var value = JsonValue.Parse("{\"m\":\"a\\\"b\\\\c\\nd\\u00e9\\te\"}");

            Assert.AreEqual("a\"b\\c\nd\u00e9\te", value["m"].AsString());
        }

        [Test]
        public void NormalisesCorrelationIdsOfEitherType()
        {
            Assert.AreEqual("7", JsonValue.Parse("{\"id\":\"7\"}")["id"].AsIdKey());
            Assert.AreEqual("7", JsonValue.Parse("{\"id\":7}")["id"].AsIdKey());
            Assert.IsNull(JsonValue.Parse("{}")["id"].AsIdKey());
        }

        [Test]
        public void RejectsMalformedInput()
        {
            Assert.Throws<JsonParseException>(() => JsonValue.Parse("{\"a\":}"));
            Assert.Throws<JsonParseException>(() => JsonValue.Parse("{\"a\":1"));
            Assert.Throws<JsonParseException>(() => JsonValue.Parse("{} trailing"));
            Assert.Throws<JsonParseException>(() => JsonValue.Parse("{\"a\" 1}"));
            Assert.Throws<JsonParseException>(() => JsonValue.Parse(""));
        }

        [Test]
        public void WriterEscapesAndSkipsNulls()
        {
            string json = new JsonWriter()
                .Field("type", "connect")
                .Field("address", (string)null)
                .Field("name", "My \"Device\"\n")
                .Field("id", "3")
                .Close();

            Assert.AreEqual("{\"type\":\"connect\",\"name\":\"My \\\"Device\\\"\\n\",\"id\":\"3\"}", json);

            var round = JsonValue.Parse(json);
            Assert.AreEqual("My \"Device\"\n", round["name"].AsString());
            Assert.IsFalse(round.Has("address"));
        }
    }
}
