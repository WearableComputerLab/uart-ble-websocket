#!/usr/bin/env python
"""An interactive console for poking at a running bridge.

    python tools/ws_console.py [ws://127.0.0.1:8765] [--token TOKEN]

Type text to send it to the device. Lines starting with '/' are commands:

    /scan [seconds]        discover nearby devices
    /connect <addr|name>   connect (treated as an address if it looks like one)
    /disconnect
    /status
    /hex <bytes>           send raw hex, e.g. /hex 01 ff 0a
    /quit

Incoming device output is shown as both hex and printable ASCII.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys

from websockets.asyncio.client import connect
from websockets.exceptions import ConnectionClosed


def render(data: bytes) -> str:
    hexed = " ".join(f"{b:02x}" for b in data)
    ascii_ = "".join(chr(b) if 32 <= b < 127 else "." for b in data)
    return f"{hexed}  |{ascii_}|"


def looks_like_address(value: str) -> bool:
    return value.count(":") >= 5 or (value.count("-") >= 4 and len(value) > 30)


def build_command(line: str) -> dict | bytes | None:
    verb, _, rest = line[1:].partition(" ")
    rest = rest.strip()

    match verb:
        case "scan":
            payload: dict = {"type": "scan", "id": "c"}
            if rest:
                payload["timeout"] = float(rest)
            return payload
        case "connect":
            if not rest:
                return {"type": "connect", "id": "c"}
            key = "address" if looks_like_address(rest) else "name"
            return {"type": "connect", key: rest, "id": "c"}
        case "disconnect":
            return {"type": "disconnect", "id": "c"}
        case "status":
            return {"type": "status", "id": "c"}
        case "hex":
            return bytes.fromhex(rest.replace(",", " "))
        case _:
            print(f"unknown command /{verb}", file=sys.stderr)
            return None


async def reader(ws) -> None:
    try:
        async for message in ws:
            if isinstance(message, bytes):
                print(f"\r<< {render(message)}")
            else:
                print(f"\r-- {json.dumps(json.loads(message))}")
            print("> ", end="", flush=True)
    except ConnectionClosed as exc:
        print(f"\r-- connection closed: {exc.code} {exc.reason}")


async def writer(ws) -> None:
    loop = asyncio.get_running_loop()
    while True:
        print("> ", end="", flush=True)
        line = await loop.run_in_executor(None, sys.stdin.readline)
        if not line:  # EOF
            return
        line = line.rstrip("\n")
        if not line:
            continue

        if line.startswith("/"):
            if line[1:].split(" ")[0] in ("quit", "exit", "q"):
                return
            try:
                payload = build_command(line)
            except ValueError as exc:
                print(f"-- bad argument: {exc}", file=sys.stderr)
                continue
            if payload is None:
                continue
            await ws.send(payload if isinstance(payload, bytes) else json.dumps(payload))
        else:
            await ws.send(line.encode())


async def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("url", nargs="?", default="ws://127.0.0.1:8765")
    parser.add_argument("--token", help="bearer token, if the bridge requires one")
    args = parser.parse_args()

    headers = {"Authorization": f"Bearer {args.token}"} if args.token else None
    print(f"connecting to {args.url} ...", file=sys.stderr)
    async with connect(args.url, additional_headers=headers) as ws:
        tasks = [asyncio.create_task(reader(ws)), asyncio.create_task(writer(ws))]
        done, pending = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        for task in pending:
            task.cancel()
        await asyncio.gather(*pending, return_exceptions=True)
        for task in done:
            task.result()  # surface any exception
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(asyncio.run(main()))
    except KeyboardInterrupt:
        raise SystemExit(130)
