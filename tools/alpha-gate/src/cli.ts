// The released command line tool (spec 0040, AC-7): find the archive for this machine on the GitHub Release, check it
// against SHA256SUMS, unpack it, and run it with a config folder of its own.

import { createHash } from "node:crypto";
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";

import { run, runOk, type Ran } from "./exec.ts";
import { StepFailure } from "./report.ts";

const releases = "https://github.com/orvanohq/orvano/releases/download";

/** The .NET runtime identifier the release builds for this machine (release.yml's six CLI targets). */
export function hostRid(
  platform: NodeJS.Platform = process.platform,
  arch: string = process.arch,
): string {
  const os =
    platform === "darwin"
      ? "osx"
      : platform === "linux"
        ? "linux"
        : platform === "win32"
          ? "win"
          : undefined;
  const cpu = arch === "arm64" ? "arm64" : arch === "x64" ? "x64" : undefined;
  if (os === undefined || cpu === undefined) {
    throw new StepFailure(
      `No released CLI for ${platform} on ${arch}; pass --cli with a binary you built.`,
    );
  }
  return `${os}-${cpu}`;
}

export function cliArchiveName(version: string, rid: string): string {
  return `orvano-cli-${version}-${rid}.${rid.startsWith("win-") ? "zip" : "tar.gz"}`;
}

/** The binary's path inside the unpacked archive. */
export function cliBinaryPath(
  dir: string,
  version: string,
  rid: string,
): string {
  return join(
    dir,
    `orvano-cli-${version}-${rid}`,
    rid.startsWith("win-") ? "orvano.exe" : "orvano",
  );
}

/** The SHA-256 a `SHA256SUMS` file gives for a file name, or undefined. */
export function sumFor(sums: string, file: string): string | undefined {
  for (const line of sums.split("\n")) {
    const match = /^([0-9a-f]{64})\s+\*?(.+)$/.exec(line.trim());
    if (match?.[2] === file) {
      return match[1];
    }
  }
  return undefined;
}

async function download(url: string): Promise<Buffer> {
  const response = await fetch(url, { signal: AbortSignal.timeout(300_000) });
  if (!response.ok) {
    throw new StepFailure(`GET ${url} answered ${response.status}.`);
  }
  return Buffer.from(await response.arrayBuffer());
}

/** Downloads, checks and unpacks the release CLI into `dir`, answering the binary's path. */
export async function downloadCli(
  version: string,
  dir: string,
): Promise<string> {
  const rid = hostRid();
  const name = cliArchiveName(version, rid);
  const sums = (
    await download(`${releases}/v${version}/SHA256SUMS`)
  ).toString();
  const expected = sumFor(sums, name);
  if (expected === undefined) {
    throw new StepFailure(`SHA256SUMS of v${version} lists no ${name}.`);
  }
  const archive = await download(`${releases}/v${version}/${name}`);
  const actual = createHash("sha256").update(archive).digest("hex");
  if (actual !== expected) {
    throw new StepFailure(
      `${name} does not match SHA256SUMS (expected ${expected}, got ${actual}).`,
    );
  }
  mkdirSync(dir, { recursive: true });
  const path = join(dir, name);
  writeFileSync(path, archive);
  await runOk("tar", ["-xf", path, "-C", dir]);
  return cliBinaryPath(dir, version, rid);
}

/** The CLI as the gate runs it: its own config folder, the server's URL, never a prompt or a browser. */
export class Cli {
  readonly binary: string;
  readonly url: string;
  readonly configDir: string;

  constructor(binary: string, url: string, configDir: string) {
    this.binary = binary;
    this.url = url;
    this.configDir = configDir;
  }

  #env(): Record<string, string | undefined> {
    return {
      ORVANO_CONFIG_DIR: this.configDir,
      ORVANO_URL: this.url,
      ORVANO_TOKEN: undefined,
      ORVANO_PROJECT: undefined,
      CI: undefined,
    };
  }

  run(args: readonly string[], cwd?: string, input?: string): Promise<Ran> {
    return run(this.binary, [...args, "--no-input"], {
      cwd,
      env: this.#env(),
      input,
    });
  }

  async ok(
    args: readonly string[],
    cwd?: string,
    input?: string,
  ): Promise<Ran> {
    const ran = await this.run(args, cwd, input);
    if (ran.code !== 0) {
      throw new StepFailure(
        `orvano ${args.join(" ")} exited ${ran.code}:\n${ran.stderr || ran.stdout}`,
      );
    }
    return ran;
  }

  /** `orvano --version` takes no other option. */
  version(): Promise<Ran> {
    return run(this.binary, ["--version"], { env: this.#env() });
  }
}
