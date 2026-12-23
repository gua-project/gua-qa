// bun scripts/check-recording-contract.ts ../gua-cloud artifacts/review-example
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { strict as assert } from "node:assert";
import { createHash } from "node:crypto";

const [, , cloud, folder] = process.argv;
const source = (name: string) => import(pathToFileURL(resolve(cloud, "cloud", name + ".ts")).href);
const { externalRunInput } = await source("external-run-contract");
const { timelineInput, matchesRun, linkRecording } = await source("recording-contract");
const { verifyFrames } = await source("providers/recording");
const file = (name: string) => Bun.file(resolve(folder, name));
const run = externalRunInput.parse(await file("summary.json").json());
const link = linkRecording.parse(await file("association.json").json());
const raw = await file("timeline.json").text();
const timeline = timelineInput.parse(JSON.parse(raw));
assert.equal(JSON.stringify(timeline), raw);
assert(matchesRun(timeline, run));
assert.deepEqual(link.video, timeline.video);
const video = await file("received.mp4").arrayBuffer();
for (const [asset, data] of [[link.video, video], [link.timeline, new TextEncoder().encode(raw)]] as const) {
    assert.equal(asset.bytes, data.byteLength);
    assert.equal(asset.sha256, createHash("sha256").update(new Uint8Array(data)).digest("hex"));
}
const bucket = {
    async get(_key: string, { range }: { range: { offset: number, length: number } }) {
        return {
            size: video.byteLength, checksums: { toJSON: () => ({ sha256: link.video.sha256 }) },
            arrayBuffer: async () => video.slice(range.offset, range.offset + range.length),
        };
    },
};
assert(await verifyFrames(bucket, "fixture", timeline));
console.log("Cloud Run, recording link, canonical timeline and MP4 frames passed.");
