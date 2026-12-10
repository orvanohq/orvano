// The hand written protocol against contract/realtime.yaml (spec 0048, AC-19): a server change to the message types,
// the close codes or the subprotocol fails here until the SDK handles it.

import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

import {
  clientMessageTypes,
  contractCloseCodes,
  realtimeProtocol,
  serverMessageTypes,
} from "../../src/core/realtime/protocol.ts";

const contract = readFileSync(
  resolve(
    dirname(fileURLToPath(import.meta.url)),
    "../../../../../contract/realtime.yaml",
  ),
  "utf8",
).split("\n");

/** The keys two spaces in under the top level key `section`, up to the next top level key. */
function keys(section: string): string[] {
  const start = contract.indexOf(`${section}:`);
  assert.ok(start >= 0, `contract/realtime.yaml has no ${section}`);
  const found: string[] = [];
  for (const line of contract.slice(start + 1)) {
    if (/^\S/.test(line)) {
      break;
    }
    const match = /^ {2}"?([a-z_0-9]+)"?:$/.exec(line);
    if (match !== null) {
      found.push(match[1]!);
    }
  }
  return found.sort();
}

test("the subprotocol is the contract's (AC-19)", () => {
  assert.ok(contract.includes(`protocol: "${realtimeProtocol}"`));
});

test("the client and server message types are the contract's (AC-19)", () => {
  assert.deepEqual(keys("client_messages"), [...clientMessageTypes].sort());
  assert.deepEqual(keys("server_messages"), [...serverMessageTypes].sort());
});

test("the close codes are the contract's (AC-19)", () => {
  assert.deepEqual(keys("close_codes"), contractCloseCodes.map(String).sort());
});
