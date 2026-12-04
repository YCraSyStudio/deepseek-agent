#!/usr/bin/env node
import { appendFileSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { resolveReleaseMode } from "./release-mode.mjs";

const defaultManifest = fileURLToPath(new URL("../package.json", import.meta.url));
const manifest = JSON.parse(readFileSync(resolve(process.argv[2] ?? defaultManifest), "utf8"));
const { release, tag, channel } = resolveReleaseMode({
  eventName: process.env.GITHUB_EVENT_NAME ?? "",
  ref: process.env.GITHUB_REF ?? "",
  requestedChannel: process.env.RELEASE_CHANNEL || "ci",
  manifest,
});

const outputs = `release=${release}\ntag=${tag}\nchannel=${channel}\n`;
if (process.env.GITHUB_OUTPUT) {
  appendFileSync(process.env.GITHUB_OUTPUT, outputs);
} else {
  process.stdout.write(outputs);
}
console.log(`Release requested: ${release}. Package channel: ${channel}${tag ? ` (${tag})` : ""}.`);
