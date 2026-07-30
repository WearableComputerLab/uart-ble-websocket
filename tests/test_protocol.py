from __future__ import annotations

import base64
import json

import pytest

from uart_ble_websocket import PROTOCOL_VERSION, protocol
from uart_ble_websocket.link import DeviceInfo, LinkState
from uart_ble_websocket.protocol import ProtocolError, parse_command


def test_parses_ping_with_id():
    command = parse_command('{"type":"ping","id":7}')
    assert command.type == "ping"
    assert command.id == 7


def test_parses_connect_arguments():
    command = parse_command('{"type":"connect","address":"AA:BB","id":"a"}')
    assert command.args == {"address": "AA:BB", "name": None}
    assert command.id == "a"


def test_connect_with_no_target_is_allowed_here():
    # Falling back to the configured target is the link's decision, not the parser's.
    assert parse_command('{"type":"connect"}').args == {"address": None, "name": None}


def test_scan_timeout_must_be_positive():
    with pytest.raises(ProtocolError, match="must be positive"):
        parse_command('{"type":"scan","timeout":0}')


def test_scan_timeout_rejects_bool():
    with pytest.raises(ProtocolError, match="must be a number"):
        parse_command('{"type":"scan","timeout":true}')


def test_write_decodes_base64():
    payload = base64.b64encode(b"hello").decode()
    command = parse_command(json.dumps({"type": "write", "data": payload}))
    assert command.args["data"] == b"hello"


def test_write_rejects_bad_base64():
    with pytest.raises(ProtocolError, match="not valid base64"):
        parse_command('{"type":"write","data":"!!!!"}')


def test_write_rejects_empty_payload():
    with pytest.raises(ProtocolError, match="must not be empty"):
        parse_command('{"type":"write","data":""}')


def test_unknown_command_keeps_the_id_for_correlation():
    with pytest.raises(ProtocolError) as caught:
        parse_command('{"type":"launch_missiles","id":42}')
    assert caught.value.code == "unsupported_type"
    assert caught.value.msg_id == 42


def test_invalid_json():
    with pytest.raises(ProtocolError, match="invalid JSON"):
        parse_command("{nope}")


def test_non_object_payload():
    with pytest.raises(ProtocolError, match="must be a JSON object"):
        parse_command("[1,2,3]")


def test_missing_type():
    with pytest.raises(ProtocolError, match="missing 'type'"):
        parse_command('{"id":1}')


def test_bad_id_type():
    with pytest.raises(ProtocolError, match="'id' must be"):
        parse_command('{"type":"ping","id":{"a":1}}')


def test_empty_string_argument_rejected():
    with pytest.raises(ProtocolError, match="non-empty string"):
        parse_command('{"type":"connect","address":""}')


def test_hello_reports_protocol_version_and_framing():
    payload = protocol.hello(
        state=LinkState.DISCONNECTED, device=None, max_write=None, target={"address": None}
    )
    assert payload["protocol"] == PROTOCOL_VERSION
    assert payload["framing"] == "binary"
    assert payload["state"] == "disconnected"


def test_state_event_serialises_the_device():
    payload = protocol.state_event(
        LinkState.CONNECTED, DeviceInfo("AA:BB", "Dev", rssi=-50), max_write=244
    )
    assert payload["state"] == "connected"
    assert payload["device"] == {"address": "AA:BB", "name": "Dev", "rssi": -50}
    assert payload["max_write"] == 244
    assert "error" not in payload


def test_state_event_includes_error_when_present():
    payload = protocol.state_event(LinkState.DISCONNECTED, None, error="boom")
    assert payload["error"] == "boom"
    assert payload["device"] is None


def test_id_is_omitted_when_absent():
    assert "id" not in protocol.ok()
    assert protocol.ok(3)["id"] == 3


def test_encode_round_trips():
    assert json.loads(protocol.encode(protocol.pong(1))) == {"type": "pong", "id": 1}
