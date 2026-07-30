from __future__ import annotations

import json
from collections.abc import AsyncIterator, Callable
from dataclasses import replace

import pytest
import pytest_asyncio
from websockets.asyncio.client import ClientConnection, connect

from uart_ble_websocket.config import AppConfig, BleConfig, WsConfig
from uart_ble_websocket.server import BridgeServer

from .fakes import FakeLink


@pytest.fixture
def ws_config() -> WsConfig:
    # Port 0 lets the OS pick, so tests never collide on a fixed port.
    return WsConfig(host="127.0.0.1", port=0, ping_interval=None, ping_timeout=None)


@pytest.fixture
def app_config(ws_config: WsConfig) -> AppConfig:
    return AppConfig(ble=BleConfig(), ws=ws_config)


@pytest_asyncio.fixture
async def bridge(
    app_config: AppConfig,
) -> AsyncIterator[Callable[..., "Harness"]]:
    """Factory yielding a started server plus its fake link."""
    started: list[Harness] = []

    async def make(*, ws: WsConfig | None = None, **link_kwargs: object) -> Harness:
        cfg = replace(app_config, ws=ws) if ws is not None else app_config
        harness = Harness(cfg, link_kwargs)
        await harness.start()
        started.append(harness)
        return harness

    try:
        yield make
    finally:
        for harness in started:
            await harness.close()


class Harness:
    """A running BridgeServer wired to a FakeLink."""

    def __init__(self, cfg: AppConfig, link_kwargs: dict) -> None:
        self.cfg = cfg
        self._link_kwargs = link_kwargs
        self.link: FakeLink
        self.server: BridgeServer

    async def start(self) -> None:
        server_ref: list[BridgeServer] = []
        self.link = FakeLink(
            on_rx=lambda data: server_ref[0].on_rx(data),
            on_state=lambda *args: server_ref[0].on_state(*args),
            **self._link_kwargs,
        )
        self.server = BridgeServer(self.cfg, self.link)
        server_ref.append(self.server)
        await self.server.start()

    async def close(self) -> None:
        await self.server.close()

    @property
    def url(self) -> str:
        return f"ws://127.0.0.1:{self.server.port}"

    def client(self, path: str = "", **kwargs: object) -> "connect":
        return connect(self.url + path, **kwargs)


async def recv_json(ws: ClientConnection) -> dict:
    """Receive the next text frame and decode it, failing on a binary frame."""
    message = await ws.recv()
    assert isinstance(message, str), f"expected a control frame, got {message!r}"
    return json.loads(message)


async def expect_type(ws: ClientConnection, wanted: str) -> dict:
    """Read control frames until one of type ``wanted`` arrives."""
    for _ in range(10):
        payload = await recv_json(ws)
        if payload["type"] == wanted:
            return payload
    raise AssertionError(f"no {wanted!r} message arrived")
