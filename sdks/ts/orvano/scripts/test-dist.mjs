// Checks the package as npm would get it (spec 0019, AC-16): packs it, checks the packed exports point at dist/ and
// that every file they name exists, imports the built entry points in Node, and type checks a consumer against the
// packed types with Node types and no DOM lib. Run `pnpm --filter orvano build` first.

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
export async function run(): Promise<void> {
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
