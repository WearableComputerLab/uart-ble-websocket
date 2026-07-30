"""Configuration loading and validation.

Settings come from a TOML file, then CLI overrides on top. Everything has a
default except the device target, so the bridge can start with no config at all
and let a WebSocket client drive scanning and connecting.
"""

from __future__ import annotations

import ipaddress
import tomllib
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any, Literal, get_args

from bleak import normalize_uuid_str

# Nordic UART Service. The RX/TX names follow the convention used in Nordic's
# own docs, which is written from the *peripheral's* point of view:
#   RX = the peripheral receives on it, so the bridge WRITES to it.
#   TX = the peripheral transmits on it, so the bridge SUBSCRIBES to it.
NUS_SERVICE_UUID = "6e400001-b5a3-f393-e0a9-e50e24dcca9e"
NUS_RX_CHAR_UUID = "6e400002-b5a3-f393-e0a9-e50e24dcca9e"
NUS_TX_CHAR_UUID = "6e400003-b5a3-f393-e0a9-e50e24dcca9e"

#: Payload size guaranteed by the BLE spec's default ATT_MTU of 23 bytes.
MIN_WRITE_CHUNK = 20

NameMatch = Literal["exact", "prefix", "contains"]
SlowClientPolicy = Literal["close", "drop"]


class ConfigError(Exception):
    """Raised for a malformed or contradictory configuration."""


@dataclass(frozen=True, slots=True)
class BleConfig:
    """Device-side settings."""

    address: str | None = None
    name: str | None = None
    name_match: NameMatch = "exact"
    service_uuid: str = NUS_SERVICE_UUID
    rx_char_uuid: str = NUS_RX_CHAR_UUID
    tx_char_uuid: str = NUS_TX_CHAR_UUID
    #: Connect on startup. Defaults to True when a target is configured.
    auto_connect: bool = False
    scan_timeout: float = 10.0
    connect_timeout: float = 20.0
    reconnect: bool = True
    reconnect_initial_delay: float = 1.0
    reconnect_max_delay: float = 30.0
    #: NUS RX is normally write-without-response, which is far faster. Set True
    #: only if the peripheral does not declare the write-without-response
    #: property.
    write_with_response: bool = False
    #: Override the payload split size. None derives it from the negotiated MTU.
    write_chunk_size: int | None = None

    @property
    def has_target(self) -> bool:
        return self.address is not None or self.name is not None


@dataclass(frozen=True, slots=True)
class WsConfig:
    """WebSocket server settings."""

    host: str = "127.0.0.1"
    port: int = 8765
    #: Shared secret. Required when binding to a non-loopback address.
    token: str | None = None
    #: Permit a non-loopback bind with no token. Off by default on purpose.
    allow_insecure: bool = False
    max_clients: int = 8
    #: Per-client outbound buffer, in messages.
    send_queue_size: int = 256
    #: What to do when a client cannot keep up with device output. "close"
    #: fails loudly rather than silently losing UART data.
    slow_client_policy: SlowClientPolicy = "close"
    ping_interval: float | None = 20.0
    ping_timeout: float | None = 20.0
    #: Largest inbound WebSocket message accepted, in bytes.
    max_message_size: int = 1 << 20

    @property
    def is_loopback(self) -> bool:
        return _is_loopback_host(self.host)


@dataclass(frozen=True, slots=True)
class AppConfig:
    ble: BleConfig
    ws: WsConfig
    log_level: str = "INFO"


_LOG_LEVELS = frozenset({"CRITICAL", "ERROR", "WARNING", "INFO", "DEBUG"})


def _is_loopback_host(host: str) -> bool:
    if host in ("localhost", ""):
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def _require(section: str, data: dict[str, Any], allowed: frozenset[str]) -> None:
    unknown = sorted(set(data) - allowed)
    if unknown:
        raise ConfigError(
            f"unknown key(s) in [{section}]: {', '.join(unknown)}. "
            f"Valid keys: {', '.join(sorted(allowed))}"
        )


def _coerce(section: str, key: str, value: Any, kind: type) -> Any:
    """Type-check a TOML value, allowing the usual int-where-float case."""
    if kind is float and isinstance(value, int) and not isinstance(value, bool):
        return float(value)
    # bool is a subclass of int, so guard the int case explicitly.
    if kind is int and isinstance(value, bool):
        raise ConfigError(f"{section}.{key} must be an integer, got a boolean")
    if not isinstance(value, kind):
        raise ConfigError(
            f"{section}.{key} must be {kind.__name__}, got {type(value).__name__}"
        )
    return value


_BLE_TYPES: dict[str, type] = {
    "address": str,
    "name": str,
    "name_match": str,
    "service_uuid": str,
    "rx_char_uuid": str,
    "tx_char_uuid": str,
    "auto_connect": bool,
    "scan_timeout": float,
    "connect_timeout": float,
    "reconnect": bool,
    "reconnect_initial_delay": float,
    "reconnect_max_delay": float,
    "write_with_response": bool,
    "write_chunk_size": int,
}

_WS_TYPES: dict[str, type] = {
    "host": str,
    "port": int,
    "token": str,
    "allow_insecure": bool,
    "max_clients": int,
    "send_queue_size": int,
    "slow_client_policy": str,
    "ping_interval": float,
    "ping_timeout": float,
    "max_message_size": int,
}


def _build_ble(data: dict[str, Any]) -> BleConfig:
    _require("ble", data, frozenset(_BLE_TYPES))
    kwargs = {k: _coerce("ble", k, v, _BLE_TYPES[k]) for k, v in data.items()}

    for key in ("service_uuid", "rx_char_uuid", "tx_char_uuid"):
        if key in kwargs:
            try:
                kwargs[key] = normalize_uuid_str(kwargs[key])
            except Exception as exc:  # bleak raises a plain ValueError/AttributeError
                raise ConfigError(f"ble.{key} is not a valid UUID: {kwargs[key]!r}") from exc

    if (match := kwargs.get("name_match")) is not None and match not in get_args(NameMatch):
        raise ConfigError(
            f"ble.name_match must be one of {', '.join(get_args(NameMatch))}, got {match!r}"
        )

    # auto_connect defaults to on, but only when there is something to connect to.
    cfg = BleConfig(**kwargs)
    if "auto_connect" not in kwargs:
        cfg = replace(cfg, auto_connect=cfg.has_target)
    return cfg


def _build_ws(data: dict[str, Any]) -> WsConfig:
    _require("ws", data, frozenset(_WS_TYPES))
    kwargs = {k: _coerce("ws", k, v, _WS_TYPES[k]) for k, v in data.items()}

    if (policy := kwargs.get("slow_client_policy")) is not None and policy not in get_args(
        SlowClientPolicy
    ):
        raise ConfigError(
            f"ws.slow_client_policy must be one of {', '.join(get_args(SlowClientPolicy))}, "
            f"got {policy!r}"
        )

    # TOML has no null, so 0 is the way to say "no keepalive".
    for key in ("ping_interval", "ping_timeout"):
        if key in kwargs:
            if kwargs[key] < 0:
                raise ConfigError(f"ws.{key} must be 0 (disabled) or positive")
            kwargs[key] = kwargs[key] or None

    return WsConfig(**kwargs)


def validate(cfg: AppConfig) -> AppConfig:
    """Check cross-field constraints. Returns the config so it can be chained."""
    ble, ws = cfg.ble, cfg.ws

    if cfg.log_level.upper() not in _LOG_LEVELS:
        raise ConfigError(
            f"log_level must be one of {', '.join(sorted(_LOG_LEVELS))}, got {cfg.log_level!r}"
        )

    if ble.auto_connect and not ble.has_target:
        raise ConfigError(
            "ble.auto_connect is set but no device target is configured; "
            "set ble.address or ble.name, or leave auto_connect off and let a "
            "WebSocket client send a connect command"
        )
    if ble.name_match != "exact" and ble.name is None:
        raise ConfigError("ble.name_match has no effect without ble.name")
    for field in ("scan_timeout", "connect_timeout", "reconnect_initial_delay"):
        if getattr(ble, field) <= 0:
            raise ConfigError(f"ble.{field} must be positive")
    if ble.reconnect_max_delay < ble.reconnect_initial_delay:
        raise ConfigError("ble.reconnect_max_delay must be >= ble.reconnect_initial_delay")
    if ble.write_chunk_size is not None and ble.write_chunk_size < 1:
        raise ConfigError("ble.write_chunk_size must be positive")
    if ble.rx_char_uuid == ble.tx_char_uuid:
        raise ConfigError("ble.rx_char_uuid and ble.tx_char_uuid must differ")

    if not 1 <= ws.port <= 65535:
        raise ConfigError(f"ws.port must be in 1-65535, got {ws.port}")
    if ws.max_clients < 1:
        raise ConfigError("ws.max_clients must be at least 1")
    if ws.send_queue_size < 1:
        raise ConfigError("ws.send_queue_size must be at least 1")
    if ws.max_message_size < MIN_WRITE_CHUNK:
        raise ConfigError(f"ws.max_message_size must be at least {MIN_WRITE_CHUNK}")
    if ws.token is not None and not ws.token:
        raise ConfigError("ws.token must not be empty; omit it to disable auth")

    # The bridge hands arbitrary clients control of a BLE radio, so an
    # unauthenticated bind beyond loopback has to be a deliberate choice.
    if not ws.is_loopback and ws.token is None and not ws.allow_insecure:
        raise ConfigError(
            f"refusing to bind {ws.host!r} without authentication: any host that can "
            "reach this port could drive the BLE device. Set ws.token, or pass "
            "--allow-insecure if the network is already trusted"
        )
    return cfg


def load(path: str | Path | None = None) -> AppConfig:
    """Load config from a TOML file, or return defaults when ``path`` is None."""
    if path is None:
        return validate(AppConfig(ble=_build_ble({}), ws=_build_ws({})))

    path = Path(path)
    try:
        raw = tomllib.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError as exc:
        raise ConfigError(f"config file not found: {path}") from exc
    except tomllib.TOMLDecodeError as exc:
        raise ConfigError(f"{path} is not valid TOML: {exc}") from exc
    except OSError as exc:
        raise ConfigError(f"could not read {path}: {exc}") from exc

    _require("<top level>", raw, frozenset({"ble", "ws", "log_level"}))
    for section in ("ble", "ws"):
        if section in raw and not isinstance(raw[section], dict):
            raise ConfigError(f"[{section}] must be a table")

    log_level = raw.get("log_level", "INFO")
    if not isinstance(log_level, str):
        raise ConfigError("log_level must be a string")

    return validate(
        AppConfig(
            ble=_build_ble(raw.get("ble", {})),
            ws=_build_ws(raw.get("ws", {})),
            log_level=log_level,
        )
    )


def apply_overrides(cfg: AppConfig, **overrides: Any) -> AppConfig:
    """Apply non-None CLI overrides.

    Keys are ``ble_*`` / ``ws_*`` prefixed field names, plus ``log_level``.
    """
    ble_changes: dict[str, Any] = {}
    ws_changes: dict[str, Any] = {}
    top_changes: dict[str, Any] = {}

    for key, value in overrides.items():
        if value is None:
            continue
        if key.startswith("ble_"):
            ble_changes[key.removeprefix("ble_")] = value
        elif key.startswith("ws_"):
            ws_changes[key.removeprefix("ws_")] = value
        else:
            top_changes[key] = value

    ble = replace(cfg.ble, **ble_changes) if ble_changes else cfg.ble
    # A target supplied on the command line implies the user wants to connect to it.
    if ("address" in ble_changes or "name" in ble_changes) and "auto_connect" not in ble_changes:
        ble = replace(ble, auto_connect=True)

    ws = replace(cfg.ws, **ws_changes) if ws_changes else cfg.ws
    return validate(replace(cfg, ble=ble, ws=ws, **top_changes))
