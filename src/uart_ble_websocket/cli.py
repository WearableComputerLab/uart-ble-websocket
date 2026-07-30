"""Command-line entry point."""

from __future__ import annotations

import argparse
import asyncio
import contextlib
import logging
import signal
import sys

from . import __version__
from .ble import BleUartLink
from .config import AppConfig, ConfigError, apply_overrides, load
from .link import LinkError
from .server import BridgeServer

log = logging.getLogger("uart_ble_websocket")


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="uart-ble-ws",
        description="Bridge a BLE UART (Nordic UART Service) device to a WebSocket server.",
        epilog=(
            "Any option given here overrides the config file. "
            "With no device target configured, the bridge starts idle and waits "
            "for a WebSocket client to send a connect command."
        ),
    )
    parser.add_argument("--version", action="version", version=f"uart-ble-websocket {__version__}")
    parser.add_argument("-c", "--config", metavar="PATH", help="path to a TOML config file")
    parser.add_argument(
        "--scan",
        nargs="?",
        type=float,
        const=10.0,
        metavar="SECONDS",
        help="scan for BLE devices, print them, and exit (default 10s)",
    )

    device = parser.add_argument_group("device")
    device.add_argument("--address", dest="ble_address", metavar="ADDR", help="target BLE address")
    device.add_argument("--name", dest="ble_name", metavar="NAME", help="target advertised name")
    device.add_argument(
        "--name-match",
        dest="ble_name_match",
        choices=("exact", "prefix", "contains"),
        help="how --name is compared (default: exact)",
    )
    device.add_argument("--service-uuid", dest="ble_service_uuid", metavar="UUID")
    device.add_argument(
        "--rx-uuid",
        dest="ble_rx_char_uuid",
        metavar="UUID",
        help="characteristic the bridge writes to (peripheral's RX)",
    )
    device.add_argument(
        "--tx-uuid",
        dest="ble_tx_char_uuid",
        metavar="UUID",
        help="characteristic the bridge subscribes to (peripheral's TX)",
    )
    device.add_argument(
        "--no-reconnect",
        dest="ble_reconnect",
        action="store_false",
        default=None,
        help="do not retry after the device drops",
    )
    device.add_argument(
        "--write-with-response",
        dest="ble_write_with_response",
        action="store_true",
        default=None,
        help="use acknowledged writes (slower; only if the peripheral requires it)",
    )

    net = parser.add_argument_group("server")
    net.add_argument("--host", dest="ws_host", metavar="ADDR", help="bind address (default 127.0.0.1)")
    net.add_argument("--port", dest="ws_port", type=int, metavar="PORT", help="bind port (default 8765)")
    net.add_argument("--token", dest="ws_token", metavar="TOKEN", help="require this bearer token")
    net.add_argument(
        "--allow-insecure",
        dest="ws_allow_insecure",
        action="store_true",
        default=None,
        help="permit a non-loopback bind with no token",
    )
    net.add_argument(
        "--log-level",
        dest="log_level",
        choices=("DEBUG", "INFO", "WARNING", "ERROR", "CRITICAL"),
        help="default: INFO",
    )
    return parser


def _configure_logging(level: str) -> None:
    logging.basicConfig(
        level=level.upper(),
        format="%(asctime)s %(levelname)-7s %(name)s: %(message)s",
        datefmt="%H:%M:%S",
    )
    # bleak is chatty at DEBUG and drowns out the bridge's own messages.
    logging.getLogger("bleak").setLevel(max(logging.getLevelNamesMapping()[level.upper()], logging.INFO))


def _resolve_config(args: argparse.Namespace) -> AppConfig:
    overrides = {
        key: value
        for key, value in vars(args).items()
        if key.startswith(("ble_", "ws_")) or key == "log_level"
    }
    return apply_overrides(load(args.config), **overrides)


async def _run_scan(cfg: AppConfig, timeout: float) -> int:
    link = BleUartLink(cfg.ble, on_rx=lambda _data: None, on_state=lambda *_a: None)
    print(f"Scanning for {timeout:g}s...", file=sys.stderr)
    devices = await link.scan(timeout)
    if not devices:
        print("No devices found.", file=sys.stderr)
        return 1
    width = max(len(d.address) for d in devices)
    for device in devices:
        rssi = f"{device.rssi:>4} dBm" if device.rssi is not None else "   ? dBm"
        print(f"{device.address:<{width}}  {rssi}  {device.name or '<unnamed>'}")
    print(f"\n{len(devices)} device(s). Note: not every peripheral advertises its "
          f"service UUIDs, so a UART device may look unremarkable here.", file=sys.stderr)
    return 0


def _install_signal_handlers(stop: asyncio.Event) -> None:
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            loop.add_signal_handler(sig, stop.set)
        except (NotImplementedError, AttributeError, ValueError):
            # Windows event loops do not support add_signal_handler.
            with contextlib.suppress(ValueError, OSError):
                signal.signal(sig, lambda *_a: loop.call_soon_threadsafe(stop.set))


async def _run_bridge(cfg: AppConfig) -> int:
    stop = asyncio.Event()
    _install_signal_handlers(stop)

    server: BridgeServer | None = None
    link = BleUartLink(
        cfg.ble,
        on_rx=lambda data: server.on_rx(data) if server else None,
        on_state=lambda *args: server.on_state(*args) if server else None,
    )
    server = BridgeServer(cfg, link)

    await server.start()
    scheme_host = f"ws://{cfg.ws.host}:{server.port}"
    log.info("listening on %s", scheme_host)
    if cfg.ws.token is not None:
        log.info("authentication required (bearer token)")
    elif not cfg.ws.is_loopback:
        log.warning("bound beyond loopback with NO authentication (--allow-insecure)")

    if cfg.ble.auto_connect:
        log.info("device target: %s", cfg.ble.address or f"name={cfg.ble.name!r}")
    else:
        log.info("no device target configured; waiting for a client connect command")

    await link.start()
    try:
        await stop.wait()
        log.info("shutting down")
    finally:
        await link.stop()
        await server.close()
    return 0


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)

    try:
        cfg = _resolve_config(args)
    except ConfigError as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2

    _configure_logging(cfg.log_level)

    try:
        if args.scan is not None:
            return asyncio.run(_run_scan(cfg, args.scan))
        return asyncio.run(_run_bridge(cfg))
    except KeyboardInterrupt:
        return 130
    except LinkError as exc:
        # Typically a powered-off or missing adapter. The message from the
        # backend is already actionable, so print it without a traceback.
        log.error("%s", exc)
        return 1
    except OSError as exc:
        log.error("could not start: %s", exc)
        return 1


if __name__ == "__main__":  # pragma: no cover
    raise SystemExit(main())
