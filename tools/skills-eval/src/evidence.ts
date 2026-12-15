// The evidence of a gate attempt (spec 0086, AC-10): a redacted copy of the app the agent left, with a manifest of
// every entry's original digest, taken before the build so nothing the runner does reaches it.

import { createHash } from "node:crypto";
import {
  closeSync,
  lstatSync,
  openSync,
  readSync,
  mkdirSync,
  readdirSync,
  readFileSync,
  readlinkSync,
  writeFileSync,
} from "node:fs";
import { dirname, join } from "node:path";

import type { Redactor } from "./redact.ts";

/** Folders never walked, at any depth. */
const skipDirs = new Set(["node_modules", ".next", ".git", ".claude"]);

/** Entries never listed, at any depth. */
function skipped(name: string): boolean {
  return name === ".mcp.json" || name.startsWith(".env");
}

export const evidenceLimits = {
  textBytes: 256 * 1024,
  files: 2000,
  copiedBytes: 20 * 1024 * 1024,
} as const;

export type EntryKind = "text" | "binary" | "large" | "symlink" | "over_limit";

export interface ManifestEntry {
  readonly path: string;
  readonly kind: EntryKind;
  readonly size: number;
  readonly sha256: string;
}

export interface Evidence {
  readonly entries: readonly ManifestEntry[];
  /** The SHA 256 of MANIFEST.txt. */
  readonly digest: string;
}

function sha256(data: Buffer | string): string {
  return createHash("sha256").update(data).digest("hex");
}

/** A text file: no NUL byte in its first 8 KiB, and valid UTF 8. */
export function isText(bytes: Buffer): boolean {
  if (bytes.subarray(0, 8192).includes(0)) {
    return false;
  }
  try {
    new TextDecoder("utf-8", { fatal: true }).decode(bytes);
    return true;
  } catch {
    return false;
  }
}

function sha256File(path: string): string {
  const hash = createHash("sha256");
  const fd = openSync(path, "r");
  try {
    const chunk = Buffer.alloc(1024 * 1024);
    for (let read = readSync(fd, chunk); read > 0; read = readSync(fd, chunk)) {
      hash.update(chunk.subarray(0, read));
    }
  } finally {
    closeSync(fd);
  }
  return hash.digest("hex");
}

/** The most entries a walk lists; past it the walk stops and the manifest says so. */
const maxEntries = 20_000;

function walk(root: string, rel: string, out: string[]): void {
  if (out.length >= maxEntries) {
    return;
  }
  const here = rel === "" ? root : join(root, rel);
  for (const name of readdirSync(here).sort()) {
    if (skipped(name)) {
      continue;
    }
    const path = rel === "" ? name : `${rel}/${name}`;
    const stat = lstatSync(join(root, path));
    if (stat.isDirectory()) {
      if (!skipDirs.has(name)) {
        walk(root, path, out);
      }
    } else if (stat.isFile() || stat.isSymbolicLink()) {
      if (out.length >= maxEntries) {
        return;
      }
      out.push(path);
    }
  }
}

export function manifestText(entries: readonly ManifestEntry[]): string {
  return entries
    .map(
      (e) =>
        `${e.sha256}  ${String(e.size).padStart(10)}  ${e.kind.padEnd(10)}  ${e.path}`,
    )
    .join("\n")
    .concat(entries.length > 0 ? "\n" : "");
}

/**
 * Copies the work folder's source into `dest` (AC-10): text files through the redactor, every other entry listed
 * only, links never followed. Writes `dest/MANIFEST.txt` and answers the entries and the manifest's digest.
 */
export function copySource(
  work: string,
  dest: string,
  redactor: Redactor,
): Evidence {
  const paths: string[] = [];
  walk(work, "", paths);
  paths.sort();
  const entries: ManifestEntry[] = [];
  let files = 0;
  let copied = 0;
  for (const path of paths) {
    const full = join(work, path);
    const stat = lstatSync(full);
    if (stat.isSymbolicLink()) {
      const target = readlinkSync(full);
      entries.push({
        path,
        kind: "symlink",
        size: Buffer.byteLength(target),
        sha256: sha256(target),
      });
      continue;
    }
    if (stat.size > evidenceLimits.textBytes) {
      // Listed only, hashed in chunks: a large file is never held in memory.
      entries.push({
        path,
        kind: "large",
        size: stat.size,
        sha256: sha256File(full),
      });
      continue;
    }
    const bytes = readFileSync(full);
    const digest = sha256(bytes);
    let kind: EntryKind;
    if (!isText(bytes)) {
      kind = "binary";
    } else if (
      files >= evidenceLimits.files ||
      copied + bytes.length > evidenceLimits.copiedBytes
    ) {
      kind = "over_limit";
    } else {
      kind = "text";
      files++;
      copied += bytes.length;
      const to = join(dest, "files", path);
      mkdirSync(dirname(to), { recursive: true });
      writeFileSync(to, redactor.redact(bytes.toString("utf8")));
    }
    entries.push({ path, kind, size: bytes.length, sha256: digest });
  }
  mkdirSync(dest, { recursive: true });
  // Paths are the agent's names too, so the manifest passes the redactor like every text file.
  const manifest = redactor.redact(manifestText(entries));
  writeFileSync(join(dest, "MANIFEST.txt"), manifest);
  return { entries, digest: sha256(manifest) };
}
