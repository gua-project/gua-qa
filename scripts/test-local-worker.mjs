// Runs against a disposable local Wrangler/D1 instance. The test applies migrations, seeds
// one temporary member/session and creates its own project, runner and job through the API.
// No production binding, stored runner credential or system trust-store change is used.
import assert from "node:assert/strict";
import { execFileSync, spawn } from "node:child_process";
import { createHash, randomUUID, X509Certificate } from "node:crypto";
import { once } from "node:events";
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:https";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const browserReview = process.argv.slice(4).includes("--browser");
function inputFile(flag) {
  const at = process.argv.indexOf(flag, 4);
  if (at < 0) return null;
  assert(process.argv[at + 1] && !process.argv[at + 1].startsWith("--"), "Missing file for " + flag);
  return resolve(process.argv[at + 1]);
}
const handoff = inputFile("--playtest");
const progressFile = inputFile("--playtest-progress");
const recordingLinks = [];
const reviewBrowser = process.argv.slice(4).includes("--playtest-browser");
if (reviewBrowser || progressFile) assert(handoff, "Supply --playtest with the approved recording");
const verifyAnalysis = process.argv.slice(4).includes("--analysis");
let checkedDenial = false;
const cloud = resolve(process.argv[2]);
const openssl = process.argv[3] ?? "openssl";
const qa = fileURLToPath(new URL("../", import.meta.url));
const dir = mkdtempSync(join(tmpdir(), "gua-local-worker-"));
process.chdir(cloud);
const config = JSON.parse(readFileSync("wrangler.json"));
const local = config.env?.development ?? config;
const { createTestHarness } = createRequire(join(cloud, "package.json"))("wrangler");
const harness = createTestHarness({ workers: [{ config: { name: "qa-phase1", main: config.main,
  compatibility_date: config.compatibility_date, d1_databases: local.d1_databases, r2_buckets: local.r2_buckets } }] });
const analyses = new Map();
let testing = "job";
const qaV2 = process.argv.slice(4).find(a => ["--v2-ui", "--v2-visual"].includes(a))?.slice(5);
const submissions = new Map();
let server;
try {
  const cert = join(dir, "leaf.pem"), key = join(dir, "leaf.key");
  execFileSync(openssl, ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1", "-subj", "/CN=127.0.0.1",
    "-addext", "subjectAltName=IP:127.0.0.1", "-keyout", key, "-out", cert], { stdio: "ignore" });
  await harness.listen();
  const worker = harness.getWorker();
  await worker.applyD1Migrations("DB");
  const db = (await worker.getEnv()).DB;
  server = createServer({ cert: readFileSync(cert), key: readFileSync(key) }, async (req, res) => {
    try {
      const path = req.url.split("?")[0];
      if ((browserReview || reviewBrowser) && req.method === "GET" && (path === "/" || path.startsWith("/logs/") ||
          path === "/language.js" || /^\/assets\/[a-zA-Z0-9_-]+\.(js|css)$/.test(path))) {
        const file = path === "/" ? "index.html" : path.startsWith("/logs/") ? "console.html" : path.slice(1);
        const bytes = readFileSync(join(cloud, "dist", file));
        res.writeHead(200, { "Content-Type": file.endsWith(".js") ? "text/javascript" : file.endsWith(".css") ? "text/css" : "text/html; charset=utf-8" });
        res.end(bytes);
        return;
      }
      const body = [];
      for await (const part of req) body.push(part);
      const reply = await worker.fetch(origin + req.url, { method: req.method, headers: req.headers,
        body: body.length ? Buffer.concat(body) : undefined });
      if (testing === "playtest" && verifyAnalysis && req.url.endsWith("/analysis-capabilities") && reply.status === 403 && !checkedDenial) {
        // The first analysis check uses the same free fixture as recording submission.
        // Enable Team only in this disposable D1, then let the client retry its pending analysis.
        await db.prepare("INSERT INTO organization_plans(org,plan,generation) VALUES(?, 'team', 'current')").bind(org.id).run();
        checkedDenial = true;
      }
      if (testing === "playtest" && req.method === "PUT" && req.url.endsWith("/recording") && reply.ok) {
        recordingLinks.push(Buffer.concat(body));
        if (recordingLinks.length === 1) { res.writeHead(502); res.end(); return; }
      }
      if (req.method === "PUT" && req.url.includes("/analyses/") && reply.ok) {
        const bytes = Buffer.concat(body);
        const previous = analyses.get(req.url) ?? [];
        previous.push(bytes);
        analyses.set(req.url, previous);
        if (previous.length === 1) { res.writeHead(502); res.end(); return; }
      }
      if (qaV2 && testing === "job" && req.method === "POST" && req.url.endsWith("/runner/runs") && reply.ok) {
        const bytes = Buffer.concat(body);
        const { runId } = JSON.parse(bytes);
        const previous = submissions.get(runId) ?? [];
        previous.push(bytes);
        submissions.set(runId, previous);
        // Simulate a gateway losing the first successful response after D1 committed.
        if (previous.length === 1) { res.writeHead(502); res.end(); return; }
      }
      res.writeHead(reply.status, Object.fromEntries(reply.headers));
      res.end(Buffer.from(await reply.arrayBuffer()));
    } catch { res.writeHead(502); res.end(); }
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  const origin = "https://127.0.0.1:" + server.address().port;
  const account = randomUUID(), session = randomUUID();
  const digest = s => createHash("sha256").update(s).digest("base64url");
  await db.prepare("INSERT INTO accounts (id, github_id, email) VALUES (?, ?, ?)").bind(account,account,"fixture@example.test").run();
  await db.prepare("INSERT INTO sessions (digest, account_id, expires) VALUES (?, ?, unixepoch()+900)").bind(digest(session),account).run();
  async function post(path, data, auth, status) {
    const r = await worker.fetch(origin + "/api/v1/" + path, { method: "POST", headers: { ...auth, "Content-Type": "application/json" },
      body: JSON.stringify(data) });
    assert.equal(r.status, status, path);
    return r;
  }
  const member = { Cookie: "__Host-gua_session=" + session, Origin: origin, "X-CSRF-Token": digest("csrf:" + session) };
  const org = await (await post("organizations", { name: "QA fixture" }, member, 201)).json();
  const projects = "organizations/" + org.id + "/projects";
  const project = await (await post(projects, { name: "Phase 1" }, member, 201)).json();
  const runner = await (await post(projects + "/" + project.id + "/runners", { name: "phase1" }, member, 201)).json();
  const prefix = "projects/" + project.id + "/runner/";
  const grant = await (await post(prefix + "token?scope=jobs:work", {}, { Authorization: "Bearer " + runner.credential }, 200)).json();
  await post(prefix + "claim", { profileIds: ["phase1"] }, { Authorization: "Bearer " + grant.accessToken }, 204);
  const commitSha = "a".repeat(40);
  const job = await (await post(projects + "/" + project.id + "/jobs", { requestId: randomUUID(), targetRunnerId: runner.id,
    profileId: "phase1", repository: "fixture/game", commitSha }, member, 201)).json();
  const analytics = browserReview || process.argv.slice(4).includes("--analytics");
  const baselines = analytics || process.argv.slice(4).includes("--baselines");
  const visualState = baselines || process.argv.slice(4).includes("--images") ? join(dir, "visual") : null;
  const componentState = process.argv.slice(4).includes("--components") ? join(dir, "components") : null;
  if (visualState || componentState) execFileSync("python", ["scripts/test-visual-baseline.py",
    ...(visualState ? ["--export-diff-state", visualState] : []),
    ...(componentState ? ["--export-component-state", componentState] : [])],
    { cwd: qa, stdio: "inherit" });
  const componentId = componentState && readdirSync(join(componentState, "runs"))[0];
  let analyticsConfig = null;
  if (analytics) {
    const configDir = join(dir, "analytics-config");
    execFileSync("pwsh", ["-NoProfile", "-File", join(qa, "examples/New-LocalProfile.ps1"), "-Directory", configDir,
      "-UiTestAssembly", join(qa, "examples/Gua.UiTests/bin/Release/net10.0/Gua.UiTests.dll")]);
    analyticsConfig = join(configDir, "gua-qa.json");
    const settings = JSON.parse(readFileSync(analyticsConfig, "utf8"));
    const ui = { ...settings.profiles.desktop, output: "cloud" };
    const [seed] = readdirSync(join(visualState, "runs"));
    const seedDir = join(visualState, "runs", seed);
    const actual = JSON.parse(readFileSync(join(seedDir, "envelope.json"), "utf8")).artifacts.find(a => a.path.endsWith("/actual.png"));
    const visual = { ...ui, output: "local", test: { type: "visual", executable: join(settings.productRoot, ui.source.entryPoint),
      arguments: [join(qa, "tests/fixtures/BaselineAdapter/bin/Release/net10.0/BaselineAdapter.dll"), join(seedDir, actual.path)],
      baseline: { name: "menu", environment: "test-renderer", width: 1, height: 1 } } };
    writeFileSync(analyticsConfig, JSON.stringify({ ...settings, stateDirectory: visualState, profiles: { ui, visual },
      cloud: { origin, project: project.id, runnerId: runner.id } }));
  }
  let uiAssembly;
  if (qaV2 === "ui") {
    execFileSync("dotnet", ["build", "examples/Gua.UiTests", "-c", "Release"], { cwd: qa, stdio: "inherit" });
    uiAssembly = join(qa, "examples/Gua.UiTests/bin/Release/net10.0/Gua.UiTests.dll");
  }
  const fixture = join(dir, "registration.json");
  writeFileSync(fixture, JSON.stringify({ Origin: origin, Project: project.id, Runner: runner.id, Registration: runner.credential,
    ComponentState: componentState,
    Job: job.jobId, QaV2: qaV2, UiAssembly: uiAssembly, AnalyticsConfig: analyticsConfig, VerifyLog: process.argv.slice(4).includes("--logs"), VisualState: visualState, VideoPath: join(cloud, "cloud/fixtures/one-frame.mp4"), CertificateSha256: new X509Certificate(readFileSync(cert)).fingerprint256.replaceAll(":", ""), CommitSha: commitSha }),
    { mode: 0o600 });
  const child = spawn("dotnet", ["test", "tests/Gua.Cloud.Client.Tests", "-c", "Release", "--filter", "FullyQualifiedName~LocalWorkerIntegrationTests"],
    { cwd: qa, env: { ...process.env, GUA_QA_WORKER_FIXTURE: fixture }, windowsHide: true, stdio: "inherit" });
  assert.equal((await once(child, "close"))[0], 0);
  if (visualState) {
    const { id, sha256 } = JSON.parse(readFileSync(join(visualState, "image-receipt.json"), "utf8"));
    const url = origin + "/api/v1/projects/" + project.id + "/artifacts/" + id;
    assert.equal((await worker.fetch(url)).status, 401);
    const download = await worker.fetch(url, { headers: member });
    assert.equal(download.status, 200);
    assert.equal(createHash("sha256").update(Buffer.from(await download.arrayBuffer())).digest("hex"), sha256);
    console.log("Verified member download of the reviewed Visual diff.");
  }
  if (baselines) {
    const source = JSON.parse(readFileSync(join(visualState, "actual-receipt.json"), "utf8"));
    const key = { name: "menu", environment: "test-renderer", width: 1, height: 1 };
    const path = "projects/" + project.id + "/baselines";
    const url = origin + "/api/v1/" + path + "/menu/test-renderer/1/1";
    const approval = { ...source, ...key };
    if (analytics) {
      const history = origin + "/api/v1/projects/" + project.id + "/run-history";
      assert.equal((await worker.fetch(history)).status, 401);
      const { items } = await (await worker.fetch(history, { headers: member })).json();
      const ui = items.filter(r => r.testType === "ui");
      const visual = items.filter(r => r.testType === "visual" && r.runId !== componentId);
      assert.equal(ui.length, 1);
      assert.equal(ui[0].status, "passed");
      assert.equal(visual.length, 1);
      assert.equal(visual[0].status, "failed");
      assert.equal(visual[0].commit, null);
      const images = await (await worker.fetch(history + "/" + visual[0].runId + "/images", { headers: member })).json();
      const diff = JSON.parse(readFileSync(join(visualState, "image-receipt.json"), "utf8"));
      assert.deepEqual(images.map(i => i.id).sort(), [diff.id, source.artifact].sort());
      assert.equal(images.find(i => i.id === diff.id).sha256, diff.sha256);
      if (browserReview) {
        const browser = spawn("uv", ["run", "--with", "playwright", "python", "scripts/check-analytics-browser.py"],
          { cwd: qa, stdio: ["pipe", "inherit", "inherit"], windowsHide: true });
        browser.stdin.end(JSON.stringify({ origin, session, diff, source, runId: visual[0].runId }));
        assert.equal((await once(browser, "close"))[0], 0);
      }
      console.log("Verified UI and Visual external run history, unknown commit and correlated diff.");
    }
    await post(path, approval, {}, 401);
    await post(path, approval, { Cookie: member.Cookie }, 403);
    await post(path, { ...approval, width: 2 }, member, 409);
    await post(path, { ...approval, sha256: "0".repeat(64) }, member, 409);
    await post(path, approval, member, 200);
    await db.prepare("UPDATE artifacts SET expires=unixepoch()-1 WHERE id=?").bind(source.artifact).run();
    assert.equal((await worker.fetch(url)).status, 401);
    const record = await (await worker.fetch(url + "?format=qa", { headers: member })).json();
    assert.equal(record.artifact, source.artifact);
    assert.equal(record.approvedBy, account);
    assert.equal(record.sha256, source.sha256);
    assert.equal((await worker.fetch(url + "?sha256=" + "0".repeat(64), { headers: member })).status, 404);
    const image = await worker.fetch(url + "?sha256=" + record.sha256, { headers: member });
    assert.equal(image.status, 200);
    const bytes = Buffer.from(await image.arrayBuffer());
    const png = join(dir, "approved.png"), receipt = join(dir, "approval.json");
    writeFileSync(png, bytes);
    writeFileSync(receipt, JSON.stringify(record));
    const config = join(dir, "gua-qa.json");
    execFileSync("pwsh", ["-NoProfile", "-File", join(qa, "examples/New-LocalProfile.ps1"), "-Directory", dir]);
    const settings = JSON.parse(readFileSync(config, "utf8").replace(/^\uFEFF/, ""));
    settings.cloud = { origin, project: project.id, runnerId: runner.id };
    settings.profiles.desktop.test = { type: "visual", executable: join(settings.productRoot, settings.profiles.desktop.source.entryPoint),
      arguments: [join(qa, "tests/fixtures/BaselineAdapter/bin/Release/net10.0/BaselineAdapter.dll"), png], baseline: key };
    writeFileSync(config, JSON.stringify(settings));
    const cli = join(qa, "src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll");
    for (const args of [["baseline", "import", "--config", config, "--profile", "desktop", "--png", png, "--approval", receipt],
      ["run", "--config", config, "--profile", "desktop"]]) execFileSync("dotnet", [cli, ...args], { stdio: "inherit" });
    assert.equal((await worker.fetch(url + "/" + source.artifact, { method: "DELETE", headers: member })).status, 204);
    assert.equal((await worker.fetch(url, { headers: member })).status, 404);
    console.log("Verified Cloud approval, retained PNG, local import, Visual match and release.");
  }
  if (process.argv.slice(4).includes("--logs")) {
    const id = readFileSync(join(dir, "log-receipt.txt"), "utf8");
    const url = origin + "/api/v1/projects/" + project.id + "/artifacts/" + id;
    assert.equal((await worker.fetch(url)).status, 401);
    const download = await worker.fetch(url, { headers: member });
    assert.equal(download.status, 200);
    assert.equal(await download.text(), '[{"sequence":1,"level":"warn"}]');
    console.log("Verified member download of the reviewed log without its private message.");
  }
  const attempts = await db.prepare("SELECT outcome,run_id FROM job_attempts WHERE job_id=?").bind(job.jobId).all();
  assert.equal(attempts.results.length, 1);
  assert.equal(attempts.results[0].outcome, "CliExit0");
  const runs = await db.prepare("SELECT run_id,metadata FROM external_runs WHERE project=? AND runner_id=?").bind(project.id,runner.id).all();
  if (componentId) {
    const local = JSON.parse(readFileSync(join(componentState, "runs", componentId, "envelope.json")));
    const run = JSON.parse(runs.results.find(r => r.run_id === componentId).metadata);
    assert.deepEqual(run.artifacts, []);
    assert.deepEqual(run.visualCheckpoints[1].component, local.visualCheckpoints[1].component);
    if (qaV2) {
      const posts = submissions.get(componentId);
      assert.equal(posts.length, 2);
      assert.deepEqual(posts[0], posts[1]);
    }
    const url = origin + "/api/v1/projects/" + project.id + "/reviews/" + componentId;
    const review = await (await worker.fetch(url, { headers: member })).json();
    assert.deepEqual(review.images.map(i => i.role).sort(), ["actual", "diff", "expected"]);
    for (const image of review.images) {
      assert.equal(image.checkpoint, "button");
      assert.equal(image.component.targetId, "ok");
      assert.equal(image.component.state, "disabled");
      assert.equal(image.sha256, local.visualCheckpoints[1].images[image.role].sha256);
    }
    // Import the Worker's approval through the real CLI, then disconnect.
    const { baselineName: name, environment, target: { width, height } } = local.visualCheckpoints[1].component;
    const { artifact, sha256 } = review.images.find(i => i.role === "actual");
    const path = "projects/" + project.id + "/baselines";
    const approval = [origin + "/api/v1", path, name, environment, width, height].join("/");
    assert.equal((await worker.fetch(approval, { headers: member })).status, 404);
    await post(path, { name, environment, width, height, artifact, sha256 }, member, 200);
    const receipt = join(componentState, "approval.json");
    const record = await (await worker.fetch(approval + "?format=qa", { headers: member })).json();
    assert.equal(record.runId, componentId);
    writeFileSync(receipt, JSON.stringify(record));
    const config = join(componentState, "gua-qa.json");
    const offline = readFileSync(config);
    writeFileSync(config, JSON.stringify({ ...JSON.parse(offline), cloud: { origin, project: project.id, runnerId: runner.id } }));
    const cli = join(qa, "src/Gua.QA.Cli/bin/Release/net10.0/Gua.QA.Cli.dll");
    const profile = ["--config", config, "--profile", "desktop"];
    const png = join(componentState, "runs", componentId, local.visualCheckpoints[1].images.actual.path);
    execFileSync("dotnet", [cli, "baseline", "import", ...profile, "--png", png, "--approval", receipt, "--checkpoint", "button"],
      { stdio: "inherit" });
    writeFileSync(config, offline);
    const replay = spawn("dotnet", [cli, "run", ...profile], { stdio: "inherit", windowsHide: true });
    assert.equal((await once(replay, "close"))[0], 1);
    const next = readdirSync(join(componentState, "runs")).find(id => id !== componentId);
    const result = JSON.parse(readFileSync(join(componentState, "runs", next, "envelope.json")));
    assert.deepEqual(result.visualCheckpoints.map(p => p.reason), ["pixel_difference", "matched"]);
    assert.equal(result.visualCheckpoints[1].baselineSha256, sha256);
    console.log("Verified reviewed roles and offline component approval without sharing or updating the full screen.");
  }
  const regularRuns = runs.results.filter(r => r.run_id !== componentId);
  assert.equal(regularRuns.length, qaV2 ? 2 : analytics ? 3 : 1);
  assert.equal(runs.results.filter(row => row.run_id === attempts.results[0].run_id).length, 1);
  if (qaV2) {
    for (const row of regularRuns) {
      const run = JSON.parse(row.metadata);
      assert.equal(run.schemaVersion, 2);
      assert.equal(run.testType, qaV2);
      assert.equal(run.environment.profileId, "phase1");
      assert.equal(run.commitSha, commitSha);
      const posts = submissions.get(row.run_id);
      assert.equal(posts.length, 2);
      assert.deepEqual(posts[0], posts[1]);
      if (qaV2 === "visual" && !run.assignment) {
        assert.deepEqual(run.artifacts, [readFileSync(join(dir, "approved-id.txt"), "utf8")]);
      } else assert.deepEqual(run.artifacts, []);
      if (qaV2 === "ui") {
        assert.equal(run.uiCases.passed, 1);
        assert.equal(run.uiCases.items[0].name, "Gua.UiTests.MenuTests.PlayButtonOpensLoadingScreen");
      }
      if (row.run_id === attempts.results[0].run_id) assert.equal(run.assignment.jobId, job.jobId);
      else assert.equal(run.assignment, undefined);
    }
  }
  console.log("Verified one completed attempt linked to one submitted run.");
  if (handoff) {
    testing = "playtest";
    const test = spawn("dotnet", ["test", "tests/Gua.Cloud.Client.Tests", "-c", "Release", "--no-build",
      "--filter", "FullyQualifiedName~PlaytestWorkerRoundTrip"],
      { cwd: qa, env: { ...process.env, GUA_QA_WORKER_FIXTURE: fixture, GUA_QA_PLAYTEST_PREPARED: handoff,
          GUA_QA_PLAYTEST_PROGRESS: progressFile ?? "",
          GUA_QA_PLAYTEST_ANALYSIS: verifyAnalysis ? "1" : "0" },
        windowsHide: true, stdio: "inherit" });
    assert.equal((await once(test, "close"))[0], 0);
    assert.equal(recordingLinks.length, 2);
    assert.deepEqual(recordingLinks[0], recordingLinks[1]);
    const { verifyPlaytest } = await import("./check-playtest-review.mjs");
    await verifyPlaytest({ cloud, handoff, progressFile, worker, origin, org, project, session, member,
      link: JSON.parse(recordingLinks[0]), browser: reviewBrowser });
  }
  if (verifyAnalysis) {
    testing = "analysis";
    if (handoff) assert(checkedDenial);
    else await db.prepare("INSERT INTO organization_plans(org,plan,generation) VALUES(?, 'team', 'current')").bind(org.id).run();
    const test = spawn("dotnet", ["test", "tests/Gua.Cloud.Client.Tests", "-c", "Release", "--no-build",
      "--filter", "FullyQualifiedName~AnalysisWorkerRoundTrip"],
      { cwd: qa, env: { ...process.env, GUA_QA_WORKER_FIXTURE: fixture }, windowsHide: true, stdio: "inherit" });
    assert.equal((await once(test, "close"))[0], 0);
    assert.equal(analyses.size, handoff ? 3 : 2);
    for (const attempts of analyses.values()) {
      assert.equal(attempts.length, 2);
      assert.deepEqual(attempts[0], attempts[1]);
      const body = JSON.parse(attempts[0]);
      if (handoff && body.target.runId === JSON.parse(readFileSync(handoff, "utf8")).details.runId) {
        const { video, timeline } = JSON.parse(recordingLinks[0]);
        assert.equal(body.target.timelineSha256, timeline.sha256);
        assert.equal(body.target.media[0].sha256, video.sha256);
        assert.equal(body.target.audio, "absent");
        assert.doesNotMatch(attempts[0].toString(), /click\.left|left\.visible|count-1/);
      }
      assert.doesNotMatch(attempts[0].toString(), /private-|sk-local-|action-1|state-3|menu\.1|data:image|data:audio/);
      const url = origin + "/api/v1/projects/" + project.id + "/run-history/" + body.target.runId + "/analyses";
      assert.equal((await worker.fetch(url)).status, 401);
      const stored = await worker.fetch(url, { headers: member });
      assert.equal(stored.status, 200);
      assert.deepEqual(await stored.json(), body);
    }
    console.log("Verified an image description and paired Playtest analysis, including lost acknowledgements.");
  }
} finally {
  if (server?.listening) await new Promise(done => server.close(done));
  try { await harness.close(); } finally { rmSync(dir, { recursive: true, force: true }); }
}
