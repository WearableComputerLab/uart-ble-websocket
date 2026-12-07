"""Supervisor/state-machine tests for BleUartLink, with bleak stubbed out."""

from __future__ import annotations

import asyncio

import pytest
from bleak.exc import BleakError

from uart_ble_websocket import ble
from uart_ble_websocket.config import NUS_RX_CHAR_UUID, NUS_TX_CHAR_UUID, BleConfig
from uart_ble_websocket.link import (
    ConnectFailedError,
    LinkState,
    NotConnectedError,
    WriteFailedError,
)


class FakeDevice:
    def __init__(self, address="AA:BB:CC:DD:EE:FF", name="FakeUART"):
        self.address = address
        self.name = name


class FakeChar:
    def __init__(self, uuid, max_write=20):
        self.uuid = uuid
        self.max_write_without_response_size = max_write


class FakeServices:
    def __init__(self, uuids, max_write=20):
        self.characteristics = {i: FakeChar(u, max_write) for i, u in enumerate(uuids)}

    def get_characteristic(self, uuid):
        return next((c for c in self.characteristics.values() if c.uuid == uuid), None)


class FakeClient:
    """Stands in for BleakClient. Class attributes steer failure injection."""

    instances: list["FakeClient"] = []
    connect_error: Exception | None = None
    char_uuids: tuple[str, ...] = (NUS_RX_CHAR_UUID, NUS_TX_CHAR_UUID)
    max_write: int = 20
    mtu_size = 247

    def __init__(self, device, disconnected_callback=None, services=None, timeout=30, winrt=None):
        self.device = device
        self.services_filter = services
        self.winrt = winrt
        self.disconnected_callback = disconnected_callback
        self.connected = False
        self.writes: list[bytes] = []
        self.notify_cb = None
        self.services = FakeServices(type(self).char_uuids, type(self).max_write)
        FakeClient.instances.append(self)

    async def connect(self):
        if type(self).connect_error is not None:
            raise type(self).connect_error
        self.connected = True

    async def disconnect(self):
        self.connected = False

    async def start_notify(self, char, callback):
        self.notify_cb = callback

    async def write_gatt_char(self, char, data, response=None):
        self.writes.append(bytes(data))

    def drop(self):
        """Simulate the peripheral going away."""
        self.connected = False
        if self.disconnected_callback:
            self.disconnected_callback(self)


@pytest.fixture(autouse=True)
def stub_bleak(monkeypatch):
    FakeClient.instances = []
    FakeClient.connect_error = None
    FakeClient.char_uuids = (NUS_RX_CHAR_UUID, NUS_TX_CHAR_UUID)
    FakeClient.max_write = 20

    found = {"device": FakeDevice()}

    async def fake_find_by_address(address, timeout=10.0, **kwargs):
        return found["device"]

    async def fake_find_by_filter(filterfunc, timeout=10.0, **kwargs):
        return found["device"]

    monkeypatch.setattr(ble.BleakScanner, "find_device_by_address", fake_find_by_address)
    monkeypatch.setattr(ble.BleakScanner, "find_device_by_filter", fake_find_by_filter)
    monkeypatch.setattr(ble, "BleakClient", FakeClient)
    return found


def make_link(**overrides):
    settings = dict(
        address="AA:BB:CC:DD:EE:FF",
        auto_connect=True,
        scan_timeout=1.0,
        connect_timeout=1.0,
        reconnect_initial_delay=0.05,
        reconnect_max_delay=0.1,
    )
    settings.update(overrides)
    cfg = BleConfig(**settings)
    received: list[bytes] = []
    transitions: list[tuple[LinkState, str | None]] = []
    link = ble.BleUartLink(
        cfg,
        on_rx=received.append,
        on_state=lambda state, _device, error: transitions.append((state, error)),
    )
    return link, received, transitions


async def wait_until(predicate, timeout=3.0):
    """Poll until ``predicate()`` is true, or fail the test."""
    try:
        async with asyncio.timeout(timeout):
            while not predicate():
                await asyncio.sleep(0.01)
    except TimeoutError:
        raise AssertionError(f"condition not met within {timeout}s") from None


async def wait_for_state(link, state, timeout=3.0):
    await wait_until(lambda: link.state is state, timeout)


async def wait_for_error(transitions, substring, timeout=3.0):
    await wait_until(
        lambda: any(substring in (error or "") for _s, error in transitions), timeout
    )


async def test_auto_connect_reaches_connected():
    link, _rx, transitions = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        assert link.device.address == "AA:BB:CC:DD:EE:FF"
        assert link.max_write == 20
        assert [s for s, _ in transitions] == [
            LinkState.SCANNING,
            LinkState.CONNECTING,
            LinkState.CONNECTED,
        ]
    finally:
        await link.stop()


async def test_client_skips_service_filter_and_gatt_cache():
    # Both settings fix Windows connects to CircuitPython ESP32-S3 peripherals
    # (see the comment in BleUartLink): a services filter and a stale GATT
    # cache each make discovery fail with WinError -2147024874.
    link, _rx, _transitions = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        client = FakeClient.instances[-1]
        assert client.services_filter is None
        assert client.winrt == {"use_cached_services": False}
    finally:
        await link.stop()


async def test_notifications_reach_the_rx_callback():
    link, received, _t = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        FakeClient.instances[-1].notify_cb(None, bytearray(b"hi"))
        assert received == [b"hi"]
    finally:
        await link.stop()


async def test_writes_are_split_to_the_characteristic_limit():
    link, _rx, _t = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        await link.write(bytes(range(45)))
        assert FakeClient.instances[-1].writes == [
            bytes(range(0, 20)),
            bytes(range(20, 40)),
            bytes(range(40, 45)),
        ]
    finally:
        await link.stop()


async def test_configured_chunk_size_wins():
    link, _rx, _t = make_link(write_chunk_size=8)
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        await link.write(b"0123456789")
        assert FakeClient.instances[-1].writes == [b"01234567", b"89"]
    finally:
        await link.stop()


async def test_write_with_response_derives_size_from_mtu():
    link, _rx, _t = make_link(write_with_response=True)
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        assert link.max_write == 247 - 3
    finally:
        await link.stop()


async def test_empty_write_is_a_no_op():
    link, _rx, _t = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        await link.write(b"")
        assert FakeClient.instances[-1].writes == []
    finally:
        await link.stop()


async def test_write_while_disconnected_raises():
    link, _rx, _t = make_link(auto_connect=False)
    await link.start()
    try:
        with pytest.raises(NotConnectedError):
            await link.write(b"nope")
    finally:
        await link.stop()


async def test_write_failure_is_wrapped():
    link, _rx, _t = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)

        async def boom(*_a, **_kw):
            raise BleakError("gatt says no")

        FakeClient.instances[-1].write_gatt_char = boom
        with pytest.raises(WriteFailedError, match="gatt says no"):
            await link.write(b"x")
    finally:
        await link.stop()


async def test_reconnects_after_the_device_drops():
    link, _rx, _t = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        first = FakeClient.instances[-1]

        first.drop()
        await wait_for_state(link, LinkState.DISCONNECTED)
        await wait_for_state(link, LinkState.CONNECTED)

        assert FakeClient.instances[-1] is not first
    finally:
        await link.stop()


async def test_reconnect_can_be_disabled():
    link, _rx, transitions = make_link(reconnect=False)
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        FakeClient.instances[-1].drop()
        await wait_for_state(link, LinkState.DISCONNECTED)

        await asyncio.sleep(0.3)
        assert link.state is LinkState.DISCONNECTED
        assert len(FakeClient.instances) == 1
    finally:
        await link.stop()


async def test_connect_failure_retries_with_backoff():
    FakeClient.connect_error = BleakError("device unreachable")
    link, _rx, transitions = make_link()
    await link.start()
    try:
        await asyncio.sleep(0.25)
        assert link.state is not LinkState.CONNECTED
        assert len(FakeClient.instances) > 1  # it kept trying
        assert any("device unreachable" in (e or "") for _s, e in transitions)

        FakeClient.connect_error = None
        await wait_for_state(link, LinkState.CONNECTED)
    finally:
        await link.stop()


async def test_missing_characteristic_is_reported_clearly():
    FakeClient.char_uuids = (NUS_RX_CHAR_UUID,)  # no TX characteristic
    link, _rx, transitions = make_link(reconnect=False)
    await link.start()
    try:
        await wait_for_error(transitions, "tx (notify)")
        assert link.state is LinkState.DISCONNECTED
    finally:
        await link.stop()


async def test_device_not_found_is_reported(stub_bleak):
    stub_bleak["device"] = None
    link, _rx, transitions = make_link(reconnect=False)
    await link.start()
    try:
        await wait_for_error(transitions, "no device found")
        assert link.state is LinkState.DISCONNECTED
    finally:
        await link.stop()


async def test_request_disconnect_stops_reconnecting():
    link, _rx, _t = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        await link.request_disconnect()
        await wait_for_state(link, LinkState.DISCONNECTED)

        await asyncio.sleep(0.3)
        assert link.state is LinkState.DISCONNECTED
    finally:
        await link.stop()


async def test_request_connect_retargets_a_live_link():
    link, _rx, _t = make_link()
    await link.start()
    try:
        await wait_for_state(link, LinkState.CONNECTED)
        first = FakeClient.instances[-1]

        await link.request_connect(name="OtherDevice")
        # Wait for a *second* client, not just for CONNECTED, which is still
        # true for the old connection at this point.
        await wait_until(lambda: len(FakeClient.instances) > 1)
        await wait_for_state(link, LinkState.CONNECTED)

        assert link.target == {"address": None, "name": "OtherDevice"}
        assert FakeClient.instances[-1] is not first
        assert not first.connected
    finally:
        await link.stop()


async def test_connect_without_any_target_is_rejected():
    link, _rx, _t = make_link(address=None, auto_connect=False)
    await link.start()
    try:
        with pytest.raises(ConnectFailedError, match="no device target"):
            await link.request_connect()
    finally:
        await link.stop()


async def test_idle_link_connects_on_request():
    link, _rx, _t = make_link(address=None, auto_connect=False)
    await link.start()
    try:
        await asyncio.sleep(0.1)
        assert link.state is LinkState.DISCONNECTED
        assert FakeClient.instances == []

        await link.request_connect(address="11:22:33:44:55:66")
        await wait_for_state(link, LinkState.CONNECTED)
    finally:
        await link.stop()


async def test_stop_disconnects_the_client():
    link, _rx, _t = make_link()
    await link.start()
    await wait_for_state(link, LinkState.CONNECTED)
    client = FakeClient.instances[-1]

    await link.stop()
    assert not client.connected
    assert link.state is LinkState.DISCONNECTED


async def test_starting_twice_is_an_error():
    link, _rx, _t = make_link(auto_connect=False)
    await link.start()
    try:
        with pytest.raises(RuntimeError, match="already started"):
            await link.start()
    finally:
        await link.stop()
