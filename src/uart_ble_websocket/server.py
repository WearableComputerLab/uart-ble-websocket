"""The WebSocket side of the bridge.

Binary frames are raw UART payloads; text frames are JSON control messages.
Device output is fanned out to every connected client.
"""

from __future__ import annotations

import asyncio
import hmac
import logging
from typing import Any
from urllib.parse import parse_qs, urlsplit

from websockets.asyncio.server import Server, ServerConnection, serve
from websockets.exceptions import ConnectionClosed
from websockets.http11 import Request, Response

from . import protocol
from .config import AppConfig, SlowClientPolicy
from .link import DeviceInfo, LinkError, LinkState, UartLink
from .protocol import ProtocolError

log = logging.getLogger(__name__)

#: Sent when a client cannot drain device output fast enough.
_CLOSE_TRY_AGAIN_LATER = 1013


class _Session:
    """One connected WebSocket client and its outbound buffer."""

    def __init__(
        self,
        ws: ServerConnection,
        *,
        queue_size: int,
        policy: SlowClientPolicy,
    ) -> None:
        self.ws = ws
        self.abort = asyncio.Event()
        self.dropped = 0
        self._queue: asyncio.Queue[str | bytes | None] = asyncio.Queue(maxsize=queue_size)
        self._policy = policy

    @property
    def peer(self) -> str:
        address = self.ws.remote_address
        return f"{address[0]}:{address[1]}" if address else "<unknown>"

    def offer(self, item: str | bytes) -> None:
        """Queue an item without blocking. Safe to call from a BLE callback.

        Applies the slow-client policy when the buffer is full: either shed the
        oldest item, or abort the connection so the loss is visible rather than
        silent.
        """
        try:
            self._queue.put_nowait(item)
            return
        except asyncio.QueueFull:
            pass

        if self._policy == "drop":
            try:
                self._queue.get_nowait()
                self._queue.task_done()
            except asyncio.QueueEmpty:  # pragma: no cover - writer drained it first
                pass
            self.dropped += 1
            try:
                self._queue.put_nowait(item)
            except asyncio.QueueFull:  # pragma: no cover - writer is racing us
                self.dropped += 1
        elif not self.abort.is_set():
            log.warning("client %s fell behind; closing connection", self.peer)
            self.abort.set()

    async def send(self, payload: dict[str, Any]) -> None:
        """Queue a control message, waiting for room if necessary."""
        await self._queue.put(protocol.encode(payload))

    def close_writer(self) -> None:
        try:
            self._queue.put_nowait(None)
        except asyncio.QueueFull:
            self.abort.set()

    async def run_writer(self) -> None:
        while True:
            item = await self._queue.get()
            if item is None:
                return
            await self.ws.send(item)


class BridgeServer:
    """Serves the bridge protocol on top of a :class:`UartLink`."""

    def __init__(self, cfg: AppConfig, link: UartLink) -> None:
        self._cfg = cfg
        self._link = link
        self._sessions: set[_Session] = set()
        self._tasks: set[asyncio.Task[None]] = set()
        self._server: Server | None = None

    # ---- lifecycle --------------------------------------------------------

    async def start(self) -> None:
        ws = self._cfg.ws
        self._server = await serve(
            self._handle,
            ws.host,
            ws.port,
            process_request=self._process_request,
            # UART traffic is small and latency-sensitive; deflate is a net loss.
            compression=None,
            max_size=ws.max_message_size,
            ping_interval=ws.ping_interval,
            ping_timeout=ws.ping_timeout,
            server_header=None,
        )

    @property
    def port(self) -> int:
        """The bound port. Useful when the configured port was 0."""
        if self._server is None or not self._server.sockets:
            raise RuntimeError("server is not started")
        return self._server.sockets[0].getsockname()[1]

    async def serve_forever(self) -> None:
        if self._server is None:
            raise RuntimeError("server is not started")
        await self._server.serve_forever()

    async def close(self) -> None:
        if self._server is not None:
            self._server.close()
            await self._server.wait_closed()
            self._server = None
        for task in list(self._tasks):
            task.cancel()
        if self._tasks:
            await asyncio.gather(*self._tasks, return_exceptions=True)
            self._tasks.clear()

    async def __aenter__(self) -> BridgeServer:
        await self.start()
        return self

    async def __aexit__(self, *_exc: object) -> None:
        await self.close()

    # ---- link callbacks (sync, called on the event loop) ------------------

    def on_rx(self, data: bytes) -> None:
        """Fan device output out to every client as a binary frame."""
        for session in list(self._sessions):
            session.offer(data)

    def on_state(
        self, state: LinkState, device: DeviceInfo | None, error: str | None
    ) -> None:
        payload = protocol.encode(
            protocol.state_event(state, device, error, self._link.max_write)
        )
        for session in list(self._sessions):
            session.offer(payload)

    # ---- connection handling ----------------------------------------------

    def _process_request(
        self, connection: ServerConnection, request: Request
    ) -> Response | None:
        """Reject unauthorised or excess connections before the handshake."""
        if not self._authorized(request):
            log.warning("rejected unauthorised connection from %s", connection.remote_address)
            return connection.respond(401, "unauthorized\n")
        if len(self._sessions) >= self._cfg.ws.max_clients:
            log.warning("rejected connection from %s: client limit reached", connection.remote_address)
            return connection.respond(503, "too many clients\n")
        return None

    def _authorized(self, request: Request) -> bool:
        token = self._cfg.ws.token
        if token is None:
            return True

        header = request.headers.get("Authorization", "")
        scheme, _, presented = header.partition(" ")
        if scheme.lower() == "bearer" and hmac.compare_digest(presented, token):
            return True

        # Browsers and some Unity WebSocket clients cannot set headers on the
        # handshake, so a query parameter is supported as a fallback.
        query = parse_qs(urlsplit(request.path).query)
        return any(hmac.compare_digest(value, token) for value in query.get("token", []))

    async def _handle(self, ws: ServerConnection) -> None:
        session = _Session(
            ws,
            queue_size=self._cfg.ws.send_queue_size,
            policy=self._cfg.ws.slow_client_policy,
        )
        self._sessions.add(session)
        log.info("client connected: %s (%d total)", session.peer, len(self._sessions))

        # Queued before the reader starts, so hello is always the first frame a
        # client sees, ahead of any reply or state event.
        await session.send(
            protocol.hello(
                state=self._link.state,
                device=self._link.device,
                max_write=self._link.max_write,
                target=getattr(self._link, "target", {}),
            )
        )

        writer = asyncio.create_task(session.run_writer(), name="ws-writer")
        reader = asyncio.create_task(self._read_loop(session), name="ws-reader")
        aborted = asyncio.create_task(session.abort.wait(), name="ws-abort")
        try:
            await asyncio.wait({reader, writer, aborted}, return_when=asyncio.FIRST_COMPLETED)
            if session.abort.is_set():
                await ws.close(_CLOSE_TRY_AGAIN_LATER, "client too slow")
        except ConnectionClosed:
            pass
        finally:
            self._sessions.discard(session)
            session.close_writer()
            for task in (reader, writer, aborted):
                task.cancel()
            await asyncio.gather(reader, writer, aborted, return_exceptions=True)
            if session.dropped:
                log.warning("client %s: dropped %d message(s)", session.peer, session.dropped)
            log.info("client disconnected: %s (%d left)", session.peer, len(self._sessions))

    async def _read_loop(self, session: _Session) -> None:
        try:
            async for message in session.ws:
                if isinstance(message, bytes):
                    # Inline, so UART ordering matches the order frames arrived.
                    await self._write_to_device(session, message)
                else:
                    self._spawn(self._handle_control(session, message))
        except ConnectionClosed:
            pass

    def _spawn(self, coro: Any) -> None:
        task = asyncio.create_task(coro)
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    async def _write_to_device(self, session: _Session, data: bytes) -> None:
        try:
            await self._link.write(data)
        except LinkError as exc:
            await session.send(protocol.error(exc.code, str(exc)))

    async def _handle_control(self, session: _Session, text: str) -> None:
        try:
            command = protocol.parse_command(text)
        except ProtocolError as exc:
            await session.send(protocol.error(exc.code, str(exc), exc.msg_id))
            return

        try:
            match command.type:
                case "ping":
                    await session.send(protocol.pong(command.id))
                case "status":
                    await session.send(
                        protocol.state_event(
                            self._link.state,
                            self._link.device,
                            None,
                            self._link.max_write,
                            command.id,
                        )
                    )
                case "scan":
                    devices = await self._link.scan(command.args["timeout"])
                    await session.send(protocol.scan_result(devices, command.id))
                case "connect":
                    # Acknowledges the request; the outcome arrives as state events.
                    await self._link.request_connect(
                        command.args["address"], command.args["name"]
                    )
                    await session.send(protocol.ok(command.id))
                case "disconnect":
                    await self._link.request_disconnect()
                    await session.send(protocol.ok(command.id))
                case "write":
                    data = command.args["data"]
                    await self._link.write(data)
                    await session.send(protocol.ok(command.id, bytes=len(data)))
        except LinkError as exc:
            await session.send(protocol.error(exc.code, str(exc), command.id))
        except ConnectionClosed:
            pass
        except Exception as exc:  # keep one bad command from killing the session
            log.exception("error handling %r command", command.type)
            await session.send(
                protocol.error("internal_error", f"{type(exc).__name__}: {exc}", command.id)
            )
