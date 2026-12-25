"""Exercise local approval and real Gua.Testing.Visual comparisons in disposable Runner state."""
import argparse
import hashlib
from html.parser import HTMLParser
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
from urllib.parse import unquote
import zlib

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll"
ADAPTER = ROOT / "tests/fixtures/BaselineAdapter/bin/Release/net10.0/BaselineAdapter.dll"


class ReviewImages(HTMLParser):
    def __init__(self):
        super().__init__()
        self.paths = []

    def handle_starttag(self, tag, attrs):
        assert tag not in ("script", "form", "iframe", "base")
        for key, value in attrs:
            if key in ("src", "href"):
                assert value.startswith(("./", "#"))
            if tag == "img" and key == "src":
                self.paths.append(unquote(value[2:]))


def png(gray, *extra):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    header = struct.pack(">IIBBBBB", 1 + len(extra), 1, 8, 0, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
            + chunk(b"IDAT", zlib.compress(bytes([0, gray, *extra]))) + chunk(b"IEND", b""))


parser = argparse.ArgumentParser()
parser.add_argument("--export-diff-state", type=Path, help="Copy one synthetic failed Run for the local Cloud fixture")
parser.add_argument("--export-component-state", type=Path, help="Copy the mixed Run and its unsent QA snapshot")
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
        assert not (directory / "visual-review.html").exists()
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
    matched_run = compare("matched", ["actual.png"], 0)
    actual.write_bytes(png(90))
    diff_run = compare("pixel_difference", ["actual.png", "expected.png", "diff.png"], 1)
    pair = json.loads(subprocess.check_output(["dotnet", CLI, "analyze", "--run", diff_run.name,
                                               "--compare", matched_run.name, "--config", config]))
    assert pair["plan"]["estimate"]["images"] == 2 and pair["plan"]["estimate"]["pairedRequests"] == 1
    side = pair["plan"]["target"]
    assert {side["media"][i]["role"] for i in side["excludedImages"]} == {"expected", "diff"}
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

    # Drive a mixed full-screen/component Run through the same crop code as the live adapter.
    test = settings["profiles"]["desktop"]["test"]
    del test["baseline"]
    target = {"id": "ok", "state": "disabled", "width": 1, "height": 1}
    test["scenario"] = {"width": 3, "height": 1, "environment": "pc", "checkpoints": [
        {"id": "screen"}, {"id": "button", "target": target}]}

    def mixed(pixels, reasons):
        before = set(runs.iterdir())
        actual.write_bytes(png(*pixels))
        call("run", "--config", config, "--profile", "desktop", expected=int(any(r != "matched" for r in reasons)))
        directory, = set(runs.iterdir()) - before
        points = json.loads((directory / "envelope.json").read_bytes())["visualCheckpoints"]
        assert [p["reason"] for p in points] == reasons, points
        assert "component" not in points[0]
        review = ReviewImages()
        review.feed((directory / "visual-review.html").read_text(encoding="utf-8"))
        assert review.paths == [point["images"][role]["path"] for point in points
                                for role in ("expected", "actual", "diff") if role in point.get("images", {})]
        assert all((directory / path).is_file() for path in review.paths)
        return directory, points

    saved, points = mixed([5, 9, 5], ["baseline_missing"] * 2)
    for p in points:
        call("baseline", "approve", "--config", config, "--profile", "desktop", "--run", saved.name,
             "--checkpoint", p["id"], "--reviewed-sha256", p["images"]["actual"]["sha256"])
    mixed([5, 9, 5], ["matched", "matched"])
    mixed([6, 9, 7], ["pixel_difference", "matched"])
    changed_run, changed = mixed([5, 8, 5], ["pixel_difference", "pixel_difference"])
    assert changed[1]["differentPixels"] == 1 and set(changed[1]["images"]) == {"actual", "expected", "diff"}
    estimate = json.loads(subprocess.check_output(["dotnet", CLI, "analyze", "--run", changed_run.name,
                                                   "--config", config, "--estimate"]))
    assert estimate["status"] == "notAnalyzed" and estimate["plan"]["estimate"]["images"] == 6
    assert {(image["checkpoint"], image["role"], image["sha256"]) for image in estimate["plan"]["target"]["media"]} == {
        (point["id"], role, image["sha256"]) for point in changed for role, image in point["images"].items()}
    assert not (runs.parent / "analysis").exists()
    if options.export_component_state:
        dest = options.export_component_state.resolve()
        dest.mkdir(parents=True, exist_ok=False)
        shutil.copytree(changed_run, dest / "runs" / changed_run.name)
        (dest / "run-outbox").mkdir()
        shutil.copyfile(runs.parent / "run-outbox" / (changed_run.name + ".json"),
                        dest / "run-outbox" / (changed_run.name + ".json"))
        # Preserve this synthetic comparison so the Worker test can import a
        # new button baseline, disconnect and rerun with the same full screen.
        # The hash directory and approval filename can exceed MAX_PATH even
        # when the export root itself is short. Keep ordinary paths in JSON.
        baseline_dir = dest / "baselines"
        if os.name == "nt" and not str(baseline_dir).startswith("\\\\?\\"):
            path = str(baseline_dir)
            baseline_dir = Path("\\\\?\\" + ("UNC\\" + path[2:] if path.startswith("\\\\") else path))
        shutil.copytree(runs.parent / "baselines", baseline_dir)
        shutil.copyfile(actual, dest / "capture.png")
        offline = json.loads(config.read_bytes())
        offline["stateDirectory"] = str(dest)
        offline["profiles"]["desktop"]["test"]["arguments"] = [str(ADAPTER), str(dest / "capture.png")]
        del offline["cloud"]
        (dest / "gua-qa.json").write_text(json.dumps(offline), encoding="utf-8")
    target["state"] = "normal"
    call("baseline", "approve", "--config", config, "--profile", "desktop", "--run", saved.name,
         "--checkpoint", "button", "--reviewed-sha256", points[1]["images"]["actual"]["sha256"], expected=3)
    for node, state, width, reason in [
        ("ok", "normal", 1, "target_state_mismatch"),
        ("missing", "disabled", 1, "target_missing"),
        ("duplicate", "disabled", 1, "target_ambiguous"),
        ("hidden", "disabled", 1, "target_hidden"),
        ("outside", "disabled", 1, "target_out_of_bounds"),
        ("ok", "disabled", 2, "target_size_mismatch"),
    ]:
        target.update(id=node, state=state, width=width)
        failed, invalid = mixed([5, 9, 5], ["matched", "capture_failed"])
        point = invalid[1]
        assert point["component"]["failure"] == reason and point["component"]["target"] == target
        assert "images" not in point and "crop" not in point["component"]
        assert reason in (failed / "visual-review.html").read_text(encoding="utf-8")
        assert not list((failed / "visual/check-button").rglob("*.png"))
        body = json.loads((runs.parent / "run-outbox" / (failed.name + ".json")).read_bytes())["Body"]
        assert not body["artifacts"] and body["visualCheckpoints"][1]["component"] == point["component"]
        assert all("images" not in p and "artifacts" not in p for p in body["visualCheckpoints"])
