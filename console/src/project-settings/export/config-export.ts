import type { Json, JsonObject } from "./config-json";

/**
 * The TypeScript port of `ConfigExport` in `server/src/Orvano.Wire/Config/` (spec 0075, AC-6; spec 0098, AC-3): the
 * project's read answers to the `orvano.json` document `orvano pull` writes. Pure: the same answers give the same
 * bytes. Both builders pass `tools/fixtures/config/export/`, so a change to the format changes both and the fixture.
 */

/** A plain JSON object, as the API answers it. */
export type Entry = Readonly<Record<string, unknown>>;

/** What the project answered for each part of the file. */
export type ConfigAnswers = {
  /** `sign_in_methods.get`. */
  signInMethods: Entry;
  /** `security_settings.get`. */
  security: Entry;
  /** Every `oauth_provider.list` entry, configured or not. */
  oauthProviders: readonly Entry[];
  platforms: readonly Entry[];
  buckets: readonly Entry[];
  /** Every `project_database.list` entry; the export leaves `default` out. */
  databases: readonly Entry[];
  rooms: readonly Entry[];
  topics: readonly Entry[];
  /** Every template as its `get` answers it, with its bodies. */
  templates: readonly Entry[];
  /** Every function, each with its triggers added as `triggers`. */
  functions: readonly Entry[];
  secrets: readonly Entry[];
  webhooks: readonly Entry[];
};

/** The document, and each environment variable a value was written as, in document order. */
export type ConfigExport = { document: JsonObject; env: string[] };

const limitNames = [
  "sign_in_per_ip",
  "sign_up_per_ip",
  "sign_up_per_email",
  "email_per_ip",
  "email_per_email",
  "passcode_per_email",
  "oauth_start_per_ip",
];

/** By UTF-16 code unit, which is .NET's ordinal order; never `localeCompare`. */
const ordinal = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

const text = (source: Entry, field: string): string => {
  const value = source[field];
  return typeof value === "string" ? value : "";
};

/** An API answer as ordered JSON. */
function json(value: unknown): Json {
  if (Array.isArray(value)) {
    return value.map(json);
  }
  if (typeof value === "object" && value !== null) {
    return new Map(Object.entries(value).map(([k, v]) => [k, json(v)]));
  }
  return value as Json;
}

/** A copy with only `fields`, in that order, each when the answer has it (`null` included); `sets` are sorted. */
function pick(
  source: Entry,
  fields: readonly string[],
  sets: readonly string[] = [],
): Map<string, Json> {
  const picked = new Map<string, Json>();
  for (const field of fields) {
    const value = source[field];
    if (value !== undefined) {
      picked.set(
        field,
        sets.includes(field) && Array.isArray(value)
          ? (value as string[]).toSorted(ordinal)
          : json(value),
      );
    }
  }
  return picked;
}

/** The entries as an object keyed by `key`, in ordinal order. */
function keyed(
  entries: readonly Entry[],
  key: string,
  shape: (entry: Entry) => JsonObject,
): JsonObject {
  return new Map(
    entries
      .toSorted((a, b) => ordinal(text(a, key), text(b, key)))
      .map((entry) => [text(entry, key), shape(entry)]),
  );
}

const envRef = (name: string): JsonObject => new Map([["env", name]]);

function securityShape(body: Entry): JsonObject {
  const limits = body["limits"] as Record<string, Entry> | undefined;
  const signInLock = body["sign_in_lock"] as Entry | undefined;
  const valueOf = (field: string) =>
    json((body[field] as Entry | undefined)?.["value"] ?? null);
  const shaped = new Map<string, Json>([
    [
      "limits",
      new Map(
        limitNames.flatMap((name) => {
          const limit = limits?.[name];
          return limit ? [[name, pick(limit, ["max", "window_seconds"])]] : [];
        }),
      ),
    ],
  ]);
  if (signInLock) {
    shaped.set(
      "sign_in_lock",
      pick(signInLock, ["max_failures", "window_seconds"]),
    );
  }
  shaped.set("password_min_length", valueOf("password_min_length"));
  shaped.set("breached_password_check", valueOf("breached_password_check"));
  return shaped;
}

function providersShape(
  providers: readonly Entry[],
  env: string[],
): JsonObject {
  const configured = providers.filter((p) => p["configured"] === true);
  return keyed(configured, "provider", (provider) => {
    const apple = provider["provider"] === "apple";
    const shaped = pick(
      provider,
      apple
        ? [
            "enabled",
            "client_id",
            "apple_team_id",
            "apple_key_id",
            "native_client_ids",
          ]
        : ["enabled", "client_id", "native_client_ids"],
      ["native_client_ids"],
    );
    if (provider["has_secret"] === true) {
      const [field, variable] = apple
        ? ["apple_private_key", "APPLE_PRIVATE_KEY"]
        : ["client_secret", "GOOGLE_CLIENT_SECRET"];
      shaped.set(field, envRef(variable));
      env.push(variable);
    }
    return shaped;
  });
}

function bucketShape(bucket: Entry): JsonObject {
  const shaped = pick(
    bucket,
    ["max_file_size", "allowed_mime_types", "public"],
    ["allowed_mime_types"],
  );
  const actions = ["read", "create", "update", "delete"];
  const rules = bucket["rules"] as Entry | undefined;
  if (rules) {
    shaped.set("rules", pick(rules, actions, actions));
  }
  return shaped;
}

/** What makes a trigger itself: its events as a set, or its cron line and time zone. */
function triggerKey(trigger: Entry): string {
  return trigger["kind"] === "cron"
    ? `cron ${text(trigger, "cron")} ${text(trigger, "time_zone") || "UTC"}`
    : `event ${((trigger["events"] as string[] | undefined) ?? []).toSorted(ordinal).join(" ")}`;
}

function functionShape(fn: Entry): JsonObject {
  const shaped = pick(
    fn,
    ["runtime", "timeout_ms", "memory_mb", "concurrency", "invoke"],
    ["invoke"],
  );
  const triggers = fn["triggers"] as readonly Entry[] | undefined;
  if (triggers) {
    shaped.set(
      "triggers",
      triggers
        .toSorted((a, b) => ordinal(triggerKey(a), triggerKey(b)))
        .map((trigger) =>
          trigger["kind"] === "cron"
            ? pick(trigger, [
                "kind",
                "cron",
                "time_zone",
                "description",
                "enabled",
              ])
            : pick(
                trigger,
                ["kind", "events", "description", "enabled"],
                ["events"],
              ),
        ),
    );
  }
  return shaped;
}

/**
 * Whether a webhook URL carries user info or a query, which the file holds only as an environment reference. Read from
 * the text, so an empty query counts, as it does in .NET.
 */
export function needsEnv(url: string): boolean {
  const [address = ""] = url.split("#", 1);
  const [authority = ""] = address
    .replace(/^[^:/?]+:\/\//, "")
    .split(/[/?]/, 1);
  return address.includes("?") || authority.includes("@");
}

function webhooksShape(webhooks: readonly Entry[], env: string[]): Json[] {
  let n = 0;
  return webhooks
    .toSorted((a, b) => ordinal(text(a, "url"), text(b, "url")))
    .map((hook) => {
      const shaped = pick(
        hook,
        ["url", "events", "description", "enabled"],
        ["events"],
      );
      if (needsEnv(text(hook, "url"))) {
        const variable = `WEBHOOK_URL_${++n}`;
        shaped.set("url", envRef(variable));
        env.push(variable);
      }
      return shaped;
    });
}

/** The `orvano.json` document for `answers`: every part, every field the format has, never a secret value. */
export function buildConfig(answers: ConfigAnswers): ConfigExport {
  const env: string[] = [];
  const document = new Map<string, Json>([
    ["$schema", "https://orvano.dev/schema/orvano.json"],
    ["version", 1],
    [
      "auth",
      new Map<string, Json>([
        [
          "sign_in_methods",
          pick(answers.signInMethods, [
            "password",
            "magic_link",
            "passcode",
            "sign_up",
          ]),
        ],
        ["security", securityShape(answers.security)],
        ["oauth_providers", providersShape(answers.oauthProviders, env)],
      ]),
    ],
    [
      "platforms",
      answers.platforms
        .toSorted(
          (a, b) =>
            ordinal(text(a, "type"), text(b, "type")) ||
            ordinal(text(a, "identifier"), text(b, "identifier")),
        )
        .map((platform) => pick(platform, ["type", "name", "identifier"])),
    ],
    [
      "storage",
      new Map([["buckets", keyed(answers.buckets, "name", bucketShape)]]),
    ],
    [
      "databases",
      answers.databases
        .filter((database) => database["name"] !== "default")
        .toSorted((a, b) => ordinal(text(a, "name"), text(b, "name")))
        .map((database) => pick(database, ["name", "type"])),
    ],
    ["database", new Map([["migrations", "orvano/migrations"]])],
    [
      "realtime",
      new Map([
        [
          "rooms",
          keyed(answers.rooms, "prefix", (room) =>
            pick(room, ["join", "send"], ["join", "send"]),
          ),
        ],
      ]),
    ],
    [
      "email",
      new Map([
        [
          "topics",
          keyed(answers.topics, "key", (topic) =>
            pick(topic, ["name", "description", "self_service"]),
          ),
        ],
        [
          "templates",
          keyed(answers.templates, "key", (template) =>
            pick(template, ["name", "description", "subject", "text", "html"]),
          ),
        ],
      ]),
    ],
    ["functions", keyed(answers.functions, "name", functionShape)],
    ["secrets", answers.secrets.map((s) => text(s, "name")).toSorted(ordinal)],
    ["webhooks", webhooksShape(answers.webhooks, env)],
  ]);
  return { document, env };
}
