using NUnit.Framework;
using UartBle.Bridge.Internal;

namespace UartBle.Bridge.Tests
{
    public class ControlMessageTests
    {
        [Test]
        public void BuildsTheCommandsFromTheProtocolDocument()
        {
            Assert.AreEqual("{\"type\":\"ping\",\"id\":\"7\"}", ControlMessages.Ping("7"));
            Assert.AreEqual("{\"type\":\"status\",\"id\":\"2\"}", ControlMessages.Status("2"));
            Assert.AreEqual("{\"type\":\"disconnect\",\"id\":\"9\"}", ControlMessages.Disconnect("9"));
            Assert.AreEqual("{\"type\":\"scan\",\"timeout\":5,\"id\":\"2\"}", ControlMessages.Scan("2", 5f));
            Assert.AreEqual("{\"type\":\"scan\",\"id\":\"2\"}", ControlMessages.Scan("2", null));
            Assert.AreEqual(
                "{\"type\":\"connect\",\"address\":\"AA:BB:CC:DD:EE:FF\",\"id\":\"1\"}",
                ControlMessages.Connect("1", "AA:BB:CC:DD:EE:FF", null));
        }

        [Test]
        public void ConnectOmitsEmptyTargets()
        {
            // With neither field the bridge uses its own configured target, so an
            // empty inspector field must not become an empty-string address.
            Assert.AreEqual("{\"type\":\"connect\",\"id\":\"1\"}", ControlMessages.Connect("1", "", ""));
        }

        [Test]
        public void ReadsAConnectedStateEvent()
        {
            var change = ControlMessages.ParseStateChange(JsonValue.Parse(
                "{\"type\":\"state\",\"state\":\"connected\"," +
                "\"device\":{\"address\":\"AA:BB:CC:DD:EE:FF\",\"name\":\"MyDevice\"},\"max_write\":244}"));

            Assert.AreEqual(DeviceState.Connected, change.State);
            Assert.AreEqual("AA:BB:CC:DD:EE:FF", change.Device.Value.Address);
            Assert.AreEqual("MyDevice", change.Device.Value.Name);
            Assert.AreEqual(244, change.MaxWrite);
            Assert.IsFalse(change.IsFailure);
        }

        [Test]
        public void ReadsAFailedTransition()
        {
            var change = ControlMessages.ParseStateChange(JsonValue.Parse(
                "{\"type\":\"state\",\"state\":\"disconnected\",\"device\":null,\"max_write\":null," +
                "\"error\":\"no device found with name 'MyDevice' within 10s\"}"));

            Assert.AreEqual(DeviceState.Disconnected, change.State);
            Assert.IsNull(change.Device);
            Assert.IsNull(change.MaxWrite);
            Assert.IsTrue(change.IsFailure);
            StringAssert.Contains("no device found", change.Error);
        }

        [Test]
        public void UnknownStatesReadAsDisconnectedRatherThanThrowing()
        {
            var change = ControlMessages.ParseStateChange(
                JsonValue.Parse("{\"state\":\"reticulating\"}"));

            Assert.AreEqual(DeviceState.Disconnected, change.State);
        }

        [Test]
        public void ReadsScanResultsIncludingUnnamedDevices()
        {
            var devices = ControlMessages.ParseScanResult(JsonValue.Parse(
                "{\"type\":\"scan_result\",\"id\":2,\"devices\":[" +
                "{\"address\":\"AA:BB:CC:DD:EE:FF\",\"name\":\"MyDevice\",\"rssi\":-47}," +
                "{\"address\":\"11:22:33:44:55:66\",\"name\":null,\"rssi\":-83}]}"));

            Assert.AreEqual(2, devices.Length);
            Assert.AreEqual(-47, devices[0].Rssi);
            Assert.IsNull(devices[1].Name);
            Assert.AreEqual(-83, devices[1].Rssi);
        }

        [Test]
        public void ScanResultWithoutDevicesIsEmptyNotNull()
        {
            var devices = ControlMessages.ParseScanResult(JsonValue.Parse("{\"type\":\"scan_result\"}"));

            Assert.IsNotNull(devices);
            Assert.AreEqual(0, devices.Length);
        }

        [Test]
        public void ReadsHello()
        {
            var hello = ControlMessages.ParseHello(JsonValue.Parse(
                "{\"type\":\"hello\",\"protocol\":1,\"server\":\"uart-ble-websocket/0.1.0\"," +
                "\"framing\":\"binary\",\"target\":{\"address\":null,\"name\":\"MyDevice\"}," +
                "\"state\":\"disconnected\",\"device\":null,\"max_write\":null}"));

            Assert.AreEqual(1, hello.Protocol);
            Assert.AreEqual("uart-ble-websocket/0.1.0", hello.Server);
            Assert.IsNull(hello.TargetAddress);
            Assert.AreEqual("MyDevice", hello.TargetName);
        }
    }
}
