// The shared SDK test server (spec 0020): tools/Orvano.SdkTestServer writes its address, project and Mailpit address to
// ORVANO_TEST_SERVER, else .sdk-test-server.json at the repo root. Without the file the suite skips, except in CI. The
// private alpha gate (spec 0040) writes one with only url and project for a fresh server.

import { existsSync, readFileSync } from "node:fs";
import { resolve } from "node:path";

export type TestServer = {
  readonly url: string;
  readonly project: string;
  /** Missing on a server with no Mailpit, such as the private alpha gate's (spec 0040); the magic link test skips. */
  readonly mailpit_url?: string;
};

export const serverFile =
  process.env.ORVANO_TEST_SERVER ??
  resolve(__dirname, "../../../.sdk-test-server.json");

export const server: TestServer | undefined = existsSync(serverFile)
  ? (JSON.parse(readFileSync(serverFile, "utf8")) as TestServer)
  : undefined;

export const skipReason = `no SDK test server file at ${serverFile}; start tools/Orvano.SdkTestServer`;
