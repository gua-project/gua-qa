"""Exercise the mock receiver with a real, numbered VFR MP4. No Cloud account required."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser()
parser.add_argument("--export", type=Path, help="New directory for synthetic request bodies and shared files")
parser.add_argument("--handoff", type=Path, help="Also decode a local Playtest QA export with a mock AI provider")
args = parser.parse_args()


def verify(folder):
    source = folder / "numbered.mp4"
    # A 3x5 bitmap font keeps the fixture independent of desktop fonts and fontconfig.
    digits = ["111101101101111", "010110010010111", "111001111100111", "111001111001111"]
    data = bytes(245 if 20 <= x < 44 and 4 <= y < 44 and digit[(y-4)//8 * 3 + (x-20)//8] == "1" else 16
                 for digit in digits for y in range(48) for x in range(64))
    subprocess.run([
        "ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "gray", "-s", "64x48",
        "-framerate", "25", "-i", "pipe:0", "-vf", "setpts='if(gte(N,2),PTS+1,PTS)'",
        "-fps_mode", "vfr", "-pix_fmt", "yuv420p", "-bf", "0",
        "-c:v", "libx264", "-video_track_timescale", "1000", "-movflags", "+faststart", source
    ], input=data, check=True)
    env = {**os.environ, "GUA_QA_VFR_FIXTURE": str(folder)}
    if args.handoff:
        env["GUA_QA_PLAYTEST_HANDOFF"] = str(args.handoff.resolve(strict=True))
    else:
        env.pop("GUA_QA_PLAYTEST_HANDOFF", None)
    subprocess.run(["dotnet", "test", "tests/Gua.Cloud.Client.Tests", "-c", "Release", "--no-build",
                    "--filter", "FullyQualifiedName~PlaytestVfrRoundTrip"], cwd=ROOT, check=True,
                   env=env)
    if args.handoff:
        print("Verified Playtest handoff, decoded samples and scene coverage with a mock provider.")
    received = folder / "received.mp4"
    assert received.read_bytes() == source.read_bytes()

    def load(name):
        return json.loads((folder / (name + ".json")).read_bytes())

    association = load("association")
    summary = load("summary")
    timeline = load("timeline")
    assert timeline["video"] == association["video"]
    assert summary["recording"]["videoSha256"] == timeline["video"]["sha256"]
    for name in ("runId", "scenarioId", "definitionVersion", "scenarioSha256", "buildId"):
        assert summary[name] == timeline[name]
    for kind in ("video", "timeline"):
        entry = association[kind]
        path = received if kind == "video" else folder / "timeline.json"
        assert path.stat().st_size == entry["bytes"]
        assert hashlib.sha256(path.read_bytes()).hexdigest() == entry["sha256"]
    probe = json.loads(subprocess.check_output([
        "ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
        "stream=width,height,time_base:frame=pts", "-of", "json", received
    ]))
    stream, = probe["streams"]
    assert stream["time_base"] == "1/1000"
    assert (stream["width"], stream["height"]) == (timeline["width"], timeline["height"])
    frames = timeline["frames"]
    assert [f["pts"] for f in probe["frames"]] == [f["ptsUs"] / 1000 for f in frames] == [f["mediaUs"] / 1000 for f in frames] == [0, 40, 120, 160]
    assert [f["frame"] for f in frames] == list(range(4))
    decoded = subprocess.check_output(["ffmpeg", "-v", "error", "-i", received, "-fps_mode", "passthrough",
                                       "-pix_fmt", "gray", "-f", "rawvideo", "pipe:1"])
    assert len(decoded) == len(data) and all((a > 128) == (b > 128) for a, b in zip(decoded, data))
    assert frames[2]["runUs"] is None
    action, state, event = timeline["observations"]
    assert action["name"] == "open-menu" and action["runUs"] - frames[1]["runUs"] == -1400
    assert state["name"] == "menuOpen" and state["value"] and state["runUs"] - frames[1]["runUs"] == 500
    print("Verified VFR frame 1 (PTS 40/1000), action -1400 us, state +500 us and missing clock on frame 2.")


if args.export:
    destination = args.export.resolve()
    destination.mkdir(parents=True, exist_ok=False)
    verify(destination)
else:
    with tempfile.TemporaryDirectory(prefix="qa-vfr-") as tmp:
        verify(Path(tmp))
