# Changelog

All notable changes to this package are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the package uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.0] - 2026-07-30

First release. Implements bridge protocol version 1.

### Added

- `UartBridgeClient` — the whole control protocol as awaitable methods, with
  main-thread event delivery driven from the player loop.
- Line API: `SendLine`, `LineReceived`, `TryReadLine`, configurable encoding and
  terminator, and stream reassembly across BLE notifications.
- Binary API: `Send` / `DataReceived` over raw WebSocket binary frames,
  `SendChunkedAsync` with progress, and `LengthPrefixFramer` for message framing
  on top of the stream.
- Device scanning, connecting, disconnecting, status and ping.
- Automatic reconnection to the bridge with exponential backoff and jitter.
- Bearer-token authentication, as a header or a query parameter.
- `UartBridgeBehaviour` for inspector-driven setup.
- WebGL support through a `.jslib` wrapper around the browser's `WebSocket`.
