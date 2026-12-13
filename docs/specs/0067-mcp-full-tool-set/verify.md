# Verify: MCP full tool set · spec 0067

You can run these against a real Orvano. The SDK test server gives you one with Postgres and Mailpit (`dotnet run --project tools/Orvano.SdkTestServer`); its file holds the URL, the project and a CLI token (`cli_token`, the admin) that issues agent tokens and approves. Every MCP call below is a `POST /mcp` JSON-RPC `tools/call` with `Authorization: Bearer ora_…`.

## Logs

- [x] A token with `database.read` and `logs.read` lists `get_logs` and `explain_error` in `tools/list` → both present → AC-1
- [x] `query_rows` on a missing table, then `explain_error` with the result's `Request ID:` (poll up to 10 seconds) → `error.code` is `db.table_not_found`, with its hint → AC-3
- [x] `get_logs` → the failed request's entry is in `data` → AC-2
- [x] A token with only `database.read` → neither tool listed, `get_logs` answers `auth.scope_required` → AC-1

## Auth

- [x] `list_users`, `get_auth_config`, `create_test_user` with `dry_run: true` then for real → answers, the dry run writes no user → AC-4
- [x] `configure_auth` with `sign_up: false` from a token without `admin` → `agent.approval_required`, sign up unchanged; with `admin` → saved, and the audit log shows `sign_in_methods.updated` by the agent → AC-5

## Email

- [x] `create_email_template`, then `send_test_email` → `to` is `null`, Mailpit has the email at the issuer's address → AC-6, AC-7

## Webhooks

- [x] `create_webhook` from an `admin` agent → `secret` is `null`; `POST /v1/webhooks/{id}/rotate_secret` with the agent token → `403` → AC-8, AC-9

## Deletes

- [x] `delete_bucket` → `pending_approval`, the bucket still listed; `GET /v1/approvals/{id}` as the admin shows the plain preview lines; approve → the bucket is gone and the audit row of `bucket.deleted` names the admin and the approval → AC-10, AC-11, AC-12
- [x] `delete_function`, then a new trigger on that function, then approve → `409` `approval.stale`, the function still there → AC-13
- [x] `DELETE /v1/storage/buckets/{bucket}` with an agent token → `403` `auth.forbidden` → AC-14

## Every tool

- [x] A token with every scope and `admin` → `tools/list` holds the 50 names; `initialize` instructions name `explain_error`; the overview's `next_steps` hold the `logs.read` hint → AC-15
- [x] A dry run only token → `create_webhook` without `dry_run` answers `agent_token.dry_run_only`, with it the envelope → AC-16
- [x] `GET /v1/contract/openapi` → holds `bucket.request_delete`, `function.request_delete` and `log.explain` → AC-17

## Commands

- [x] `dotnet run --project server/src/Orvano.Host --no-launch-profile -- contract export --check` → the contract is current → AC-17
- [x] `dotnet run --project tools/Orvano.SdkGen -- generate --check` → the SDKs are current → AC-17
- [x] `dotnet test` on `McpLogToolTests`, `McpAppToolTests`, `McpDeleteApprovalTests`, `McpToolMatrixTests` → all pass → AC-1 to AC-16
- [x] `pnpm --filter @orvano/console test:e2e` (approvals, keys, agent tokens) and `pnpm --filter @orvano/website typecheck` → pass → AC-17

## Acceptance criteria coverage

- AC-1 to AC-3 logs · AC-4, AC-5 auth · AC-6, AC-7 email · AC-8, AC-9 webhooks and the secret rule · AC-10 to AC-14 deletes · AC-15 to AC-17 every tool and surfaces
