"""Submit one published stable Gua QA release through link1345/winget-pkgs using gh."""
import base64
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from zipfile import ZipFile

upstream = "microsoft/winget-pkgs"
fork = "link1345/winget-pkgs"
source = "gua-project/gua-qa"
package = "GuaProject.GuaQA"


def gh(*args, data=None):
    return subprocess.run(["gh", *args], input=data, text=True, encoding="utf-8",
                          check=True, stdout=subprocess.PIPE).stdout


def api(path, body=None):
    args = ["api", path]
    if body is not None:
        args += ["--method", "POST", "--input", "-"]
    return json.loads(gh(*args, data=json.dumps(body) if body is not None else None))


def main(version):
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", version):
        raise SystemExit("Expected a stable X.Y.Z version")
    tag = f"gua-qa-v{version}"
    release = api(f"repos/{source}/releases/tags/{tag}")
    if release["draft"] or release["prerelease"]:
        raise SystemExit("Expected a published stable release")
    assets = {item["name"]: item for item in release["assets"]}
    path = f"manifests/g/GuaProject/GuaQA/{version}"
    branch = f"gua-qa-{version}"
    with tempfile.TemporaryDirectory() as tmp:
        gh("release", "download", tag, "-R", source, "-p", "winget-manifests.zip", "-D", tmp)
        archive = Path(tmp, "winget-manifests.zip")
        if "sha256:" + hashlib.sha256(archive.read_bytes()).hexdigest() != assets[archive.name]["digest"]:
            raise SystemExit("Manifest archive checksum mismatch")
        files = {}
        with ZipFile(archive) as z:
            for suffix in (".yaml", ".installer.yaml", ".locale.en-US.yaml"):
                name = f"{path}/{package}{suffix}"
                files[name] = z.read(name).decode("utf-8")
        exe = assets["gua-qa.exe"]
        installer = files[f"{path}/{package}.installer.yaml"]
        if (f'    InstallerUrl: {exe["browser_download_url"]}' not in installer.splitlines()
                or f'    InstallerSha256: {exe["digest"].removeprefix("sha256:").upper()}' not in installer.splitlines()):
            raise SystemExit("Installer manifest does not match the published executable")

        parent = api(f"repos/{fork}")["parent"]["full_name"]
        if parent.lower() != upstream.lower():
            raise SystemExit(f"Unexpected fork parent: {parent}")
        base = api(f"repos/{upstream}/commits/master")
        # Prefix lookups return an empty array for missing refs. Never overwrite a maintainer's branch.
        refs = api(f"repos/{fork}/git/matching-refs/heads/{branch}")
        if any(ref["ref"] == f"refs/heads/{branch}" for ref in refs):
            for name, content in files.items():
                remote = api(f"repos/{fork}/contents/{name}?ref={branch}")
                if base64.b64decode(remote["content"]).decode("utf-8") != content:
                    raise SystemExit(f"Existing branch differs: {name}")
        else:
            tree = api(f"repos/{fork}/git/trees", {
                "base_tree": base["commit"]["tree"]["sha"],
                "tree": [{"path": name, "mode": "100644", "type": "blob", "content": content}
                         for name, content in files.items()]})
            commit = api(f"repos/{fork}/git/commits", {"message": f"New version: {package} version {version}",
                         "tree": tree["sha"], "parents": [base["sha"]]})
            api(f"repos/{fork}/git/refs", {"ref": f"refs/heads/{branch}", "sha": commit["sha"]})

        prs = api(f"repos/{upstream}/pulls?state=all&head=link1345:{branch}&base=master")
        if prs:
            print(prs[0]["html_url"])
            if prs[0]["state"] == "closed" and not prs[0]["merged_at"]:
                raise SystemExit("The submission was closed without merging; review it before retrying.")
            return
        body = Path(tmp, "body.md")
        body.write_text(f"Release and installer for {package} {version}: {release['html_url']}\n", encoding="utf-8")
        print(gh("pr", "create", "--repo", upstream, "--base", "master", "--head", f"link1345:{branch}",
                 "--title", f"New version: {package} version {version}", "--body-file", str(body)).strip())


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python scripts/submit-winget.py X.Y.Z")
    main(sys.argv[1])
