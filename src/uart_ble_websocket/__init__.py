"""Bridge a BLE UART device to a local WebSocket server."""

__version__ = "0.1.0"

#: Version of the WebSocket control protocol (see PROTOCOL.md). Bumped only on
#: breaking changes; clients should check it in the ``hello`` message.
PROTOCOL_VERSION = 1

__all__ = ["__version__", "PROTOCOL_VERSION"]
