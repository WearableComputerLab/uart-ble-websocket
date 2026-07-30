using System;

namespace UartBle.Bridge.Internal
{
    /// <summary>
    /// Builds the client half of the JSON control protocol and reads the pieces of
    /// the server half that are shared between messages. See PROTOCOL.md.
    /// </summary>
    internal static class ControlMessages
    {
        public static string Ping(string id) =>
            new JsonWriter().Field("type", "ping").Field("id", id).Close();

        public static string Status(string id) =>
            new JsonWriter().Field("type", "status").Field("id", id).Close();

        public static string Scan(string id, float? timeoutSeconds) =>
            new JsonWriter()
                .Field("type", "scan")
                .Field("timeout", timeoutSeconds)
                .Field("id", id)
                .Close();

        public static string Connect(string id, string address, string name) =>
            new JsonWriter()
                .Field("type", "connect")
                .Field("address", string.IsNullOrEmpty(address) ? null : address)
                .Field("name", string.IsNullOrEmpty(name) ? null : name)
                .Field("id", id)
                .Close();

        public static string Disconnect(string id) =>
            new JsonWriter().Field("type", "disconnect").Field("id", id).Close();

        public static DeviceState ParseState(string value)
        {
            switch (value)
            {
                case "scanning": return DeviceState.Scanning;
                case "connecting": return DeviceState.Connecting;
                case "connected": return DeviceState.Connected;
                default: return DeviceState.Disconnected;
            }
        }

        /// <summary>Reads a device object, which the protocol allows to be null.</summary>
        public static DeviceInfo? ParseDevice(JsonValue value)
        {
            if (value == null || !value.IsObject) return null;
            string address = value["address"].AsString();
            if (address == null) return null;
            return new DeviceInfo
            {
                Address = address,
                Name = value["name"].AsString(),
                Rssi = value["rssi"].AsIntOrNull(),
            };
        }

        public static DeviceStateChange ParseStateChange(JsonValue message)
        {
            return new DeviceStateChange(
                ParseState(message["state"].AsString()),
                ParseDevice(message["device"]),
                message["max_write"].AsIntOrNull(),
                message["error"].AsString());
        }

        public static DeviceInfo[] ParseScanResult(JsonValue message)
        {
            var devices = message["devices"];
            if (!devices.IsArray) return Array.Empty<DeviceInfo>();

            var result = new DeviceInfo[devices.Count];
            int written = 0;
            for (int i = 0; i < devices.Count; i++)
            {
                var device = ParseDevice(devices[i]);
                if (device.HasValue) result[written++] = device.Value;
            }
            if (written == result.Length) return result;

            var trimmed = new DeviceInfo[written];
            Array.Copy(result, trimmed, written);
            return trimmed;
        }

        public static BridgeHello ParseHello(JsonValue message)
        {
            var target = message["target"];
            return new BridgeHello(
                message["protocol"].AsInt(-1),
                message["server"].AsString(),
                target["address"].AsString(),
                target["name"].AsString());
        }
    }
}
