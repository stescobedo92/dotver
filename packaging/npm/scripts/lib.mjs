import crypto from "node:crypto";
import fs from "node:fs";
import https from "node:https";
import path from "node:path";
import { Transform } from "node:stream";
import { pipeline } from "node:stream/promises";

const redirectStatuses = new Set([301, 302, 303, 307, 308]);
const defaultTimeoutMs = 60_000;
const defaultMaxBytes = 256 * 1024 * 1024;

// Only what the release actually publishes. Returning a binary of another
// architecture would install a package whose launcher can only fail.
export function assetNameFor(platform, arch, { isMusl } = {}) {
  switch (platform) {
    case "win32":
      if (arch === "x64") return "dotver-win-x64.exe";
      if (arch === "arm64") return "dotver-win-arm64.exe";
      return null;
    case "linux": {
      const musl = isMusl ?? isMuslLinux(arch);
      if (arch === "x64") return musl ? "dotver-linux-musl-x64" : "dotver-linux-x64";
      if (arch === "arm64") return musl ? "dotver-linux-musl-arm64" : "dotver-linux-arm64";
      return null;
    }
    case "darwin":
      return arch === "arm64" ? "dotver-osx-arm64" : arch === "x64" ? "dotver-osx-x64" : null;
    default:
      return null;
  }
}

function isMuslLinux(arch) {
  const loader = arch === "arm64"
    ? "/lib/ld-musl-aarch64.so.1"
    : arch === "x64"
      ? "/lib/ld-musl-x86_64.so.1"
      : null;
  return loader ? fs.existsSync(loader) : false;
}

export function expectedChecksumFor(packageJson, assetName) {
  const table = packageJson.binaryChecksums;
  const value = table && typeof table === "object" ? table[assetName] : undefined;
  if (typeof value !== "string" || !/^[0-9a-f]{64}$/i.test(value)) {
    throw new Error(`dotver: package.json carries no SHA-256 for ${assetName}; refusing to install an unverifiable binary.`);
  }
  return value.toLowerCase();
}

/**
 * Downloads `url` into `destination` and keeps it only when its SHA-256 equals
 * `expectedSha256`. Redirects are bounded and restricted to `allowedProtocols`.
 * `get` is injectable so tests can use a local http server.
 */
export async function downloadVerified({
  url,
  destination,
  expectedSha256,
  get = https.get,
  allowedProtocols = ["https:"],
  maxRedirects = 5,
  timeoutMs = defaultTimeoutMs,
  maxBytes = defaultMaxBytes
}) {
  let current = new URL(url);
  for (let hop = 0; ; hop++) {
    if (!allowedProtocols.includes(current.protocol)) {
      throw new Error(`dotver: refusing to download from ${current} (protocol not allowed).`);
    }

    const response = await request(get, current, timeoutMs);
    if (redirectStatuses.has(response.statusCode)) {
      response.resume();
      if (hop >= maxRedirects) {
        throw new Error(`dotver: too many redirects while downloading ${url}.`);
      }

      const location = response.headers.location;
      if (!location) {
        throw new Error(`dotver: redirect without a Location header from ${current}.`);
      }

      current = new URL(location, current);
      continue;
    }

    if (response.statusCode !== 200) {
      response.resume();
      throw new Error(`dotver: download failed: ${response.statusCode} ${response.statusMessage ?? ""}`.trim());
    }

    await writeVerified(response, destination, expectedSha256, { timeoutMs, maxBytes });
    return;
  }
}

function request(get, url, timeoutMs) {
  return new Promise((resolve, reject) => {
    const outgoing = get(url, resolve);
    outgoing.setTimeout?.(timeoutMs, () => {
      outgoing.destroy(new Error(`dotver: request timed out while downloading ${url}.`));
    });
    outgoing.on("error", reject);
  });
}

async function writeVerified(response, destination, expectedSha256, { timeoutMs, maxBytes }) {
  // Hash while streaming into a temp file next to the destination, then
  // rename: the final path only ever holds a verified binary.
  const suffix = `${process.pid}.${crypto.randomBytes(4).toString("hex")}.partial`;
  const temp = path.join(path.dirname(destination), `.${path.basename(destination)}.${suffix}`);
  const hash = crypto.createHash("sha256");
  let received = 0;
  response.setTimeout?.(timeoutMs, () => {
    response.destroy(new Error("dotver: download stalled and timed out."));
  });
  const meterAndHash = new Transform({
    transform(chunk, _encoding, callback) {
      received += chunk.length;
      if (received > maxBytes) {
        callback(new Error(`dotver: download exceeds maximum allowed size (${maxBytes} bytes).`));
        return;
      }

      hash.update(chunk);
      callback(null, chunk);
    }
  });
  const file = fs.createWriteStream(temp, { flags: "wx" });
  try {
    await pipeline(response, meterAndHash, file);

    const actual = hash.digest("hex");
    if (actual !== expectedSha256.toLowerCase()) {
      throw new Error(
        `dotver: checksum mismatch for ${path.basename(destination)}: expected ${expectedSha256}, got ${actual}. The download was discarded.`);
    }

    fs.renameSync(temp, destination);
  } catch (error) {
    fs.rmSync(temp, { force: true });
    throw error;
  }
}
