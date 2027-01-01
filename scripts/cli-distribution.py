"""Generate WinGet manifests and a Homebrew formula from the exact release binaries."""
import hashlib
from pathlib import Path
import re
import sys

version, directory = sys.argv[1:]
if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", version):
    raise SystemExit("OS packages require a stable X.Y.Z version")
assets = Path(directory)
base = f"https://github.com/gua-project/gua-qa/releases/download/gua-qa-v{version}"
package = "GuaProject.GuaQA"
schema = "1.28.0"


def digest(name):
    with (assets / name).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def manifest(kind, suffix, content):
    header = f"# yaml-language-server: $schema=https://aka.ms/winget-manifest.{kind}.{schema}.schema.json"
    target = assets / "winget" / "manifests" / "g" / "GuaProject" / "GuaQA" / version
    target.mkdir(parents=True, exist_ok=True)
    (target / f"{package}{suffix}.yaml").write_text(
        f"{header}\nPackageIdentifier: {package}\nPackageVersion: '{version}'\n{content}\n"
        f"ManifestType: {kind}\nManifestVersion: {schema}\n", encoding="utf-8")


manifest("version", "", "DefaultLocale: en-US")
manifest("defaultLocale", ".locale.en-US", """PackageLocale: en-US
Publisher: Gua Project
PackageName: Gua QA
License: MIT
LicenseUrl: https://github.com/gua-project/gua-qa/blob/main/LICENSE
PackageUrl: https://github.com/gua-project/gua-qa
ShortDescription: Run game UI and visual tests locally or with Gua Cloud.""")
manifest("installer", ".installer", f"""InstallerType: portable
Commands:
  - gua-qa
Installers:
  - Architecture: x64
    InstallerUrl: {base}/gua-qa.exe
    InstallerSha256: {digest("gua-qa.exe").upper()}""")

formula = f'''class GuaQa < Formula
  desc "Run game UI and visual tests locally or with Gua Cloud"
  homepage "https://github.com/gua-project/gua-qa"
  version "{version}"
  license "MIT"

  on_macos do
    if Hardware::CPU.arm?
      url "{base}/gua-qa-osx-arm64.tar.gz"
      sha256 "{digest("gua-qa-osx-arm64.tar.gz")}"
    else
      url "{base}/gua-qa-osx-x64.tar.gz"
      sha256 "{digest("gua-qa-osx-x64.tar.gz")}"
    end
  end

  depends_on :macos

  def install
    bin.install "gua-qa"
  end

  test do
    assert_match version.to_s, shell_output("#{{bin}}/gua-qa --version")
  end
end
'''
(assets / "gua-qa.rb").write_text(formula, encoding="utf-8")
