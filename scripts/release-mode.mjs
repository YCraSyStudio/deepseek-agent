const VERSION = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
const RELEASE_REFS = {
  "pre-release": "refs/heads/develop",
  stable: "refs/heads/main",
};

export function packageReleaseChannel({ version, preview }) {
  const match = VERSION.exec(version);
  if (!match) {
    throw new Error("The Marketplace version must use numeric major.minor.patch.");
  }
  const prerelease = Number(match[2].slice(-1)) % 2 !== 0;
  if (preview !== prerelease) {
    throw new Error(
      "package.json preview must be true for odd-minor and false for even-minor versions.",
    );
  }
  return prerelease ? "pre-release" : "stable";
}

export function resolveReleaseMode({ eventName, ref, requestedChannel = "ci", manifest }) {
  const channel = packageReleaseChannel(manifest);
  if (eventName !== "workflow_dispatch" || requestedChannel === "ci") {
    return { release: false, tag: "", channel };
  }
  if (!Object.hasOwn(RELEASE_REFS, requestedChannel)) {
    throw new Error("Unknown release channel. Select ci, pre-release, or stable.");
  }
  const expectedRef = RELEASE_REFS[requestedChannel];
  if (ref !== expectedRef) {
    throw new Error(`The ${requestedChannel} channel must be dispatched from ${expectedRef}.`);
  }
  if (requestedChannel !== channel) {
    throw new Error(
      `Version ${manifest.version} belongs to the ${channel} channel, not ${requestedChannel}.`,
    );
  }
  return { release: true, tag: `v${manifest.version}`, channel };
}
