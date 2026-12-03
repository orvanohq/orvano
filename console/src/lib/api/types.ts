// Hand written types for the endpoints the console calls (specs 0010, 0011 and 0012). The TypeScript SDK replaces them at feature 21.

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
  /**
   * `member` in the organization; `pending` while waiting to become a member (right after the claim or joining);
   * `none` once removed (spec 0011).
   */
  access: "member" | "pending" | "none";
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

/** A cursor page of a list endpoint (spec 0006). */
export type Page<T> = {
  data: T[];
  next_cursor: string | null;
};

/** A member of `GET /v1/members` (spec 0011). */
export type MemberBody = {
  id: string;
  account_id: string;
  /** `null` only while a removal is finishing. */
  email: string | null;
  name: string | null;
  role: MemberRole;
  created_at: string;
  updated_at: string;
  last_seen_at: string | null;
};

/** An invitation of `GET /v1/invitations` (spec 0011). */
export type InvitationBody = {
  id: string;
  email: string;
  role: MemberRole;
  invited_by: { account_id: string; name: string } | null;
  created_at: string;
  updated_at: string;
  expires_at: string;
  expired: boolean;
};

/** `POST /v1/invitations`: the invitation with its one time link. */
export type InvitationCreatedBody = InvitationBody & {
  token: string | null;
  accept_url: string | null;
  replaced: boolean;
};

/** `GET /v1/invitation`: what an invite link offers. */
export type InvitationPreview = {
  email: string;
  role: MemberRole;
  organization: { name: string };
  invited_by_name: string | null;
  expires_at: string;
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

/** A project of `GET /v1/projects` (spec 0012). */
export type ProjectBody = {
  id: string;
  organization_id: string;
  name: string;
  created_at: string;
  updated_at: string;
};

export type PlatformType = "web" | "ios" | "android";

/** A platform of `GET /v1/platforms` (spec 0012). */
export type PlatformBody = {
  id: string;
  project_id: string;
  type: PlatformType;
  name: string;
  identifier: string;
  created_at: string;
  updated_at: string;
};

/** Whether a key may be used now (spec 0013). */
export type ApiKeyStatus = "live" | "expired" | "revoked";

/** A server key of `GET /v1/api_keys` (spec 0013). Never its secret. */
export type ApiKeyBody = {
  id: string;
  project_id: string;
  name: string;
  scopes: string[];
  secret_hint: string;
  status: ApiKeyStatus;
  expires_at: string | null;
  revoked_at: string | null;
  last_used_at: string | null;
  rolled_to_id: string | null;
  created_at: string;
  updated_at: string;
};

/** The answer of a create or a roll: the key and its secret, shown this once. */
export type NewApiKeyBody = ApiKeyBody & { secret: string | null };
