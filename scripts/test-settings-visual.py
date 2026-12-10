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

    def run(reason, exit_code):
        before = set(runs.glob("*"))
        assert subprocess.run([*cli, "run", *profile]).returncode == exit_code
        directory, = set(runs.iterdir()) - before
        envelope = json.loads((directory / "envelope.json").read_bytes())
        assert envelope["status"] == ("failed" if exit_code else "passed")
        assert any(a["kind"] == "approved-baseline" for a in envelope["artifacts"]) == (reason != "baseline_missing")
        images = {Path(a["path"]).name: directory / a["path"] for a in envelope["artifacts"]}
        comparison = json.loads(images["comparison.json"].read_bytes())
        assert comparison["reason"] == reason
        assert (comparison["width"], comparison["height"]) == (640, 360)
        for artifact in (a for a in envelope["artifacts"] if a["kind"] == "image"):
            png = (directory / artifact["path"]).read_bytes()
            assert hashlib.sha256(png).hexdigest() == artifact["sha256"]
            pos = 8
            while pos < len(png):
                assert png[pos+4:pos+8] in (b"IHDR", b"IDAT", b"IEND")
                pos += 12 + int.from_bytes(png[pos:pos+4], "big")
            assert pos == len(png)
        if reason == "pixel_difference":
            assert comparison["differentPixels"] > 0 and images["diff.png"].is_file()
            assert images["expected.png"].is_file()
        return images["actual.png"]

    actual = run("baseline_missing", 1)
    subprocess.run([*cli, "baseline", "approve", *profile, "--png", actual,
                    "--reviewed-sha256", hashlib.sha256(actual.read_bytes()).hexdigest()], check=True)
    run("matched", 0)
    settings = json.loads(config.read_text(encoding="utf-8-sig"))
    settings["profiles"]["desktop"]["gameArguments"].append("--changed")
    config.write_text(json.dumps(settings), encoding="utf-8")
    run("pixel_difference", 1)
