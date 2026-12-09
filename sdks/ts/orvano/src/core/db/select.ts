// The type level `select` parser (spec 0036, AC-10). It reads a literal select string the way the Rows API does
// (spec 0032, "Query grammar") and answers the row shape it selects, or the first problem it finds. Everything here is
// types only: the runtime sends the string as given, whitespace dropped.

import type { QueryTable } from "./database.ts";

/** At most this many expansions in one select (spec 0032). */
type MaxExpansions = 10;

type Strip<S extends string> = S extends `${infer A} ${infer B}`
  ? Strip<`${A}${B}`>
  : S extends `${infer A}\n${infer B}`
    ? Strip<`${A}${B}`>
    : S extends `${infer A}\t${infer B}`
      ? Strip<`${A}${B}`>
      : S extends `${infer A}\r${infer B}`
        ? Strip<`${A}${B}`>
        : S;

type Star = { t: "star" };
type Col<N extends string> = { t: "col"; name: N };
type Exp<K extends string, C extends string, F extends string> = {
  t: "exp";
  key: K;
  col: C;
  fields: F;
};
type Bad<M extends string> = { t: "bad"; msg: M };
type Item = Star | Col<string> | Exp<string, string, string> | Bad<string>;

type Single<A extends string> = A extends ""
  ? Bad<"an empty field (two commas in a row, or a comma at an end)">
  : A extends "*"
    ? Star
    : A extends `${string})${string}`
      ? Bad<`${A} has a ) with no (`>
      : A extends `${string}:${string}`
        ? Bad<`${A} needs a field list: key:column(fields)`>
        : Col<A>;

type Expansion<
  Head extends string,
  Inner extends string,
> = Inner extends `${string}(${string}`
  ? Bad<`${Head}(...) nests a field list, but expansions go one level deep`>
  : Head extends `${infer K}:${infer C}`
    ? K extends ""
      ? Bad<`${Head}(...) has an empty key`>
      : Exp<K, C, Inner>
    : Head extends `${infer C}_id`
      ? C extends ""
        ? Bad<`${Head}(...) needs a key: key:${Head}(fields)`>
        : Exp<C, Head, Inner>
      : Bad<`${Head}(...) needs a key, since ${Head} does not end in _id: key:${Head}(fields)`>;

type Items<
  S extends string,
  Acc extends Item[] = [],
> = S extends `${infer A},${infer Rest}`
  ? A extends `${string}(${string}`
    ? ExpansionItem<S, Acc>
    : Items<Rest, [...Acc, Single<A>]>
  : S extends `${string}(${string}`
    ? ExpansionItem<S, Acc>
    : [...Acc, Single<S>];

type ExpansionItem<
  S extends string,
  Acc extends Item[],
> = S extends `${infer Head}(${infer Inner})${infer After}`
  ? After extends ""
    ? [...Acc, Expansion<Head, Inner>]
    : After extends `,${infer Rest}`
      ? Items<Rest, [...Acc, Expansion<Head, Inner>]>
      : [...Acc, Bad<`${Head}(${Inner}) must be followed by a comma`>]
  : [...Acc, Bad<`${S} has a ( with no )`>];

type FieldList<
  S extends string,
  Acc extends string[] = [],
> = S extends `${infer A},${infer Rest}`
  ? FieldList<Rest, [...Acc, A]>
  : [...Acc, S];

type HasStar<L extends Item[]> = Star extends L[number] ? true : false;
type ColNames<L extends Item[]> = Extract<L[number], Col<string>>["name"];
type Exps<L extends Item[]> = Extract<L[number], Exp<string, string, string>>;
type ExpCount<L extends Item[], N extends unknown[] = []> = L extends [
  infer H,
  ...infer R extends Item[],
]
  ? H extends Exp<string, string, string>
    ? ExpCount<R, [...N, 0]>
    : ExpCount<R, N>
  : N["length"];

/** The first problem with a list of target fields, or `never`. */
type FieldProblem<
  Target,
  Col extends string,
  L extends string[],
  Seen extends string = never,
> = L extends [infer H extends string, ...infer R extends string[]]
  ? H extends ""
    ? `${Col}(...) has an empty field`
    : H extends "*"
      ? `${Col}(...) mixes * with other fields`
      : H extends keyof Target
        ? H extends Seen
          ? `${Col}(...) names ${H} twice`
          : FieldProblem<Target, Col, R, Seen | H>
        : `${Col}(...) names ${H}, which is not a column of the related table`
  : never;

/** The first problem with the items, walking them in order, or `never`. */
type Problem<
  T extends QueryTable,
  L extends Item[],
  All extends Item[],
  Seen extends string = never,
  Stars extends boolean = false,
> = L extends [infer H, ...infer R extends Item[]]
  ? H extends Bad<infer M>
    ? M
    : H extends Star
      ? Stars extends true
        ? "* is answered twice"
        : [ColNames<All>] extends [never]
          ? Problem<T, R, All, Seen, true>
          : `${ColNames<All>} is answered twice (* holds every column)`
      : H extends Col<infer N>
        ? N extends keyof T["row"]
          ? N extends Seen
            ? `${N} is answered twice`
            : Problem<T, R, All, Seen | N, Stars>
          : `${N} is not a column of this table`
        : H extends Exp<infer K, infer C, infer F>
          ? C extends keyof T["columns"]
            ? T["columns"][C] extends "relation"
              ? K extends Seen | ColNames<All>
                ? `${K} is answered twice`
                : HasStar<All> extends true
                  ? K extends keyof T["row"]
                    ? `${K} is answered twice (* holds the column ${K})`
                    : ExpProblem<T, R, All, Seen, Stars, K, C, F>
                  : ExpProblem<T, R, All, Seen, Stars, K, C, F>
              : `${C} is not a relation, so it cannot be expanded`
            : `${C} is not a column of this table`
          : Problem<T, R, All, Seen, Stars>
  : ExpCount<All> extends 0 | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9 | MaxExpansions
    ? never
    : `more than ${MaxExpansions} expansions`;

type ExpProblem<
  T extends QueryTable,
  R extends Item[],
  All extends Item[],
  Seen extends string,
  Stars extends boolean,
  K extends string,
  C extends string,
  F extends string,
> = F extends ""
  ? `${C}() has no fields`
  : F extends "*"
    ? Problem<T, R, All, Seen | K, Stars>
    : [FieldProblem<T["targets"][C], C, FieldList<F>>] extends [never]
      ? Problem<T, R, All, Seen | K, Stars>
      : FieldProblem<T["targets"][C], C, FieldList<F>>;

type Simplify<O> = { [K in keyof O]: O[K] } & {};

type Expanded<T extends QueryTable, E> =
  E extends Exp<infer K, infer C, infer F>
    ? {
        [P in K]:
          | (F extends "*"
              ? T["targets"][C]
              : Pick<
                  T["targets"][C],
                  FieldList<F>[number] & keyof T["targets"][C]
                >)
          | null;
      }
    : never;

type UnionToIntersection<U> = (
  U extends unknown ? (u: U) => void : never
) extends (i: infer I) => void
  ? I
  : never;

type Shape<T extends QueryTable, L extends Item[]> = Simplify<
  (HasStar<L> extends true ? T["row"] : unknown) &
    Pick<T["row"], ColNames<L> & keyof T["row"]> &
    ([Exps<L>] extends [never]
      ? unknown
      : UnionToIntersection<Expanded<T, Exps<L>>>)
>;

type Parsed<T extends QueryTable, S extends string> =
  Strip<S> extends ""
    ? { problem: "an empty select: leave select out for every column" }
    : Items<Strip<S>> extends infer L extends Item[]
      ? [Problem<T, L, L>] extends [never]
        ? { shape: Shape<T, L> }
        : { problem: Problem<T, L, L> }
      : { shape: Record<string, unknown> };

/** The row shape a select string answers on table `T`. */
export type SelectResult<
  T extends QueryTable,
  S extends string,
> = T["mode"] extends "typed"
  ? string extends S
    ? Record<string, unknown>
    : Parsed<T, S> extends { shape: infer R }
      ? R
      : Record<string, unknown>
  : T["mode"] extends "row"
    ? T["row"]
    : Record<string, unknown>;

/**
 * `unknown` for a select the compiler accepts; for one with a problem, an object naming it, which a string can never
 * be, so the call fails to compile with the problem in the message.
 */
export type SelectCheck<
  T extends QueryTable,
  S extends string,
> = T["mode"] extends "typed"
  ? string extends S
    ? unknown
    : Parsed<T, S> extends { problem: infer P extends string }
      ? { "select problem": P }
      : unknown
  : unknown;
