"""An in-memory UartLink so the server can be tested without BLE hardware."""

from __future__ import annotations

import asyncio
from collections.abc import Sequence

from uart_ble_websocket.link import (
    ConnectFailedError,
    DeviceInfo,
    LinkState,
    NotConnectedError,
    RxCallback,
    StateCallback,
)


class FakeLink:
    """Records writes, replays canned scan results, and lets tests push RX data."""

    def __init__(
        self,
        on_rx: RxCallback,
        on_state: StateCallback,
        *,
        state: LinkState = LinkState.CONNECTED,
        scan_devices: Sequence[DeviceInfo] = (),
    ) -> None:
        self._on_rx = on_rx
        self._on_state = on_state
        self._state = state
        self._device = (
            DeviceInfo("AA:BB:CC:DD:EE:FF", "FakeUART")
            if state is LinkState.CONNECTED
            else None
        )
        self._scan_devices = list(scan_devices)

        self.writes: list[bytes] = []
        self.connect_requests: list[tuple[str | None, str | None]] = []
        self.disconnect_count = 0
        self.started = False
        self.stopped = False
        self.scan_calls: list[float | None] = []
        self.write_error: Exception | None = None
        self.scan_delay = 0.0

    # ---- UartLink surface -------------------------------------------------

    @property
    def state(self) -> LinkState:
        return self._state

    @property
    def device(self) -> DeviceInfo | None:
        return self._device

    @property
    def max_write(self) -> int | None:
        return 244 if self._state is LinkState.CONNECTED else None

    @property
    def target(self) -> dict[str, str | None]:
        return {"address": None, "name": None}

    async def start(self) -> None:
        self.started = True

    async def stop(self) -> None:
        self.stopped = True

    async def scan(self, timeout: float | None = None) -> Sequence[DeviceInfo]:
        self.scan_calls.append(timeout)
        if self.scan_delay:
            await asyncio.sleep(self.scan_delay)
        return list(self._scan_devices)

    async def request_connect(
        self, address: str | None = None, name: str | None = None
    ) -> None:
        if address is None and name is None:
            raise ConnectFailedError("no device target")
        self.connect_requests.append((address, name))

    async def request_disconnect(self) -> None:
        self.disconnect_count += 1
        self.set_state(LinkState.DISCONNECTED, None)

    async def write(self, data: bytes) -> None:
        if self.write_error is not None:
            raise self.write_error
        if self._state is not LinkState.CONNECTED:
            raise NotConnectedError("no device connected")
        self.writes.append(data)

    # ---- test helpers -----------------------------------------------------

    def push_rx(self, data: bytes) -> None:
        """Simulate a notification arriving from the device."""
        self._on_rx(data)

    def set_state(
        self,
        state: LinkState,
        device: DeviceInfo | None = None,
        error: str | None = None,
    ) -> None:
        self._state = state
        self._device = device
        self._on_state(state, device, error)
