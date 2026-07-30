# Binary Transfer

Two things you need for real binary traffic over BLE UART, in one scene:
**framing** and **bulk sending**.

Add `BinaryTransferSample` to an empty GameObject, press Play, and use the
on-screen buttons. Draws with IMGUI, so it needs no UI packages or input
configuration.

## Framing

BLE UART is a stream. The peripheral's notifications are not your messages: a
packet can be split across three of them, and three packets can share one. The
sample feeds every received chunk into a `LengthPrefixFramer` and pulls complete
packets back out:

```csharp
_framer.Append(data);
while (_framer.TryRead(out byte[] packet)) Handle(packet);
```

The wire format is a little-endian `uint16` length followed by that many bytes.
Your firmware has to write the same shape — this is an agreement between the two
ends, not something the transport provides. If your device already uses COBS or
a length-and-CRC header, write the equivalent of that class instead.

`Desynchronised` fires when a header claims more bytes than `maxPayload` allows,
which means the stream is out of step. There is no way to find the next real
header, so the buffer is dropped.

Note the `DeviceStateChanged` handler calling `_framer.Reset()`. Without it, half
a packet from before a reconnect becomes the header of the first packet after.

## Bulk sending

```csharp
await _client.SendChunkedAsync(payload, chunkSize: 0,
    progress: new Progress<float>(p => _uploadProgress = p));
```

`chunkSize: 0` uses `MaxWrite`, the largest single BLE write the negotiated MTU
allows — the bridge reports it once the device is connected. The bridge splits
oversized payloads for you either way, so this is about bounding the socket's
send buffer and getting progress, not correctness.

Expect somewhere between 1 and 10 KiB/s. BLE UART is slow, and the connection
interval, not your code, is the limit.
