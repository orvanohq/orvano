// app/api/orvano/[action]/route.ts: the token and sign-out routes your client components use.
import { createRouteHandlers } from "orvano/next";

export const { GET, POST } = createRouteHandlers();
