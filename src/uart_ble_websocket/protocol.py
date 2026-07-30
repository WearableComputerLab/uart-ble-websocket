"""The JSON control protocol carried on WebSocket text frames.

Binary frames are raw UART payloads and never come through here. See PROTOCOL.md
for the wire-level description.
"""

from __future__ import annotations

import base64
import binascii
import json
from collections.abc import Sequence
from typing import Any

from . import PROTOCOL_VERSION, __version__
from .link import DeviceInfo, LinkState

#: Control messages a client may send.
CLIENT_COMMANDS = frozenset({"scan", "connect", "disconnect", "status", "ping", "write"})


class ProtocolError(Exception):
    """A client control message was malformed or unusable."""

    def __init__(self, message: str, code: str = "bad_request", msg_id: Any = None) -> None:
        super().__init__(message)
        self.code = code
        self.msg_id = msg_id


class Command:
    """A parsed, validated client control message."""

    __slots__ = ("type", "id", "args")

    def __init__(self, type: str, id: Any, args: dict[str, Any]) -> None:
        self.type = type
        self.id = id
        self.args = args

    def __repr__(self) -> str:  # pragma: no cover - debugging aid
        return f"Command(type={self.type!r}, id={self.id!r}, args={self.args!r})"


def _optional_str(raw: dict[str, Any], key: str, msg_id: Any) -> str | None:
    value = raw.get(key)
    if value is None:
        return None
    if not isinstance(value, str) or not value:
        raise ProtocolError(f"{key!r} must be a non-empty string", msg_id=msg_id)
    return value


def _optional_positive_float(raw: dict[str, Any], key: str, msg_id: Any) -> float | None:
    value = raw.get(key)
    if value is None:
        return None
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise ProtocolError(f"{key!r} must be a number", msg_id=msg_id)
    if value <= 0:
        raise ProtocolError(f"{key!r} must be positive", msg_id=msg_id)
    return float(value)


def parse_command(text: str) -> Command:
    """Parse a client text frame.

    Raises :class:`ProtocolError` with ``msg_id`` populated whenever the id could
    be recovered, so the error reply can still be correlated.
    """
    try:
        raw = json.loads(text)
    except json.JSONDecodeError as exc:
        raise ProtocolError(f"invalid JSON: {exc}") from exc

    if not isinstance(raw, dict):
        raise ProtocolError("control message must be a JSON object")

    msg_id = raw.get("id")
    if msg_id is not None and not isinstance(msg_id, (str, int, float)):
        raise ProtocolError("'id' must be a string or number")

    msg_type = raw.get("type")
    if not isinstance(msg_type, str):
        raise ProtocolError("missing 'type'", msg_id=msg_id)
    if msg_type not in CLIENT_COMMANDS:
        raise ProtocolError(
            f"unknown command {msg_type!r}; expected one of {', '.join(sorted(CLIENT_COMMANDS))}",
            code="unsupported_type",
            msg_id=msg_id,
        )

    args: dict[str, Any] = {}
    if msg_type == "scan":
        args["timeout"] = _optional_positive_float(raw, "timeout", msg_id)
    elif msg_type == "connect":
        args["address"] = _optional_str(raw, "address", msg_id)
        args["name"] = _optional_str(raw, "name", msg_id)
    elif msg_type == "write":
        data = raw.get("data")
        if not isinstance(data, str):
            raise ProtocolError("'data' must be a base64 string", msg_id=msg_id)
        try:
            args["data"] = base64.b64decode(data, validate=True)
        except (binascii.Error, ValueError) as exc:
            raise ProtocolError(f"'data' is not valid base64: {exc}", msg_id=msg_id) from exc
        if not args["data"]:
            raise ProtocolError("'data' must not be empty", msg_id=msg_id)

    return Command(type=msg_type, id=msg_id, args=args)


def _with_id(payload: dict[str, Any], msg_id: Any) -> dict[str, Any]:
    if msg_id is not None:
        payload["id"] = msg_id
    return payload


def hello(
    *,
    state: LinkState,
    device: DeviceInfo | None,
    max_write: int | None,
    target: dict[str, Any],
) -> dict[str, Any]:
    return {
        "type": "hello",
        "protocol": PROTOCOL_VERSION,
        "server": f"uart-ble-websocket/{__version__}",
        "framing": "binary",
        "target": target,
        "state": str(state),
        "device": device.to_json() if device else None,
        "max_write": max_write,
    }


def state_event(
    state: LinkState,
    device: DeviceInfo | None,
    error: str | None = None,
    max_write: int | None = None,
    msg_id: Any = None,
) -> dict[str, Any]:
    payload: dict[str, Any] = {
        "type": "state",
        "state": str(state),
        "device": device.to_json() if device else None,
        "max_write": max_write,
    }
    if error:
        payload["error"] = error
    return _with_id(payload, msg_id)


def scan_result(devices: Sequence[DeviceInfo], msg_id: Any = None) -> dict[str, Any]:
    return _with_id(
        {"type": "scan_result", "devices": [d.to_json() for d in devices]}, msg_id
    )


def ok(msg_id: Any = None, **extra: Any) -> dict[str, Any]:
    return _with_id({"type": "ok", **extra}, msg_id)


def pong(msg_id: Any = None) -> dict[str, Any]:
    return _with_id({"type": "pong"}, msg_id)


def error(code: str, message: str, msg_id: Any = None) -> dict[str, Any]:
    return _with_id({"type": "error", "code": code, "message": message}, msg_id)


def encode(payload: dict[str, Any]) -> str:
    """Serialise a server message to a WebSocket text frame."""
    return json.dumps(payload, separators=(",", ":"))
