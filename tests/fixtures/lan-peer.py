"""Disposable WebSocket peer for the Phase 1 consumer's lan command.
Run on an SSH-accessible test machine with Python 3.9+ and websockets 13.x.
The first stdout line contains a single-use test key; pipe it through SSH.
"""
import asyncio
import hmac
import json
import secrets

from websockets.server import serve


async def main():
    key = secrets.token_hex(32)
    done = asyncio.Event()
    count = 0

    async def handle(ws):
        nonlocal count
        if not hmac.compare_digest(await ws.recv(), key):
            await ws.send(json.dumps({"type": "rejected"}))
        else:
            await ws.send(json.dumps({"type": "authenticated"}))
            request = json.loads(await ws.recv())
            assert request["type"] == "get_ui_tree"
            await ws.send(json.dumps({"id": request["id"], "ok": True,
                                      "result": {"nodes": [{"id": "playtest-build.phase1"}]}}))
        count += 1
        if count == 3:
            done.set()

    async with serve(handle, "127.0.0.1", 0) as server:
        print(json.dumps({"port": server.sockets[0].getsockname()[1], "key": key}), flush=True)
        await asyncio.wait_for(done.wait(), 90)


asyncio.run(main())
