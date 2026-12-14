// The deploy site scenario (spec 0081): the site has a production deployment that serves the built page, its public
// variable and a fallback for a path with no file, asked for on the server's own address with the site's host.

import { request } from "node:http";

import { jsonField, obj, text } from "../../src/api.ts";
import type { CheckContext } from "../../src/checks.ts";

interface Served {
  readonly status: number;
  readonly body: string;
}

// fetch never sends a Host of our choosing, and *.localhost may not resolve here, so ask the server's address with
// the site's host by hand.
function get(server: URL, host: string, path: string): Promise<Served> {
  return new Promise((resolve, reject) => {
    const sent = request(
      {
        host: server.hostname,
        port: server.port,
        path,
        method: "GET",
        headers: { Host: host },
        timeout: 30_000,
      },
      (response) => {
        const chunks: Buffer[] = [];
        response.on("data", (chunk: Buffer) => chunks.push(chunk));
        response.on("end", () => {
          resolve({
            status: response.statusCode ?? 0,
            body: Buffer.concat(chunks).toString("utf8"),
          });
        });
      },
    );
    sent.on("timeout", () => sent.destroy(new Error(`GET ${path} timed out`)));
    sent.on("error", reject);
    sent.end();
  });
}

export default async function check(t: CheckContext): Promise<void> {
  const name = `hello-${t.evalId}`;
  const site = await t.manage.send("GET", `/v1/sites/${name}`);
  t.expect(
    "site_exists",
    site.status === 200,
    `site ${name} answered ${site.status}`,
  );
  const body = obj(site.body);
  const production = text(body.production_deployment_id);
  t.expect(
    "production_deployment",
    production !== "",
    production !== ""
      ? "the site has a production deployment"
      : "the site has no production deployment",
  );
  const address = text(body.url);
  t.expect(
    "site_url",
    address !== "",
    `the site's url is ${address === "" ? "missing" : address}`,
  );

  const server = new URL(t.url);
  const host = new URL(address).host;
  const index = await get(server, host, "/");
  t.expect(
    "serves_index",
    index.status === 200 && /<html/i.test(index.body),
    `GET / on the site answered ${index.status}`,
  );
  t.expect(
    "loads_env",
    index.body.includes("/__orvano/env.js") ||
      index.body.includes("/__orvano/env.json") ||
      /__orvano\/env/.test(await assets(server, host, index.body)),
    "the page loads its public variables from /__orvano/env",
  );
  const env = await get(server, host, "/__orvano/env.json");
  const greeting = jsonField(env.body, "GREETING");
  t.expect(
    "greeting_variable",
    greeting === "hello-eval",
    `/__orvano/env.json answered ${env.status} with GREETING ${JSON.stringify(greeting)}`,
  );
  const deep = await get(server, host, "/some/client/route");
  t.expect(
    "spa_fallback",
    deep.status === 200 && /<html/i.test(deep.body),
    `a path with no file answered ${deep.status}`,
  );
}

// The page's own scripts, for a page that fetches /__orvano/env.json from its bundle instead of a script tag.
async function assets(
  server: URL,
  host: string,
  html: string,
): Promise<string> {
  const sources = [...html.matchAll(/<script[^>]+src="([^"]+)"/g)].map(
    (m) => m[1] ?? "",
  );
  let all = "";
  for (const src of sources.filter((s) => s.startsWith("/"))) {
    all += (await get(server, host, src)).body;
  }
  return all;
}
