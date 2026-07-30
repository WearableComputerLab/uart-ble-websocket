from __future__ import annotations

import asyncio
import base64
import json
from dataclasses import replace

import pytest
from websockets.exceptions import InvalidStatus

from uart_ble_websocket.link import DeviceInfo, LinkState, WriteFailedError

from .conftest import expect_type, recv_json


async def test_hello_is_sent_on_connect(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        hello = await recv_json(ws)
        assert hello["type"] == "hello"
        assert hello["framing"] == "binary"
        assert hello["state"] == "connected"
        assert hello["max_write"] == 244


async def test_binary_frame_reaches_the_device_verbatim(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        await recv_json(ws)  # hello
        payload = bytes(range(256))
        await ws.send(payload)
        await asyncio.sleep(0.05)
        assert harness.link.writes == [payload]


async def test_device_output_is_broadcast_to_every_client(bridge):
    harness = await bridge()
    async with harness.client() as a, harness.client() as b:
        await recv_json(a)
        await recv_json(b)
        harness.link.push_rx(b"\xde\xad\xbe\xef")
        assert await a.recv() == b"\xde\xad\xbe\xef"
        assert await b.recv() == b"\xde\xad\xbe\xef"


async def test_ordering_is_preserved_across_many_frames(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        await recv_json(ws)
        for i in range(50):
            await ws.send(bytes([i]))
        await asyncio.sleep(0.1)
        assert harness.link.writes == [bytes([i]) for i in range(50)]


async def test_write_failure_is_reported_without_dropping_the_client(bridge):
    harness = await bridge()
    harness.link.write_error = WriteFailedError("device went away")
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(b"data")
        error = await expect_type(ws, "error")
        assert error["code"] == "write_failed"
        assert "device went away" in error["message"]

        harness.link.write_error = None
        await ws.send(b"again")
        await asyncio.sleep(0.05)
        assert harness.link.writes == [b"again"]


async def test_ping_pong_correlates_by_id(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(json.dumps({"type": "ping", "id": "abc"}))
        assert await recv_json(ws) == {"type": "pong", "id": "abc"}


async def test_status_reports_the_current_link_state(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(json.dumps({"type": "status", "id": 1}))
        status = await expect_type(ws, "state")
        assert status["state"] == "connected"
        assert status["device"]["name"] == "FakeUART"
        assert status["id"] == 1


async def test_scan_returns_devices(bridge):
    devices = [DeviceInfo("AA:BB", "One", -40), DeviceInfo("CC:DD", None, -80)]
    harness = await bridge(scan_devices=devices)
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(json.dumps({"type": "scan", "timeout": 2.5, "id": 9}))
        result = await expect_type(ws, "scan_result")
        assert result["id"] == 9
        assert [d["address"] for d in result["devices"]] == ["AA:BB", "CC:DD"]
        assert result["devices"][1]["name"] is None
        assert harness.link.scan_calls == [2.5]


async def test_connect_command_forwards_the_target(bridge):
    harness = await bridge(state=LinkState.DISCONNECTED)
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(json.dumps({"type": "connect", "address": "AA:BB", "id": 2}))
        assert await recv_json(ws) == {"type": "ok", "id": 2}
        assert harness.link.connect_requests == [("AA:BB", None)]


async def test_connect_without_a_target_reports_the_link_error(bridge):
    harness = await bridge(state=LinkState.DISCONNECTED)
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(json.dumps({"type": "connect", "id": 3}))
        error = await expect_type(ws, "error")
        assert error["code"] == "connect_failed"
        assert error["id"] == 3


async def test_disconnect_broadcasts_a_state_change(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(json.dumps({"type": "disconnect", "id": 4}))
        state = await expect_type(ws, "state")
        assert state["state"] == "disconnected"
        assert harness.link.disconnect_count == 1


async def test_write_command_accepts_base64(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        await recv_json(ws)
        data = base64.b64encode(b"via json").decode()
        await ws.send(json.dumps({"type": "write", "data": data, "id": 5}))
        ack = await expect_type(ws, "ok")
        assert ack == {"type": "ok", "bytes": 8, "id": 5}
        assert harness.link.writes == [b"via json"]


async def test_writing_while_disconnected_reports_not_connected(bridge):
    harness = await bridge(state=LinkState.DISCONNECTED)
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(b"nowhere to go")
        error = await expect_type(ws, "error")
        assert error["code"] == "not_connected"


async def test_malformed_control_message_keeps_the_session_alive(bridge):
    harness = await bridge()
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send("{not json")
        error = await expect_type(ws, "error")
        assert error["code"] == "bad_request"

        await ws.send(json.dumps({"type": "ping", "id": 1}))
        assert (await recv_json(ws))["type"] == "pong"


async def test_state_transitions_are_pushed_unsolicited(bridge):
    harness = await bridge(state=LinkState.DISCONNECTED)
    async with harness.client() as ws:
        await recv_json(ws)
        harness.link.set_state(LinkState.CONNECTED, DeviceInfo("11:22", "Later"))
        state = await expect_type(ws, "state")
        assert state["state"] == "connected"
        assert state["device"]["address"] == "11:22"


async def test_slow_command_does_not_block_the_data_path(bridge):
    """A long scan must not stall UART writes from the same client."""
    harness = await bridge()
    harness.link.scan_delay = 0.3
    async with harness.client() as ws:
        await recv_json(ws)
        await ws.send(json.dumps({"type": "scan", "id": 1}))
        await ws.send(b"urgent")
        await asyncio.sleep(0.1)
        assert harness.link.writes == [b"urgent"]  # arrived while the scan runs
        assert (await expect_type(ws, "scan_result"))["id"] == 1


# ---- auth and limits ------------------------------------------------------


async def test_token_required_when_configured(bridge, ws_config):
    harness = await bridge(ws=replace(ws_config, token="s3cret"))
    with pytest.raises(InvalidStatus) as caught:
        async with harness.client():
            pass
    assert caught.value.response.status_code == 401


async def test_token_accepted_in_authorization_header(bridge, ws_config):
    harness = await bridge(ws=replace(ws_config, token="s3cret"))
    async with harness.client(additional_headers={"Authorization": "Bearer s3cret"}) as ws:
        assert (await recv_json(ws))["type"] == "hello"


async def test_token_accepted_as_query_parameter(bridge, ws_config):
    harness = await bridge(ws=replace(ws_config, token="s3cret"))
    async with harness.client("/?token=s3cret") as ws:
        assert (await recv_json(ws))["type"] == "hello"


async def test_wrong_token_rejected(bridge, ws_config):
    harness = await bridge(ws=replace(ws_config, token="s3cret"))
    with pytest.raises(InvalidStatus):
        async with harness.client("/?token=guess"):
            pass


async def test_client_limit_is_enforced(bridge, ws_config):
    harness = await bridge(ws=replace(ws_config, max_clients=1))
    async with harness.client() as first:
        await recv_json(first)
        with pytest.raises(InvalidStatus) as caught:
            async with harness.client():
                pass
        assert caught.value.response.status_code == 503


async def test_slot_is_released_when_a_client_leaves(bridge, ws_config):
    harness = await bridge(ws=replace(ws_config, max_clients=1))
    async with harness.client() as ws:
        await recv_json(ws)
    for _ in range(20):  # cleanup is asynchronous
        if not harness.server._sessions:
            break
        await asyncio.sleep(0.02)
    async with harness.client() as ws:
        assert (await recv_json(ws))["type"] == "hello"
