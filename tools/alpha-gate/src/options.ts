// Checks the gate's inputs before anything talks to a server (spec 0040, AC-4, AC-12).

/** A SemVer version as the release scripts accept it (`.github/scripts/release-version.sh`). */
const versionPattern =
  /^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$/;

export class GateInputError extends Error {}

/**
 * The server's base URL: `https://` with a host and nothing after it, or exactly `http://localhost` (local mode,
 * AC-12). Answers the URL without a trailing slash.
 */
export function serverUrl(raw: string): string {
  let url: URL;
  try {
    url = new URL(raw);
  } catch {
    throw new GateInputError(`--url is not a URL: ${raw}`);
  }
  if (url.pathname !== "/" || url.search !== "" || url.hash !== "") {
    throw new GateInputError(
      `--url must be the server's origin only, such as https://orvano.example.com: ${raw}`,
    );
  }
  if (url.username !== "" || url.password !== "") {
    throw new GateInputError("--url must not carry a user name or password.");
  }
  if (url.protocol === "https:") {
    return url.origin;
  }
  if (url.protocol === "http:" && url.host === "localhost") {
    return url.origin;
  }
  throw new GateInputError(
    `--url must be https://, or exactly http://localhost for the local mode: ${raw}`,
  );
}

export function releaseVersion(raw: string): string {
  if (raw.length > 100 || !versionPattern.test(raw)) {
    throw new GateInputError(
      `--version is not a release version such as 0.3.0-alpha.3: ${raw}`,
    );
  }
  return raw;
}

/** A setup token as spec 0010 shapes it: 24 to 128 characters of 0-9 and A-Z without I, L, O and U. */
export function setupToken(raw: string | undefined): string {
  if (raw === undefined || raw === "") {
    throw new GateInputError(
      "Set ORVANO_GATE_SETUP_TOKEN to the setup token server-up.sh printed.",
    );
  }
  if (!/^[0-9A-HJKMNP-TV-Z]{24,128}$/.test(raw)) {
    throw new GateInputError(
      "ORVANO_GATE_SETUP_TOKEN is not a setup token (24 to 128 of 0-9 and A-Z without I, L, O, U).",
    );
  }
  return raw;
}

export function agentToken(raw: string | undefined): string {
  if (raw === undefined || !raw.startsWith("ora_")) {
    throw new GateInputError(
      "Set ORVANO_AGENT_TOKEN to an agent token (ora_...).",
    );
  }
  return raw;
}

/** `--sdk`: a published version, or a path to a packed `.tgz` (local mode). */
export type SdkSource =
  { kind: "version"; version: string } | { kind: "tarball"; path: string };

/** `--flutter-sdk`: `orvano_flutter` from pub.dev, or the folder with the two stamped Dart packages (local mode). */
export type FlutterSource =
  { kind: "version"; version: string } | { kind: "folder"; path: string };

export function flutterSource(
  folder: string | undefined,
  version: string,
): FlutterSource {
  return folder === undefined
    ? { kind: "version", version }
    : { kind: "folder", path: folder };
}

export function sdkSource(raw: string | undefined, version: string): SdkSource {
  if (raw === undefined) {
    return { kind: "version", version };
  }
  if (raw.endsWith(".tgz")) {
    return { kind: "tarball", path: raw };
  }
  return { kind: "version", version: releaseVersion(raw) };
}
