"""The BLE side of the bridge: a supervised, self-reconnecting NUS link."""

from __future__ import annotations

import asyncio
import logging
from collections.abc import Sequence

from bleak import BleakClient, BleakGATTCharacteristic, BleakScanner
from bleak.backends.device import BLEDevice
from bleak.backends.scanner import AdvertisementData
from bleak.exc import BleakError

from .config import MIN_WRITE_CHUNK, BleConfig
from .link import (
    BusyError,
    ConnectFailedError,
    DeviceInfo,
    LinkState,
    NotConnectedError,
    RxCallback,
    ScanFailedError,
    StateCallback,
    WriteFailedError,
)

log = logging.getLogger(__name__)


def _describe(exc: Exception) -> str:
    """Render a bleak error as a sentence.

    Some bleak exceptions carry ``(message, reason_enum)`` args, whose default
    ``str()`` is an unreadable tuple repr. The leading message is the useful part.
    """
    if exc.args and isinstance(exc.args[0], str):
        return exc.args[0]
    return str(exc) or type(exc).__name__


def _matches_name(candidate: str | None, wanted: str, mode: str) -> bool:
    if candidate is None:
        return False
    if mode == "exact":
        return candidate == wanted
    if mode == "prefix":
        return candidate.startswith(wanted)
    return wanted in candidate


class BleUartLink:
    """Keeps a BLE UART connection alive and pumps bytes in both directions.

    A single supervisor task owns the whole connection lifecycle: resolving the
    target, connecting, subscribing, and reconnecting with exponential backoff.
    Public methods only ever nudge that task, which keeps the state machine in
    one place.
    """

    def __init__(
        self,
        cfg: BleConfig,
        on_rx: RxCallback,
        on_state: StateCallback,
    ) -> None:
        self._cfg = cfg
        self._on_rx = on_rx
        self._on_state = on_state

        self._address = cfg.address
        self._name = cfg.name

        self._state = LinkState.DISCONNECTED
        self._device: DeviceInfo | None = None
        self._max_write: int | None = None

        self._client: BleakClient | None = None
        self._rx_char: BleakGATTCharacteristic | None = None

        self._supervisor: asyncio.Task[None] | None = None
        self._wake = asyncio.Event()
        self._lost = asyncio.Event()
        self._write_lock = asyncio.Lock()
        self._scan_lock = asyncio.Lock()

        self._want_connected = False
        self._retry_now = False
        self._stopping = False

    # ---- observable state -------------------------------------------------

    @property
    def state(self) -> LinkState:
        return self._state

    @property
    def device(self) -> DeviceInfo | None:
        return self._device

    @property
    def max_write(self) -> int | None:
        return self._max_write

    @property
    def target(self) -> dict[str, str | None]:
        return {"address": self._address, "name": self._name}

    def _set_state(
        self,
        state: LinkState,
        device: DeviceInfo | None = None,
        error: str | None = None,
    ) -> None:
        self._state = state
        self._device = device
        if state is not LinkState.CONNECTED:
            self._max_write = None
        try:
            self._on_state(state, device, error)
        except Exception:  # a broken observer must not break the link
            log.exception("state callback raised")

    # ---- lifecycle --------------------------------------------------------

    async def start(self) -> None:
        if self._supervisor is not None:
            raise RuntimeError("link already started")
        self._want_connected = self._cfg.auto_connect
        self._supervisor = asyncio.create_task(self._supervise(), name="ble-supervisor")

    async def stop(self) -> None:
        self._stopping = True
        self._want_connected = False
        self._wake.set()

        if self._supervisor is not None:
            self._supervisor.cancel()
            try:
                await self._supervisor
            except asyncio.CancelledError:
                pass
            self._supervisor = None

        await self._close_client()
        self._set_state(LinkState.DISCONNECTED)

    # ---- client-driven commands -------------------------------------------

    async def request_connect(
        self, address: str | None = None, name: str | None = None
    ) -> None:
        """Point the link at a device (or re-target it) and start connecting."""
        if self._stopping:
            raise ConnectFailedError("bridge is shutting down")
        if address is not None or name is not None:
            self._address, self._name = address, name
        if self._address is None and self._name is None:
            raise ConnectFailedError(
                "no device target: supply 'address' or 'name', or configure one"
            )
        self._want_connected = True
        self._retry_now = True
        self._lost.set()  # drop any current connection so the new target takes effect
        self._wake.set()

    async def request_disconnect(self) -> None:
        self._want_connected = False
        self._lost.set()
        self._wake.set()

    async def scan(self, timeout: float | None = None) -> Sequence[DeviceInfo]:
        """Discover nearby devices.

        Shares a lock with the supervisor's own scanning, because the platform
        adapter only supports one discovery session at a time.
        """
        if self._scan_lock.locked():
            raise BusyError("a scan is already in progress")
        async with self._scan_lock:
            try:
                found = await BleakScanner.discover(
                    timeout=timeout or self._cfg.scan_timeout, return_adv=True
                )
            except BleakError as exc:
                raise ScanFailedError(_describe(exc)) from exc

            devices = [
                DeviceInfo(
                    address=device.address,
                    name=adv.local_name or device.name,
                    rssi=adv.rssi,
                )
                for device, adv in found.values()
            ]
            # Strongest signal first — usually the device on the user's desk.
            devices.sort(key=lambda d: (d.rssi is None, -(d.rssi or 0)))
            return devices

    async def write(self, data: bytes) -> None:
        """Send ``data`` to the device, split to fit the negotiated MTU.

        Serialised so concurrent WebSocket clients cannot interleave chunks of
        different payloads.
        """
        if not data:
            return
        async with self._write_lock:
            client, char = self._client, self._rx_char
            if client is None or char is None or self._state is not LinkState.CONNECTED:
                raise NotConnectedError("no device connected")

            chunk = self._max_write or MIN_WRITE_CHUNK
            response = self._cfg.write_with_response
            try:
                for start in range(0, len(data), chunk):
                    await client.write_gatt_char(char, data[start : start + chunk], response=response)
            except BleakError as exc:
                raise WriteFailedError(_describe(exc)) from exc
            except (OSError, asyncio.InvalidStateError) as exc:
                raise WriteFailedError(f"{type(exc).__name__}: {exc}") from exc

    # ---- supervisor -------------------------------------------------------

    async def _supervise(self) -> None:
        delay = self._cfg.reconnect_initial_delay
        while True:
            if not self._want_connected:
                self._wake.clear()
                await self._wake.wait()
                continue

            self._wake.clear()
            self._lost.clear()

            try:
                device = await self._resolve()
                await self._open(device)
            except asyncio.CancelledError:
                raise
            except Exception as exc:
                message = str(exc) or type(exc).__name__
                log.warning("connection attempt failed: %s", message)
                await self._close_client()
                self._set_state(LinkState.DISCONNECTED, None, message)
            else:
                delay = self._cfg.reconnect_initial_delay
                await self._wait_until_lost()
                await self._close_client()
                if self._state is not LinkState.DISCONNECTED:
                    # Only an unsolicited drop is an error; a client asking to
                    # disconnect or re-target is not.
                    expected = not self._want_connected or self._retry_now
                    self._set_state(
                        LinkState.DISCONNECTED, None, None if expected else "device disconnected"
                    )

            if not self._want_connected:
                continue
            if self._retry_now:
                self._retry_now = False
                continue
            if not self._cfg.reconnect:
                self._want_connected = False
                continue

            log.info("retrying in %.1fs", delay)
            await self._sleep_or_wake(delay)
            delay = min(delay * 2, self._cfg.reconnect_max_delay)

    async def _wait_until_lost(self) -> None:
        """Block until the device drops or a client changes what it wants."""
        waiters = [
            asyncio.create_task(self._lost.wait()),
            asyncio.create_task(self._wake.wait()),
        ]
        try:
            await asyncio.wait(waiters, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for task in waiters:
                task.cancel()
            await asyncio.gather(*waiters, return_exceptions=True)

    async def _sleep_or_wake(self, delay: float) -> None:
        try:
            await asyncio.wait_for(self._wake.wait(), timeout=delay)
        except TimeoutError:
            pass

    async def _resolve(self) -> BLEDevice:
        """Find the configured device, scanning only until it appears."""
        self._set_state(LinkState.SCANNING)
        timeout = self._cfg.scan_timeout
        address, name = self._address, self._name

        async with self._scan_lock:
            try:
                if address is not None:
                    device = await BleakScanner.find_device_by_address(address, timeout=timeout)
                    described = f"address {address}"
                else:
                    assert name is not None  # guaranteed by request_connect/config validation
                    mode = self._cfg.name_match

                    def _filter(_dev: BLEDevice, adv: AdvertisementData) -> bool:
                        return _matches_name(adv.local_name, name, mode)

                    device = await BleakScanner.find_device_by_filter(_filter, timeout=timeout)
                    described = f"name {name!r} ({mode} match)"
            except BleakError as exc:
                raise ScanFailedError(f"scan failed: {_describe(exc)}") from exc

        if device is None:
            raise ConnectFailedError(f"no device found with {described} within {timeout:g}s")
        return device

    async def _open(self, device: BLEDevice) -> None:
        info = DeviceInfo(address=device.address, name=device.name)
        self._set_state(LinkState.CONNECTING, info)
        log.info("connecting to %s (%s)", info.name or "<unnamed>", info.address)

        client = BleakClient(
            device,
            disconnected_callback=self._on_disconnected,
            # No `services=[...]` filter: on Windows it makes bleak use the
            # targeted GetGattServicesForUuid discovery path, which fails
            # against some peripherals (CircuitPython ESP32-S3 NUS included)
            # with WinError -2147024874 ("the device does not recognize the
            # command") on nearly every attempt, while unfiltered discovery
            # connects reliably (bench-measured 6/6 vs ~1/15, 2026-08-23).
            # Full discovery on a single-service peripheral costs little.
            timeout=self._cfg.connect_timeout,
            # Belt-and-braces against Windows' stale GATT cache; ignored on
            # non-Windows backends.
            winrt={"use_cached_services": False},
        )
        # Published before connecting so a shutdown mid-handshake can still tear
        # it down. write() gates on state, not on this, so it stays unreachable.
        self._client = client
        try:
            await asyncio.wait_for(client.connect(), timeout=self._cfg.connect_timeout)
        except TimeoutError as exc:
            raise ConnectFailedError(
                f"timed out after {self._cfg.connect_timeout:g}s connecting to {device.address}"
            ) from exc
        except BleakError as exc:
            raise ConnectFailedError(
                f"could not connect to {device.address}: {_describe(exc)}"
            ) from exc

        try:
            self._rx_char = self._require_char(client, self._cfg.rx_char_uuid, "rx (write)")
            tx_char = self._require_char(client, self._cfg.tx_char_uuid, "tx (notify)")
            self._max_write = self._compute_max_write(client, self._rx_char)
            await client.start_notify(tx_char, self._on_notify)
        except Exception:
            await self._close_client()
            raise

        log.info("connected to %s, max write %d bytes", info.address, self._max_write)
        self._set_state(LinkState.CONNECTED, info)

    def _require_char(
        self, client: BleakClient, uuid: str, role: str
    ) -> BleakGATTCharacteristic:
        char = client.services.get_characteristic(uuid)
        if char is None:
            available = ", ".join(sorted({c.uuid for c in client.services.characteristics.values()}))
            raise ConnectFailedError(
                f"device has no {role} characteristic {uuid}. Available: {available or '<none>'}"
            )
        return char

    def _compute_max_write(
        self, client: BleakClient, rx_char: BleakGATTCharacteristic
    ) -> int:
        if self._cfg.write_chunk_size is not None:
            return self._cfg.write_chunk_size
        if self._cfg.write_with_response:
            try:
                # 3 bytes of ATT write-request header.
                return max(client.mtu_size - 3, MIN_WRITE_CHUNK)
            except (BleakError, NotImplementedError, AttributeError):
                return MIN_WRITE_CHUNK
        return max(rx_char.max_write_without_response_size, MIN_WRITE_CHUNK)

    async def _close_client(self) -> None:
        client, self._client, self._rx_char = self._client, None, None
        if client is None:
            return
        try:
            await client.disconnect()
        except (BleakError, OSError) as exc:
            log.debug("error while disconnecting (ignored): %s", exc)

    # ---- bleak callbacks --------------------------------------------------

    def _on_disconnected(self, _client: BleakClient) -> None:
        log.info("device disconnected")
        self._lost.set()

    def _on_notify(self, _char: BleakGATTCharacteristic, data: bytearray) -> None:
        try:
            self._on_rx(bytes(data))
        except Exception:  # never let a consumer error kill the notify handler
            log.exception("rx callback raised")
