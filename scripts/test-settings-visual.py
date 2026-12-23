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
parser.add_argument("--components", action="store_true", help="Include the menu and normal/disabled buttons")
parser.add_argument("--export", type=Path, help="New directory for the component sample's Run v2 and three Confirm PNGs")
args = parser.parse_args()
if args.export and not args.components:
    parser.error("--export requires --components")
cli = ["dotnet", root / "src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll"]

with tempfile.TemporaryDirectory(prefix="settings-visual-") as temp:
    folder = Path(temp)
    config = folder / "gua-qa.json"
    subprocess.run(["pwsh", "-NoProfile", "-File", root / "examples/SettingsVisual/New-Profile.ps1",
                    "-Directory", folder, "-Godot", args.godot, "-GuaAddon", args.addon,
                    "-Port", str(args.port), *(["-Components"] if args.components else [])], check=True)
    profile = ["--config", config, "--profile", "desktop"]
    runs = folder / "state/runs"

    ids = ["title", "settings-open", *(["menu", "start", "confirm"] if args.components else []), "pause-menu"]

    def run(reasons, exit_code):
        before = set(runs.glob("*"))
        assert subprocess.run([*cli, "run", *profile]).returncode == exit_code
        directory, = set(runs.iterdir()) - before
        envelope = json.loads((directory / "envelope.json").read_bytes())
        assert envelope["status"] == ("failed" if exit_code else "passed")
        points = envelope["visualCheckpoints"]
        assert [p["id"] for p in points] == ids
        assert [p["reason"] for p in points] == reasons, points
        for middle in (p for p in points if p["reason"] == "pixel_difference"):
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

    first = run(["baseline_missing"] * len(ids), 1)
    title_image = next(a for a in first["visualCheckpoints"][0]["artifacts"] if a["path"].endswith("/actual.png"))
    assert subprocess.run([*cli, "baseline", "approve", *profile, "--run", first["runId"],
                           "--checkpoint", "settings-open", "--reviewed-sha256", title_image["sha256"]]).returncode == 3
    for pt in first["visualCheckpoints"]:
        actual, = [a for a in pt["artifacts"] if a["path"].endswith("/actual.png")]
        subprocess.run([*cli, "baseline", "approve", *profile, "--run", first["runId"], "--checkpoint", pt["id"],
                        "--reviewed-sha256", actual["sha256"]], check=True)
    matched = run(["matched"] * len(ids), 0)
    if not args.components:
        assert all("component" not in p and "images" not in p for p in matched["visualCheckpoints"])
    settings = json.loads(config.read_text(encoding="utf-8-sig"))
    if args.components:
        menu, start, confirm = first["visualCheckpoints"][2:5]
        for point, rect in zip((menu, start, confirm), [(80, 60, 480, 240), (112, 160, 160, 40), (320, 160, 160, 40)]):
            x, y, w, h = rect
            assert point["component"]["crop"] == {"x": x, "y": y, "width": w, "height": h}
            actual = point["images"]["actual"]
            png = (runs / first["runId"] / actual["path"]).read_bytes()
            assert int.from_bytes(png[16:20], "big") == w and int.from_bytes(png[20:24], "big") == h
        desktop = settings["profiles"]["desktop"]
        def variation(flag, reasons):
            desktop["gameArguments"].append(flag)
            config.write_text(json.dumps(settings), encoding="utf-8")
            desktop["gameArguments"].pop()
            return run(reasons, 1)
        diff, same = "pixel_difference", "matched"
        variation("--background", [diff, diff, same, same, same, diff])
        changed = variation("--overflow", [same, diff, diff, same, diff, same])
        checkpoint = changed["visualCheckpoints"][4]
        assert set(checkpoint["images"]) == {"actual", "expected", "diff"}
        assert checkpoint["images"]["expected"]["sha256"] == checkpoint["baselineSha256"]
        run_id = changed["runId"]
        submission = json.loads((folder / "state/run-outbox" / (run_id + ".json")).read_bytes())["Body"]
        assert submission["visualCheckpoints"][4]["component"] == checkpoint["component"]
        assert all("images" not in p and "artifacts" not in p for p in submission["visualCheckpoints"])
        assert not submission["artifacts"]
        if args.export:
            args.export.mkdir(parents=True, exist_ok=False)
            (args.export / "visual-run.json").write_text(json.dumps(submission, indent=2), encoding="utf-8")
            for role, ref in checkpoint["images"].items():
                data = (runs / run_id / ref["path"]).read_bytes()
                assert hashlib.sha256(data).hexdigest() == ref["sha256"]
                (args.export / (role + ".png")).write_bytes(data)
        failure = variation("--enabled", [same, diff, diff, same, "capture_failed", "not_run"])
        invalid = failure["visualCheckpoints"][4]
        assert invalid["component"]["failure"] == "target_state_mismatch"
        assert all(a["kind"] != "image" for a in invalid["artifacts"])
        # Stable geometry alone is insufficient. The moving label also lies
        # within the menu, the first component in the plan.
        unstable = variation("--animate-confirm", [same, diff, "capture_failed", "not_run", "not_run", "not_run"])
        menu = unstable["visualCheckpoints"][2]
        assert menu["component"]["failure"] == "target_unstable" and "images" not in menu
        assert not list((runs / unstable["runId"] / "visual/check-menu").rglob("*.png"))
        desktop["test"]["scenario"]["checkpoints"][4]["target"]["state"] = "normal"
        config.write_text(json.dumps(settings), encoding="utf-8")
        assert subprocess.run([*cli, "baseline", "approve", *profile, "--run", first["runId"],
                               "--checkpoint", "confirm", "--reviewed-sha256", confirm["images"]["actual"]["sha256"]]).returncode == 3
        variation("--enabled", [same, diff, diff, same, "baseline_missing", same])
        raise SystemExit(0)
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
