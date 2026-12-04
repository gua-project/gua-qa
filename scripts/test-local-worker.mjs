// Runs against a disposable local Wrangler/D1 instance. The test applies migrations, seeds
// one temporary member/session and creates its own project, runner and job through the API.
// No production binding, stored runner credential or system trust-store change is used.
import assert from "node:assert/strict";
import { execFileSync, spawn } from "node:child_process";
import { createHash, randomUUID, X509Certificate } from "node:crypto";
import { once } from "node:events";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:https";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const cloud = resolve(process.argv[2]);
const openssl = process.argv[3] ?? "openssl";
const qa = fileURLToPath(new URL("../", import.meta.url));
const dir = mkdtempSync(join(tmpdir(), "gua-local-worker-"));
process.chdir(cloud);
const config = JSON.parse(readFileSync("wrangler.json"));
const { createTestHarness } = createRequire(join(cloud, "package.json"))("wrangler");
const harness = createTestHarness({ workers: [{ config: { name: "qa-phase1", main: config.main,
  compatibility_date: config.compatibility_date, d1_databases: config.d1_databases, r2_buckets: config.r2_buckets } }] });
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
      const body = [];
      for await (const part of req) body.push(part);
      const reply = await worker.fetch(origin + req.url, { method: req.method, headers: req.headers,
        body: body.length ? Buffer.concat(body) : undefined });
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
  const visualState = process.argv.slice(4).includes("--images") ? join(dir, "visual") : null;
  if (visualState) execFileSync("python", ["scripts/test-visual-baseline.py", "--export-diff-state", visualState],
    { cwd: qa, stdio: "inherit" });
  const fixture = join(dir, "registration.json");
  writeFileSync(fixture, JSON.stringify({ Origin: origin, Project: project.id, Runner: runner.id, Registration: runner.credential,
    Job: job.jobId, VerifyLog: process.argv.slice(4).includes("--logs"), VisualState: visualState, VideoPath: join(cloud, "cloud/fixtures/one-frame.mp4"), CertificateSha256: new X509Certificate(readFileSync(cert)).fingerprint256.replaceAll(":", ""), CommitSha: commitSha }),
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
  const runs = await db.prepare("SELECT run_id FROM external_runs WHERE project=? AND runner_id=?").bind(project.id,runner.id).all();
  assert.equal(runs.results.length, 1);
  assert.equal(runs.results[0].run_id, attempts.results[0].run_id);
  console.log("Verified one completed attempt linked to one submitted run.");
} finally {
  if (server?.listening) await new Promise(done => server.close(done));
  try { await harness.close(); } finally { rmSync(dir, { recursive: true, force: true }); }
}
