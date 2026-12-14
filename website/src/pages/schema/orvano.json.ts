import type { APIRoute } from "astro";
import schema from "../../../../contract/orvano.schema.json?raw";

// The orvano.json JSON Schema (spec 0075, AC-4) at https://orvano.dev/schema/orvano.json, the $schema every pulled
// file names. It serves the bytes the contract export copies from Orvano.Wire, the same schema the CLI checks with.
export const GET: APIRoute = () =>
  new Response(schema, {
    headers: { "Content-Type": "application/schema+json; charset=utf-8" },
  });
