"""Exercise local approval and real Gua.Testing.Visual comparisons in disposable Runner state."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import zlib

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll"
ADAPTER = ROOT / "tests/fixtures/BaselineAdapter/bin/Release/net10.0/BaselineAdapter.dll"


def png(gray):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    header = struct.pack(">IIBBBBB", 1, 1, 8, 0, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
            + chunk(b"IDAT", zlib.compress(bytes([0, gray]))) + chunk(b"IEND", b""))


parser = argparse.ArgumentParser()
parser.add_argument("--export-diff-state", type=Path, help="Copy one synthetic failed Run for the local Cloud fixture")
options = parser.parse_args()

with tempfile.TemporaryDirectory(prefix="gua-visual-") as temp:
    folder = Path(temp)
    config = folder / "gua-qa.json"
    actual = folder / "capture.png"
    actual.write_bytes(png(10))
    subprocess.run(["pwsh", "-NoProfile", "-File", ROOT / "examples/New-LocalProfile.ps1",
                    "-Directory", folder], check=True)
    settings = json.loads(config.read_text(encoding="utf-8-sig"))
    baseline = {"name": "menu", "environment": "test-renderer", "width": 1, "height": 1}
    settings["profiles"]["desktop"]["test"] = {
        "type": "visual", "executable": shutil.which("dotnet"), "arguments": [str(ADAPTER), str(actual)],
        "baseline": baseline,
    }
    runs = folder / "state/runs"

    def call(*args, expected=0):
        config.write_text(json.dumps(settings), encoding="utf-8")
        proc = subprocess.run(["dotnet", CLI, *args], env={**os.environ, "GUA_UPDATE_BASELINES": "1"})
        assert proc.returncode == expected, (args, proc.returncode)

    def compare(reason, files, expected):
        before = set(runs.iterdir()) if runs.exists() else set()
        call("run", "--config", config, "--profile", "desktop", expected=expected)
        directory, = set(runs.iterdir()) - before
        envelope = json.loads((directory / "envelope.json").read_bytes())
        assert envelope["status"] == ("failed" if expected else "passed")
        approved = [a for a in envelope["artifacts"] if a["kind"] == "approved-baseline"]
        assert len(approved) == (0 if reason == "baseline_missing" else 1)
        if approved:
            entry, = approved
            assert hashlib.sha256((directory / entry["path"]).read_bytes()).hexdigest() == entry["sha256"]
        artifacts = {Path(a["path"]).name: directory / a["path"] for a in envelope["artifacts"]
                     if a["kind"] != "approved-baseline"}
        assert set(artifacts) == set(files) | {"comparison.json"}
        assert json.loads(artifacts["comparison.json"].read_bytes())["reason"] == reason
        return directory

    def approve(digest, expected=0):
        call("baseline", "approve", "--config", config, "--profile", "desktop", "--png", actual,
             "--reviewed-sha256", digest, expected=expected)

    compare("baseline_missing", ["actual.png"], 1)
    first = hashlib.sha256(actual.read_bytes()).hexdigest()
    approve("0" * 64, expected=3)
    baseline["width"] = 2
    approve(first, expected=3)
    baseline["width"] = 1
    receipt = folder / "approval.json"
    settings["cloud"] = {"origin": "https://fixture.example", "project": "visual", "runnerId": "fixture"}
    record = {**baseline, "project": "visual", "artifact": "987f1758-39f7-41b1-a592-513454b4289b",
              "approvedBy": "reviewer", "approvedAt": 1, "runId": "capture", "sha256": first}
    def import_record(data, expected):
        receipt.write_text(json.dumps(data), encoding="utf-8")
        call("baseline", "import", "--config", config, "--profile", "desktop", "--png", actual,
             "--approval", receipt, expected=expected)

    for mismatch in [{"project": "another"}, {"environment": "another"}, {"sha256": "0" * 64}]:
        import_record({**record, **mismatch}, 3)
    compare("baseline_missing", ["actual.png"], 1)
    import_record(record, 0)
    compare("matched", ["actual.png"], 0)
    actual.write_bytes(png(90))
    diff_run = compare("pixel_difference", ["actual.png", "expected.png", "diff.png"], 1)
    if options.export_diff_state:
        shutil.copytree(diff_run, options.export_diff_state / "runs" / diff_run.name)
    approve(hashlib.sha256(actual.read_bytes()).hexdigest())
    compare("matched", ["actual.png"], 0)
    baseline["sha256"] = first
    compare("pixel_difference", ["actual.png", "expected.png", "diff.png"], 1)
    baseline["environment"] = "another-renderer"
    compare("baseline_missing", ["actual.png"], 1)

    # A branch-specific import must match the review, even when both PNGs have identical dimensions.
    baseline.update(environment="test-renderer", baselineBranch="main", sha256=first)
    actual.write_bytes(png(10))
    import_record(record, 3)
    commit = "a" * 40
    import_record({**record, "baselineBranch": "main", "sourceCommitSha": commit}, 0)
    branch_run = compare("matched", ["actual.png"], 0)
    point, = json.loads((branch_run / "envelope.json").read_bytes())["visualCheckpoints"]
    assert (point["baselineBranch"], point["baselineSourceCommitSha"], point["baselineSha256"]) == ("main", commit, first)
