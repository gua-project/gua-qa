"""End-to-end CLI test using a local fixture game, adapter and synthetic key. Never contact a provider."""
import base64
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

SCRIPT = Path(__file__).resolve()
ROOT = SCRIPT.parents[1]
CLI = ROOT / "src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll"
GAME = ROOT / "tests/fixtures/BaselineAdapter/bin/Release/net10.0/BaselineAdapter.dll"
KEY = "GUA_QA_OPENAI_API_KEY"
SENTINEL = "sk-local-analysis-sentinel"


def fixture(role, folder, status):
    # A credential leak is visible even on a deliberately failing test.
    assert role == "adapter"
    for _ in range(200):
        if (folder / "launches.ready").exists():
            break
        time.sleep(0.05)
    (folder / "launches.ready").unlink()
    with (folder / "launches").open("a", encoding="ascii") as output:
        print(role if KEY not in os.environ else "leaked", file=output)
    png = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAAAAAA6fptVAAAACklEQVR4nGMIAAAAUgBR9yHZtwAAAABJRU5ErkJggg==")
    run = Path(os.environ["GUA_QA_OUTPUT"])
    (run / "menu.png").write_bytes(png)
    (run / "artifacts.json").write_text(json.dumps([{
        "runId": os.environ["GUA_QA_RUN_ID"], "kind": "image", "path": "menu.png",
        "bytes": len(png), "sha256": hashlib.sha256(png).hexdigest()
    }]), encoding="utf-8")
    return int(status)


def verify(folder):
    state = folder / "state"
    runs = state / "runs"
    keyless = {k: v for k, v in os.environ.items() if k.upper() != KEY}
    host = Path(shutil.which("dotnet")).resolve()
    path = folder / "gua-qa.json"
    game = {"provider": "existing", "productPath": host.name, "entryPoint": host.name,
            "sha256": hashlib.sha256(host.read_bytes()).hexdigest()}
    adapter = {"type": "ui", "executable": sys.executable}
    profile = {"source": game, "deviceId": str(uuid.uuid4()), "test": adapter, "output": "local",
               "gameArguments": [str(GAME), "analysis-game", str(folder / "launches")]}
    config = {"schemaVersion": 1, "stateDirectory": str(state), "productRoot": str(host.parent),
              "profiles": {"desktop": profile}}

    def call(*args, expected=0, key=False):
        env = {**keyless, KEY: SENTINEL} if key else keyless
        command = [sys.argv[1]] if len(sys.argv) == 2 else ["dotnet", CLI]
        proc = subprocess.run([*command, *args], cwd=folder, env=env, capture_output=True, timeout=60)
        assert SENTINEL.encode() not in proc.stdout + proc.stderr
        assert proc.returncode == expected, (args, proc.returncode, proc.stdout, proc.stderr)
        return proc.stdout.splitlines()

    def run(status, *args, key=False):
        adapter["arguments"] = [str(SCRIPT), "adapter", str(folder), str(status)]
        path.write_text(json.dumps(config), encoding="utf-8")
        before = set(runs.iterdir()) if runs.exists() else set()
        lines = call("run", "--config", path, "--profile", "desktop", *args, expected=status, key=key)
        directory, = set(runs.iterdir()) - before
        assert json.loads((directory / "result.json").read_bytes())["exitCode"] == status
        assert json.loads((directory / "envelope.json").read_bytes())["status"] == ("failed" if status else "passed")
        assert json.loads((directory / "transfer.json").read_bytes())["status"] == "LocalOnly"
        return directory.name, lines

    normal, _ = run(0, key=True)
    estimated, lines = run(1, "--analyze", key=True)
    assert json.loads(lines[-1])["status"] == "notAnalyzed"
    assert not (state / "analysis").exists()
    for code in (0, 1):
        run_id, lines = run(code, "--analyze", "--allow-external-ai")
        failure = json.loads(lines[-1])
        assert failure["status"] == "failed" and failure["reason"] == "missingOrInvalidKey"
        result = (state / failure["resultFile"]).read_bytes()
        assert hashlib.sha256(result).hexdigest() == failure["sha256"]
        assert json.loads(result)["runId"] == run_id
    before = {p: p.read_bytes() for p in folder.rglob("*") if p.is_file()}
    summary = json.loads(call("analyze", "--config", path, "--run", normal, key=True)[-1])
    assert summary["status"] == "notAnalyzed" and summary["plan"]["estimate"]["images"] == 1
    pair = json.loads(call("analyze", "--run", normal, "--compare", estimated,
                           "--state-directory", state, "--estimate", key=True)[-1])
    assert pair["plan"]["estimate"]["images"] == 2 and pair["plan"]["estimate"]["pairedRequests"] == 1
    missing = json.loads(call("analyze", "--config", path, "--run", normal, "--compare", "missing", expected=3)[-1])
    assert missing["reason"] == "comparisonMissing"
    call("listen", "--config", path, "--analyze", "--allow-external-ai", expected=2, key=True)
    assert before == {p: p.read_bytes() for p in folder.rglob("*") if p.is_file()}
    assert all(SENTINEL.encode() not in b for b in before.values())
    launches = (folder / "launches").read_text(encoding="ascii").splitlines()
    assert sorted(launches) == ["adapter"] * 4 + ["game"] * 4
    print("Verified offline estimates, no relaunch or key inheritance, unchanged verdicts and local-only opt-in.")


if __name__ == "__main__":
    if len(sys.argv) == 4:
        sys.exit(fixture(sys.argv[1], Path(sys.argv[2]), sys.argv[3]))
    with tempfile.TemporaryDirectory(prefix="gua-qa-analysis-") as tmp:
        verify(Path(tmp))
