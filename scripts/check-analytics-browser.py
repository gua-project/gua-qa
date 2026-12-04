"""Review generated QA results in the disposable loopback Worker opened by test-local-worker.mjs."""
import hashlib
import json
import os
from pathlib import Path
import sys
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright

fixture = json.load(sys.stdin)
origin = fixture["origin"]
assert urlsplit(origin).hostname == "127.0.0.1" and urlsplit(origin).scheme == "https"
with sync_playwright() as driver:
    # Windows machines already have Edge. Other hosts can supply their installed Chromium.
    executable = os.getenv("GUA_QA_BROWSER")
    if not executable and os.name == "nt":
        executable = str(Path(os.environ["ProgramFiles(x86)"]) / "Microsoft/Edge/Application/msedge.exe")
    browser = driver.chromium.launch(executable_path=executable)
    context = browser.new_context(ignore_https_errors=True, service_workers="block")
    context.route("**/*", lambda route: route.continue_() if route.request.url.startswith(origin + "/") else route.abort())
    context.add_cookies([{"name": "__Host-gua_session", "value": fixture["session"], "url": origin,
                          "secure": True, "httpOnly": True}])
    page = context.new_page()
    page.goto(origin)
    page.get_by_text("UI · ui · Passed", exact=True).wait_for()
    visual = page.locator("details").filter(has=page.get_by_text("VISUAL · visual · Failed", exact=True))
    visual.locator("summary").click()
    visual.get_by_text("Run " + fixture["runId"], exact=False).wait_for()
    visual.get_by_text("コミット 未確認", exact=False).wait_for()
    visual.get_by_role("button", name="確認済み画像を表示").click()
    with page.expect_download() as download:
        visual.get_by_role("link", name=fixture["diff"]["id"], exact=True).click()
    assert hashlib.sha256(Path(download.value.path()).read_bytes()).hexdigest() == fixture["diff"]["sha256"]
    page.get_by_text("基準画像のレビュー", exact=True).click()
    page.get_by_label("実測画像の成果物 ID").fill(fixture["source"]["artifact"])
    page.get_by_role("button", name="画像を表示", exact=True).click()
    page.get_by_alt_text("承認対象の実測画像").wait_for()
    page.get_by_label("基準画像名").fill("menu")
    page.get_by_label("環境名").fill("test-renderer")
    page.get_by_role("button", name="この画像を基準として承認").click()
    with page.expect_download() as approval:
        page.get_by_role("link", name="現在の承認記録を保存").click()
    receipt = json.loads(Path(approval.value.path()).read_bytes())
    assert receipt["runId"] == fixture["runId"] and receipt["sha256"] == fixture["source"]["sha256"]
    browser.close()
print("Verified browser history, diff download, actual image preview and approval receipt.")
