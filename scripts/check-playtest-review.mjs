// Only used by test-local-worker.mjs with a reviewed live.star sample and disposable bindings.
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { pathToFileURL } from "node:url";

// Compare the rendered player with an independent decode of the original MP4.
// Sample an RGB grid and allow small differences in YUV conversion between decoders.
async function checkPixels(page, movie, frame, width, height) {
  const rgb = execFileSync("ffmpeg", ["-v", "error", "-nostdin", "-i", movie,
    "-vf", "select=eq(n\\," + frame + ")", "-frames:v", "1", "-pix_fmt", "rgb24", "-f", "rawvideo", "-"],
    { maxBuffer: width * height * 3 + 1024, windowsHide: true });
  assert.equal(rgb.length, width * height * 3);
  const actual = await page.locator('canvas[aria-label="Original recording"]').evaluate(canvas => {
    const { width, height } = canvas;
    const pixels = canvas.getContext("2d").getImageData(0, 0, width, height).data;
    const samples = [];
    for (let y = 4; y < height; y += 8)
      for (let x = 4; x < width; x += 8) {
        const i = 4 * (y * width + x);
        samples.push(pixels[i], pixels[i + 1], pixels[i + 2]);
      }
    return { width, height, samples };
  });
  assert.equal(actual.width, width);
  assert.equal(actual.height, height);
  let error = 0, count = 0;
  for (let y = 4; y < height; y += 8)
    for (let x = 4; x < width; x += 8)
      for (let c = 0; c < 3; c++)
        error += Math.abs(rgb[3 * (y * width + x) + c] - actual.samples[count++]);
  assert(error / count < 4, "Frame " + frame + " mean RGB error " + error / count);
}

export async function verifyPlaytest({ cloud, handoff, progressFile, worker, origin, org, project, session, member, link, browser }) {
  const { details } = JSON.parse(readFileSync(handoff, "utf8"));
  const id = details.runId;
  assert.match(id, /^[a-f0-9]{32}$/);
  const local = file => JSON.parse(readFileSync(join(dirname(handoff), id, file), "utf8"));
  const index = local("video/timeline.json");
  const actions = local("video/actions.json").entries;
  const states = local("video/states.json").entries;
  const root = origin + "/api/v1/projects/" + project.id;
  const review = root + "/reviews/" + id;
  const download = async url => {
    assert.equal((await worker.fetch(url)).status, 401);
    const response = await worker.fetch(url, { headers: member });
    assert.equal(response.status, 200);
    return Buffer.from(await response.arrayBuffer());
  };
  if (progressFile) {
    const { playtestProgress } = JSON.parse(readFileSync(progressFile, "utf8")).details;
    assert.match(playtestProgress.runId, /^[a-f0-9]{32}$/);
    const plain = JSON.parse(await download(root + "/reviews/" + playtestProgress.runId));
    assert.deepEqual(plain.playtestProgress, playtestProgress);
    assert.equal(plain.media, "legacy");
    assert.equal(plain.video, undefined);
    console.log("Verified approved progress without a recording", playtestProgress.runId);
  }
  const detail = JSON.parse(await download(review));
  assert.equal(detail.media, "ready");
  assert.equal(detail.run.result, local("result.json").status);
  assert.deepEqual(detail.playtestProgress, details.playtestProgress);
  assert.equal(detail.video.artifact, link.video.id);
  assert.deepEqual(detail.video.timeline, link.timeline);
  const raw = await download(review + "/timeline");
  assert.equal(createHash("sha256").update(raw).digest("hex"), link.timeline.sha256);
  const timeline = JSON.parse(raw);
  assert.deepEqual(timeline.video, link.video);
  const movie = join(dirname(handoff), id, "video/movie.mp4");
  assert.deepEqual(await download(root + "/artifacts/" + link.video.id), readFileSync(movie));
  assert.deepEqual(timeline.frames, index.frames.map(({ number, pts, runUs }) => {
    const ptsUs = Math.round(pts * index.timeBaseNumerator * 1e6 / index.timeBaseDenominator);
    return { frame: number, ptsUs, mediaUs: ptsUs, runUs };
  }));
  const expected = [
    ...actions.map(({ kind, name, runUs }) => ({ kind, name, runUs })),
    ...states.flatMap(({ runUs, values }) => Object.entries(values).map(([name, value]) => ({ kind: "state", name, runUs, value }))),
    ...details.playtestProgress.checkpoints.flatMap(p => p.reaches.map(({ runUs, syncKey }) => ({
      kind: "checkpoint", name: p.id, runUs, ...(syncKey ? { syncKey } : {})
    }))),
  ].sort((a, b) => a.runUs - b.runUs);
  assert.deepEqual(timeline.observations, expected);
  const { observationsAt } = await import(pathToFileURL(join(cloud, "cloud/review-timeline.ts")).href);
  const checks = [];
  for (const action of actions.filter(a => a.kind === "action")) {
    const n = index.frames.findLastIndex(f => f.runUs !== null && f.runUs <= action.runUs);
    if (n < 0 || index.frames[n].runUs !== action.runUs && (!index.frames[n + 1]?.runUs || index.frames[n + 1].gapBefore))
      continue; // Do not infer a frame for an action after a capture failure.
    const frame = timeline.frames[n];
    const { entries } = observationsAt(timeline.observations, frame);
    const input = entries.find(e => e.kind === "action" && e.name === action.name && e.runUs === action.runUs);
    assert.equal(input.deltaUs, action.runUs - frame.runUs);
    const target = action.name.split(".")[1];
    const state = entries.findLast(e => e.kind === "state" && e.name === target + ".visible" && e.deltaUs <= 0);
    assert(state && state.value === true);
    assert.equal(state.deltaUs, state.runUs - frame.runUs);
    assert(states.some(s => s.runUs === state.runUs && s.values[state.name] === state.value));
    checks.push({ frame, input, state, points: entries.filter(e => e.kind === "checkpoint") });
  }
  if (local("completion.json").video.state === "Saved") assert.equal(checks.length, 3);
  else assert(checks.length < 3 && expected.some(o => o.kind === "checkpoint" && o.runUs > timeline.frames.at(-1).runUs && !o.syncKey));
  console.log("Matched Playtest recording, timeline and approved occurrences", id, timeline.frames.length, "frames",
    checks.map(c => [c.frame.frame, c.input.name, c.input.deltaUs, c.state.name, c.state.deltaUs]));
  if (!browser) return;

  const { chromium } = createRequire(join(cloud, "package.json"))("playwright-core");
  const executablePath = process.env.GUA_QA_BROWSER ?? (process.platform === "win32" ?
    join(process.env["ProgramFiles(x86)"], "Microsoft/Edge/Application/msedge.exe") : undefined);
  const app = await chromium.launch({ executablePath });
  try {
    const context = await app.newContext({ ignoreHTTPSErrors: true, serviceWorkers: "block", locale: "en-US" });
    await context.route("**/*", route => route.request().url().startsWith(origin + "/") ? route.continue() : route.abort());
    await context.addCookies([{ name: "__Host-gua_session", value: session, url: origin, secure: true, httpOnly: true }]);
    const page = await context.newPage();
    page.setDefaultTimeout(15000);
    await page.goto(origin + "/logs/" + org.id + "/" + project.id + "/Review/" + id + "/?gua-lang=en");
    for (const { frame, input, state, points } of checks) {
      await page.locator(".review-scrub").evaluate((slider, n) => {
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value").set.call(slider, String(n));
        slider.dispatchEvent(new Event("input", { bubbles: true }));
      }, frame.frame);
      await page.waitForFunction(n => document.querySelector(".frame-stamp")?.textContent.startsWith("#" + n + " "), frame.frame);
      await checkPixels(page, movie, frame.frame, index.width, index.height);
      const rows = await page.locator(".review-observations li").allTextContents();
      for (const entry of [input, state, ...points]) {
        const ms = (entry.deltaUs > 0 ? "+" : "") + (entry.deltaUs / 1000).toLocaleString("en-US", { maximumFractionDigits: 3 }) + " ms";
        const label = entry.kind === "state" ? "Game State" + entry.name + " = " + entry.value : entry.kind + entry.name;
        assert(rows.includes(ms + label), "Missing frame observation " + ms + label);
      }
    }
    assert(checks.length > 0);
    console.log("Verified Cloud seeks, decoded RGB samples and observation offsets in", app.version());
  } finally { await app.close(); }
}
