// Checks the package as npm would get it (spec 0019, AC-16): packs it, checks the packed exports point at dist/ and
// that every file they name exists, imports the built entry points in Node, and type checks a consumer against the
// packed types with Node types and no DOM lib. Spec 0023 (AC-16) adds the three Next.js entries: their exports, the
// "use client" directive in the built client modules, importing the server and proxy entries in Node, and a Next.js
// consumer. Run `pnpm --filter orvano build` first.

import { execFileSync } from "node:child_process";
import {
  existsSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  readdirSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const work = mkdtempSync(join(tmpdir(), "orvano-dist-"));
const failures = [];

function check(condition, message) {
  if (!condition) {
    failures.push(message);
  }
}

try {
  if (!existsSync(join(root, "dist/index.js"))) {
    throw new Error(
      "dist/ is missing: run `pnpm --filter orvano build` first.",
    );
  }

  execFileSync("pnpm", ["pack", "--pack-destination", work], {
    cwd: root,
    stdio: "pipe",
  });
  const tarball = readdirSync(work).find((name) => name.endsWith(".tgz"));
  if (tarball === undefined) {
    throw new Error("pnpm pack wrote no tarball.");
  }
  execFileSync("tar", ["-xzf", tarball], { cwd: work });
  const unpacked = join(work, "package");
  const manifest = JSON.parse(
    readFileSync(join(unpacked, "package.json"), "utf8"),
  );

  // Every path the packed exports and types name is on dist/ and exists.
  const paths = [];
  const walk = (value) => {
    if (typeof value === "string") {
      paths.push(value);
    } else if (value !== null && typeof value === "object") {
      Object.values(value).forEach(walk);
    }
  };
  walk(manifest.exports);
  walk(manifest.types);
  check(paths.length > 0, "the packed package.json has no exports");
  for (const path of paths) {
    check(path.startsWith("./dist/"), `packed export ${path} is not on dist/`);
    check(
      existsSync(join(unpacked, path)),
      `packed export ${path} does not exist`,
    );
  }
  check(!existsSync(join(unpacked, "src")), "the package holds src/");
  check(existsSync(join(unpacked, "LICENSE")), "the package has no LICENSE");
  check(
    existsSync(join(unpacked, "README.md")),
    "the package has no README.md",
  );

  // The packed server entry puts the server runtimes before the app ones, and the app ones throw.
  const server = manifest.exports?.["./server"] ?? {};
  const order = Object.keys(server);
  for (const runtime of [
    "workerd",
    "edge-light",
    "worker",
    "deno",
    "bun",
    "node",
  ]) {
    check(
      server[runtime] === "./dist/server.js",
      `./server ${runtime} is not ./dist/server.js`,
    );
    check(
      order.indexOf(runtime) < order.indexOf("browser"),
      `./server ${runtime} comes after browser`,
    );
  }
  check(
    server.browser === "./dist/server-browser.js",
    "./server browser is not the throwing module",
  );
  check(
    server["react-native"] === "./dist/server-browser.js",
    "./server react-native is not the throwing module",
  );

  // The built entry points load in Node and export what the docs promise.
  const client = await import(
    pathToFileURL(join(unpacked, "dist/index.js")).href
  );
  for (const name of [
    "createClient",
    "createTransport",
    "OrvanoError",
    "OrvanoApiError",
    "OrvanoNetworkError",
    "isOrvanoError",
    "walkPages",
    "createClientServices",
    "AuthService",
  ]) {
    check(
      typeof client[name] === "function",
      `dist/index.js does not export ${name}`,
    );
  }
  const serverModule = await import(
    pathToFileURL(join(unpacked, "dist/server.js")).href
  );
  for (const name of [
    "createAdminClient",
    "createTransport",
    "createServerServices",
    "UserServerService",
  ]) {
    check(
      typeof serverModule[name] === "function",
      `dist/server.js does not export ${name}`,
    );
  }
  let threw = false;
  try {
    await import(pathToFileURL(join(unpacked, "dist/server-browser.js")).href);
  } catch (error) {
    threw = error instanceof client.OrvanoError;
  }
  check(threw, "dist/server-browser.js does not throw OrvanoError");

  // The Next.js entries (spec 0023, AC-16): exported, client modules marked, server and proxy load outside a request.
  for (const [entry, file] of [
    ["./next", "./dist/next/server.js"],
    ["./next/proxy", "./dist/next/proxy.js"],
    ["./next/client", "./dist/next/client.js"],
    ["./react", "./dist/react.js"],
  ]) {
    check(
      manifest.exports?.[entry]?.default === file,
      `${entry} is not ${file}`,
    );
    check(
      manifest.exports?.[entry]?.types === file.replace(/\.js$/, ".d.ts"),
      `${entry} has no types beside ${file}`,
    );
  }
  for (const peer of ["next", "react"]) {
    check(
      manifest.peerDependenciesMeta?.[peer]?.optional === true,
      `the peer ${peer} is not optional`,
    );
  }
  check(manifest.dependencies === undefined, "the package has dependencies");
  for (const file of [
    "dist/next/client.js",
    "dist/next/client/provider-client.js",
    "dist/react.js",
    "dist/react/hooks.js",
  ]) {
    check(
      readFileSync(join(unpacked, file), "utf8").startsWith('"use client";'),
      `${file} does not start with "use client"`,
    );
  }
  // The peers resolve from the workspace, as an app's node_modules would hold them.
  mkdirSync(join(unpacked, "node_modules/@types"), { recursive: true });
  for (const peer of ["next", "react", "react-dom", "@types/react"]) {
    symlinkSync(
      join(root, "node_modules", peer),
      join(unpacked, "node_modules", peer),
      "dir",
    );
  }
  const nextServer = await import(
    pathToFileURL(join(unpacked, "dist/next/server.js")).href
  );
  for (const name of [
    "createServerClient",
    "createRouteHandlers",
    "OrvanoProvider",
  ]) {
    check(
      typeof nextServer[name] === "function",
      `dist/next/server.js does not export ${name}`,
    );
  }
  const nextProxy = await import(
    pathToFileURL(join(unpacked, "dist/next/proxy.js")).href
  );
  check(
    typeof nextProxy.orvanoProxy === "function",
    "dist/next/proxy.js does not export orvanoProxy",
  );

  // A consumer type checks against the packed types with Node types and no DOM lib.
  const consumer = join(work, "consumer");
  mkdirSync(join(consumer, "node_modules"), { recursive: true });
  symlinkSync(unpacked, join(consumer, "node_modules/orvano"), "dir");
  writeFileSync(
    join(consumer, "index.ts"),
    `import { createClient, createTransport, isOrvanoError, type SessionStore } from "orvano";
import { createAdminClient } from "orvano/server";

const storage: SessionStore = new Map<string, string>() as unknown as SessionStore;
const client = createClient({ url: "https://orvano.example.com", project: "prj_01", storage });
const transport = createTransport({ url: "/", credentials: "same-origin", credential: { headers: () => ({}) } });
const admin = createAdminClient({ url: "https://orvano.example.com", project: "prj_01", apiKey: process.env.KEY ?? "" });
const notes = admin.realtime.channel("db.notes", { filter: { done: false } });
notes.on("event", (event) => event.id);
client.realtime.presence("doc.1").track({ name: "a" });
export async function run(): Promise<void> {
  for await (const message of notes) {
    if (message.type === "resync") {
      break;
    }
  }
  try {
    await client.auth.signInWithPassword({ email: "a@example.com", password: "a long password" });
    const state = await client.session.get();
    state?.accessTokenExpiresAt.getTime();
    await admin.user.get("usr_1");
    await transport.request({ operation: "x", method: "GET", path: "/", authenticated: false, projectScope: "none", idempotent: false, dryRun: false, secretResponse: false });
  } catch (error) {
    if (isOrvanoError(error, "auth.invalid_credentials")) {
      console.log(error.hint);
    }
  }
}
`,
  );
  writeFileSync(
    join(consumer, "tsconfig.json"),
    JSON.stringify({
      compilerOptions: {
        strict: true,
        noEmit: true,
        module: "nodenext",
        moduleResolution: "nodenext",
        target: "ES2022",
        lib: ["ES2022"],
        types: ["node"],
        typeRoots: [join(root, "node_modules/@types")],
        skipLibCheck: false,
      },
      files: ["index.ts"],
    }),
  );
  try {
    execFileSync(join(root, "node_modules/.bin/tsc"), ["-p", consumer], {
      stdio: "pipe",
    });
  } catch (error) {
    failures.push(
      `the consumer does not type check without DOM:\n${error.stdout?.toString() ?? error}`,
    );
  }

  // A Next.js app type checks against the three entries (with DOM, as a Next app has).
  const nextApp = join(work, "next-app");
  mkdirSync(join(nextApp, "node_modules/@types"), { recursive: true });
  symlinkSync(unpacked, join(nextApp, "node_modules/orvano"), "dir");
  for (const peer of ["next", "react", "@types/react"]) {
    symlinkSync(
      join(root, "node_modules", peer),
      join(nextApp, "node_modules", peer),
      "dir",
    );
  }
  writeFileSync(
    join(nextApp, "index.ts"),
    `import { createElement } from "react";
import { createRouteHandlers, createServerClient, OrvanoProvider, type ServerClient } from "orvano/next";
import { orvanoProxy } from "orvano/next/proxy";
import { useOrvano, useSession, useRealtime as useLive, type BrowserSessionState } from "orvano/next/client";
import { createClient } from "orvano";
import { useRealtime, usePresence, useBroadcast, useRealtimeStatus } from "orvano/react";
import { NextResponse, type NextRequest } from "next/server.js";

export const { GET, POST } = createRouteHandlers();
export function proxy(request: NextRequest): Promise<NextResponse> {
  return orvanoProxy(request, { respond: (headers) => NextResponse.next({ request: { headers } }) });
}
export async function read(): Promise<string | null> {
  const orvano: ServerClient = await createServerClient();
  const current = await orvano.session.get();
  await orvano.handleEmailLink({ orvano_token: "t", orvano_action: ["magic_link"] });
  return current?.user.email ?? null;
}
export const layout = createElement(OrvanoProvider, { apiPath: "/api/orvano" }, null);
export function useWho(): string | null {
  const state: BrowserSessionState = useSession();
  const client = useOrvano();
  void client.session.signOut({ everywhere: true });
  return state.status === "signed_in" ? state.user.email : null;
}
export function useNotes(): string {
  const client = useOrvano();
  const { status } = useLive(client.realtime, "db.notes", { onEvent: (event) => event.id });
  const other = createClient({ url: "https://orvano.example.com", project: "prj_01", webSocket: WebSocket });
  useRealtime(other.realtime, "account", { onResync: (reason) => reason });
  const { members } = usePresence(other.realtime, "doc.1", { state: { name: "a" } });
  const { send } = useBroadcast(other.realtime, "doc.1");
  send("wave", { at: members.length });
  return status + useRealtimeStatus(other.realtime);
}
`,
  );
  writeFileSync(
    join(nextApp, "tsconfig.json"),
    JSON.stringify({
      compilerOptions: {
        strict: true,
        noEmit: true,
        module: "nodenext",
        moduleResolution: "nodenext",
        target: "ES2022",
        lib: ["ES2022", "DOM"],
        types: ["node"],
        typeRoots: [join(root, "node_modules/@types")],
        skipLibCheck: true,
      },
      files: ["index.ts"],
    }),
  );
  try {
    execFileSync(join(root, "node_modules/.bin/tsc"), ["-p", nextApp], {
      stdio: "pipe",
    });
  } catch (error) {
    failures.push(
      `the Next.js consumer does not type check:\n${error.stdout?.toString() ?? error}`,
    );
  }
} finally {
  rmSync(work, { recursive: true, force: true });
}

if (failures.length > 0) {
  console.error(`test:dist failed:\n- ${failures.join("\n- ")}`);
  process.exit(1);
}
console.log(
  "test:dist passed: the packed package exports dist/, loads in Node and type checks without DOM.",
);
