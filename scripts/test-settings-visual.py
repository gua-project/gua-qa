"""Run the real-renderer sample in disposable local state (requires a desktop)."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile

root = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser()
parser.add_argument("--godot", required=True)
parser.add_argument("--addon", required=True)
parser.add_argument("--port", type=int, default=18765)
args = parser.parse_args()
cli = ["dotnet", root / "src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll"]

with tempfile.TemporaryDirectory(prefix="settings-visual-") as temp:
    folder = Path(temp)
    config = folder / "gua-qa.json"
    subprocess.run(["pwsh", "-NoProfile", "-File", root / "examples/SettingsVisual/New-Profile.ps1",
                    "-Directory", folder, "-Godot", args.godot, "-GuaAddon", args.addon,
                    "-Port", str(args.port)], check=True)
    profile = ["--config", config, "--profile", "desktop"]
    runs = folder / "state/runs"

    def run(reasons, exit_code):
        before = set(runs.glob("*"))
        assert subprocess.run([*cli, "run", *profile]).returncode == exit_code
        directory, = set(runs.iterdir()) - before
        envelope = json.loads((directory / "envelope.json").read_bytes())
        assert envelope["status"] == ("failed" if exit_code else "passed")
        points = envelope["visualCheckpoints"]
        assert [p["id"] for p in points] == ["title", "settings-open", "pause-menu"]
        assert [p["reason"] for p in points] == reasons, points
        if "pixel_difference" in reasons:
            middle = points[1]
            assert middle["differentPixels"] > 0 and middle["baselineSha256"]
            assert {"actual.png", "expected.png", "diff.png"} <= {Path(a["path"]).name for a in middle["artifacts"]}
        for artifact in (a for a in envelope["artifacts"] if a["kind"] == "image"):
            png = (directory / artifact["path"]).read_bytes()
            assert hashlib.sha256(png).hexdigest() == artifact["sha256"]
            pos = 8
            while pos < len(png):
                assert png[pos+4:pos+8] in (b"IHDR", b"IDAT", b"IEND")
                pos += 12 + int.from_bytes(png[pos:pos+4], "big")
            assert pos == len(png)
        return envelope

    first = run(["baseline_missing"] * 3, 1)
    title_image = next(a for a in first["visualCheckpoints"][0]["artifacts"] if a["path"].endswith("/actual.png"))
    assert subprocess.run([*cli, "baseline", "approve", *profile, "--run", first["runId"],
                           "--checkpoint", "settings-open", "--reviewed-sha256", title_image["sha256"]]).returncode == 3
    for pt in first["visualCheckpoints"]:
        actual, = [a for a in pt["artifacts"] if a["path"].endswith("/actual.png")]
        subprocess.run([*cli, "baseline", "approve", *profile, "--run", first["runId"], "--checkpoint", pt["id"],
                        "--reviewed-sha256", actual["sha256"]], check=True)
    run(["matched"] * 3, 0)
    settings = json.loads(config.read_text(encoding="utf-8-sig"))
    settings["profiles"]["desktop"]["gameArguments"].append("--changed")
    config.write_text(json.dumps(settings), encoding="utf-8")
    run(["matched", "pixel_difference", "matched"], 1)
    # The original images were approved without a branch. Neither target may inherit them.
    scenario = settings["profiles"]["desktop"]["test"]["scenario"]
    for branch in ("main", "release/1.x"):
        scenario["baselineBranch"] = branch
        config.write_text(json.dumps(settings), encoding="utf-8")
        missing = run(["baseline_missing"] * 3, 1)
        for point in missing["visualCheckpoints"]:
            assert point["baselineBranch"] == branch and point["baselineFailure"] == "unapproved"
            actual, = [a for a in point["artifacts"] if a["path"].endswith("/actual.png")]
            subprocess.run([*cli, "baseline", "approve", *profile, "--run", missing["runId"], "--checkpoint",
                            point["id"], "--reviewed-sha256", actual["sha256"]], check=True)
        run(["matched"] * 3, 0)
        if branch == "main":
            settings["profiles"]["desktop"]["gameArguments"].remove("--changed")
    scenario["baselineBranch"] = "main"
    config.write_text(json.dumps(settings), encoding="utf-8")
    run(["matched", "pixel_difference", "matched"], 1)
    scenario["baselineBranch"] = "release/1.x"
    settings["profiles"]["desktop"]["gameArguments"].append("--blocked")
    config.write_text(json.dumps(settings), encoding="utf-8")
    run(["matched", "unreachable", "not_run"], 1)
