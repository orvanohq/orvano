// The realtime error (spec 0048, AC-15): a refusal the server sent, a close, or a check the SDK made before sending.

import { OrvanoError, type ErrorCode } from "../errors.ts";

/** What an `OrvanoRealtimeError` is built from. */
export type RealtimeErrorInit = {
  readonly code: ErrorCode;
  readonly message: string;
  readonly hint?: string | null;
  readonly field?: string | null;
  readonly closeCode?: number | null;
};

/**
 * A realtime failure: a channel the server refused or ended, a connection it closed, or a message the SDK would not
 * send. Branch on `code` (`realtime.channel_not_found`, `realtime.project_gone`, `realtime.payload_too_large`, …).
 */
export class OrvanoRealtimeError extends OrvanoError {
  override readonly code: ErrorCode;
  /** What to do about it, when the server said. */
  readonly hint: string | null;
  /** The field the error is about, such as a filter column. */
  readonly field: string | null;
  /** The WebSocket close code, when the error ended the connection. */
  readonly closeCode: number | null;

  constructor(init: RealtimeErrorInit) {
    super(init.message, { code: init.code });
    this.name = "OrvanoRealtimeError";
    this.code = init.code;
    this.hint = init.hint ?? null;
    this.field = init.field ?? null;
    this.closeCode = init.closeCode ?? null;
  }
}
