"""Transport-agnostic types for the device side of the bridge.

``BleUartLink`` in :mod:`uart_ble_websocket.ble` is the real implementation; the
:class:`UartLink` protocol exists so the WebSocket server can be exercised in
tests without BLE hardware.
"""

from __future__ import annotations

import enum
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from typing import Any, Protocol


class LinkState(enum.StrEnum):
    """Lifecycle of the device connection.

    The value is what goes on the wire in ``state`` messages.
    """

    DISCONNECTED = "disconnected"
    SCANNING = "scanning"
    CONNECTING = "connecting"
    CONNECTED = "connected"


@dataclass(frozen=True, slots=True)
class DeviceInfo:
    """A device we have seen or connected to."""

    address: str
    name: str | None = None
    rssi: int | None = None

    def to_json(self) -> dict[str, Any]:
        payload: dict[str, Any] = {"address": self.address, "name": self.name}
        if self.rssi is not None:
            payload["rssi"] = self.rssi
        return payload


class LinkError(Exception):
    """Base class for device-side failures that are worth reporting to clients."""

    #: Machine-readable code sent to WebSocket clients in ``error`` messages.
    code = "link_error"


class NotConnectedError(LinkError):
    """Raised when an operation needs a live connection and there isn't one."""

    code = "not_connected"


class BusyError(LinkError):
    """Raised when an operation conflicts with one already in flight."""

    code = "busy"


class ConnectFailedError(LinkError):
    """Raised when a requested connection attempt did not succeed."""

    code = "connect_failed"


class ScanFailedError(LinkError):
    """Raised when scanning for devices failed outright."""

    code = "scan_failed"


class WriteFailedError(LinkError):
    """Raised when a write to the device failed."""

    code = "write_failed"


#: Called with each payload received from the device. Invoked on the event loop
#: and MUST NOT block or await — implementations fan out to queues.
RxCallback = Callable[[bytes], None]

#: Called on every state transition with ``(state, device, error)``. ``device``
#: is set once known; ``error`` is set only when the transition was caused by a
#: failure. Same non-blocking contract as :data:`RxCallback`.
StateCallback = Callable[[LinkState, DeviceInfo | None, str | None], None]


class UartLink(Protocol):
    """The surface the WebSocket server depends on."""

    @property
    def state(self) -> LinkState: ...

    @property
    def device(self) -> DeviceInfo | None: ...

    @property
    def max_write(self) -> int | None:
        """Largest payload accepted by a single device write, if known."""
        ...

    async def start(self) -> None: ...

    async def stop(self) -> None: ...

    async def scan(self, timeout: float | None = None) -> Sequence[DeviceInfo]: ...

    async def request_connect(
        self, address: str | None = None, name: str | None = None
    ) -> None: ...

    async def request_disconnect(self) -> None: ...

    async def write(self, data: bytes) -> None: ...
