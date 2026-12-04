// Runs the packaged consumer on this host against an SSH-accessible test host.
// The peer listens only on remote loopback; a disposable runtime key travels on SSH/stdin.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { readFileSync } from "node:fs";
import { createServer } from "node:net";
import { createInterface } from "node:readline";

const [host, consumer, python = "python3"] = process.argv.slice(2);
if (!/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(host ?? "") || !consumer || !/^[A-Za-z0-9_./-]+$/.test(python))
  throw new Error("Expected SSH host alias, consumer DLL, and optional remote Python executable.");
const ssh = args => spawn("ssh", ["-o", "BatchMode=yes", "-o", "ConnectTimeout=10", ...args],
  { windowsHide: true, stdio: ["pipe", "pipe", "inherit"] });
async function firstLine(child) {
  const reader = createInterface({ input: child.stdout });
  try {
    for await (const line of reader) return line;
    throw new Error("Remote peer exited before signaling readiness.");
  } finally { reader.close(); }
}
const peer = ssh([host, python + " -"]);
const ended = once(peer, "close");
let forward;
try {
  peer.stdin.end(readFileSync(new URL("../tests/fixtures/lan-peer.py", import.meta.url)));
  const { port, key } = JSON.parse(await firstLine(peer));
  assert.ok(Number.isInteger(port) && port > 0 && port <= 65535);
  assert.match(key, /^[a-f0-9]{64}$/);
  const listener = createServer();
  listener.listen(0, "127.0.0.1");
  await once(listener, "listening");
  const localPort = listener.address().port;
  await new Promise(resolve => listener.close(resolve));
  forward = ssh(["-o", "ExitOnForwardFailure=yes", "-L", "127.0.0.1:" + localPort + ":127.0.0.1:" + port,
    host, "echo ready; cat >/dev/null"]);
  assert.equal(await firstLine(forward), "ready");
  const run = spawn("dotnet", [consumer, "lan", "ws://127.0.0.1:" + localPort],
    { windowsHide: true, stdio: ["pipe", "inherit", "inherit"] });
  const result = once(run, "close");
  run.stdin.end(key + "\n");
  assert.equal((await result)[0], 0);
  assert.equal((await ended)[0], 0);
} finally {
  forward?.stdin.end();
  peer.kill();
}
