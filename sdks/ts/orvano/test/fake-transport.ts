import type { ApiCall, Transport, WriteOptions } from "../src/core/index.ts";

/** One call the fake saw: the `ApiCall` and the options the method passed on. */
export type SeenCall = { call: ApiCall; options: WriteOptions | undefined };

/**
 * A transport that records every call and answers from a queue, so a test can check the exact `ApiCall` a generated
 * method makes (spec 0015, AC-18). An `Error` in the queue is thrown instead of answered.
 */
export class FakeTransport implements Transport {
  readonly calls: SeenCall[] = [];
  readonly #answers: unknown[];

  constructor(...answers: unknown[]) {
    this.#answers = answers;
  }

  request<T>(call: ApiCall, options?: WriteOptions): Promise<T> {
    this.calls.push({ call, options });
    const answer = this.#answers.shift();
    if (answer instanceof Error) {
      return Promise.reject(answer);
    }

    return Promise.resolve(answer as T);
  }

  /** The only call seen; fails when there was not exactly one. */
  get only(): SeenCall {
    if (this.calls.length !== 1) {
      throw new Error(`Expected one call, saw ${this.calls.length}.`);
    }

    return this.calls[0]!;
  }
}
