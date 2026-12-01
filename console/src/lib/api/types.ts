// Hand written types for the endpoints the console calls (spec 0010). The TypeScript SDK replaces them at feature 21.

/** `GET /v1/setup`. */
export type SetupStatus = {
  claimed: boolean;
};

export type MemberRole = "admin" | "developer" | "viewer";

/** The session body of `GET /v1/account/session`, the claim and sign in. */
export type SessionBody = {
  session: {
    id: string;
    created_at: string;
    last_seen_at: string;
    idle_expires_at: string;
    expires_at: string;
  };
  account: {
    id: string;
    email: string;
    name: string;
    created_at: string;
  };
  organization: { id: string; name: string; slug: string } | null;
  role: MemberRole | null;
  csrf_token: string | null;
};

/** `PATCH /v1/account`. */
export type AccountBody = {
  id: string;
  email: string;
  name: string;
  created_at: string;
  updated_at: string;
  password_changed_at: string;
};

/** One bad field of a `request.validation_failed` problem. */
export type FieldProblem = {
  in: string;
  field: string;
  code: string;
  detail: string;
};

/** An `application/problem+json` body (spec 0006). */
export type ProblemBody = {
  type: string;
  title: string;
  status: number;
  code: string;
  detail: string;
  hint: string;
  docs_url: string;
  request_id: string;
  errors?: FieldProblem[];
};
