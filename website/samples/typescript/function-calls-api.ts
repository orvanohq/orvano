// The code of a function (index.js on the node22 runtime, written here with its types) that reads a row with the
// short lived key Orvano hands to every call. The key acts like a server key of this project until the call ends,
// so add "orvano" to the function's package.json. Calls through ORVANO_API_URL leave the sandbox through Orvano's
// own route, never the internet.
import { createAdminClient } from "orvano/server";

export default async function handler(request: Request): Promise<Response> {
  const key = request.headers.get("orvano-key");
  const url = process.env.ORVANO_API_URL;
  const project = process.env.ORVANO_PROJECT_ID;
  if (!key || !url || !project) {
    return new Response("Not called by Orvano.", { status: 500 });
  }

  // Orvano-User-Id is set only when the caller sent a real access token; a caller cannot forge it.
  const userId = request.headers.get("orvano-user-id");
  if (!userId) {
    return Response.json({ error: "Sign in first." }, { status: 401 });
  }

  const orvano = createAdminClient({ url, project, apiKey: key });
  const profile = await orvano.row.get("default", "profiles", userId);

  // One JSON object per line becomes a structured log line with its level and fields.
  console.log(
    JSON.stringify({
      level: "info",
      message: "profile read",
      fields_count: Object.keys(profile).length,
    }),
  );
  return Response.json({ name: profile.name });
}
