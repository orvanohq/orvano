import { readFileSync } from "node:fs";

import {
  buildConfig,
  type ConfigAnswers,
  type Entry,
  needsEnv,
} from "../src/project-settings/export/config-export";
import {
  escapedRanges,
  writeJson,
} from "../src/project-settings/export/config-json";
import { expect, test } from "./fixtures";

/**
 * The console's `orvano.json` builder against the fixture the C# `ConfigExport` passes too (spec 0098, AC-3, AC-4): the
 * two write the same bytes.
 */
const folder = `${import.meta.dirname}/../../tools/fixtures/config/export`;
const read = (file: string) => readFileSync(`${folder}/${file}`, "utf8");

function answers(): ConfigAnswers {
  const json = JSON.parse(read("answers.json")) as Record<string, never>;
  return {
    signInMethods: json["sign_in_methods"]!,
    security: json["security"]!,
    oauthProviders: json["oauth_providers"]!,
    platforms: json["platforms"]!,
    buckets: json["buckets"]!,
    databases: json["databases"]!,
    rooms: json["rooms"]!,
    topics: json["topics"]!,
    templates: json["templates"]!,
    functions: json["functions"]!,
    secrets: json["secrets"]!,
    webhooks: json["webhooks"]!,
  };
}

test("writes the fixture byte for byte, with the same variables", () => {
  const built = buildConfig(answers());
  expect(writeJson(built.document)).toBe(read("expected.json"));
  expect(built.env).toEqual(JSON.parse(read("expected-env.json")));
  expect(writeJson(built.document)).not.toContain("abc123");
});

test("writes the same bytes for answers in any order", () => {
  const turned = Object.fromEntries(
    Object.entries(answers()).map(([part, value]) => [
      part,
      Array.isArray(value) ? (value as Entry[]).toReversed() : value,
    ]),
  ) as ConfigAnswers;
  expect(writeJson(buildConfig(turned).document)).toBe(read("expected.json"));
});

test("escapes the code units the .NET encoder escapes, and no others", () => {
  const hex = (unit: number) => unit.toString(16).padStart(4, "0");
  expect(escapedRanges.map(([from, to]) => `${hex(from)}-${hex(to)}`)).toEqual(
    JSON.parse(read("escapes.json")),
  );
});

test("a URL with user info or a query, even an empty one, needs a variable", () => {
  for (const url of [
    "https://a.example.com/x?token=1",
    "https://a.example.com/x?",
    "https://user:pass@a.example.com/",
    "https://a.example.com?x",
  ]) {
    expect(needsEnv(url), url).toBe(true);
  }
  for (const url of [
    "https://a.example.com/x",
    "https://a.example.com/@me",
    "https://a.example.com/x#a?b@c",
  ]) {
    expect(needsEnv(url), url).toBe(false);
  }
});
