"""Backpressure policy, tested directly because filling a real socket is racy."""

from __future__ import annotations

import asyncio

from uart_ble_websocket.server import _Session


class FakeWs:
    remote_address = ("127.0.0.1", 4242)

    def __init__(self) -> None:
        self.sent: list[str | bytes] = []
        self.release = asyncio.Event()

    async def send(self, item: str | bytes) -> None:
        await self.release.wait()
        self.sent.append(item)


def make_session(policy: str, size: int = 2) -> _Session:
    return _Session(FakeWs(), queue_size=size, policy=policy)


async def test_drop_policy_sheds_the_oldest_items():
    session = make_session("drop")
    for i in range(5):
        session.offer(bytes([i]))

    assert session.dropped == 3
    assert not session.abort.is_set()

    # The two most recent payloads survived, in order.
    session.ws.release.set()
    writer = asyncio.create_task(session.run_writer())
    for _ in range(50):
        if len(session.ws.sent) == 2:
            break
        await asyncio.sleep(0.01)
    session.close_writer()
    await asyncio.wait_for(writer, timeout=1)
    assert session.ws.sent == [b"\x03", b"\x04"]


async def test_close_policy_aborts_instead_of_losing_data():
    session = make_session("close")
    for i in range(5):
        session.offer(bytes([i]))

    assert session.abort.is_set()
    assert session.dropped == 0


async def test_offer_below_the_limit_never_aborts():
    session = make_session("close", size=8)
    for i in range(8):
        session.offer(bytes([i]))
    assert not session.abort.is_set()
    assert session.dropped == 0


async def test_writer_drains_in_order_and_stops_on_sentinel():
    session = make_session("drop", size=10)
    session.ws.release.set()
    await session.send({"type": "ping"})
    session.offer(b"raw")
    session.close_writer()

    await asyncio.wait_for(session.run_writer(), timeout=1)
    assert session.ws.sent == ['{"type":"ping"}', b"raw"]


async def test_peer_is_formatted_for_logs():
    assert make_session("drop").peer == "127.0.0.1:4242"
