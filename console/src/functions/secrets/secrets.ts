"use client";

import { useInfiniteQuery } from "@tanstack/react-query";
import { z } from "zod";

import { management } from "@/lib/api/transport";

import { inProject } from "../functions";

/** The cache key of the project's secret names (spec 0068, AC-15). Values never reach the cache. */
export function secretsKey(project: string) {
  return ["function-secrets", project] as const;
}

/** `secret.list`, 50 a page: names and dates only. */
export function useSecretsQuery(project: string) {
  return useInfiniteQuery({
    queryKey: secretsKey(project),
    queryFn: ({ pageParam, signal }) =>
      management.secret.list(
        pageParam ? { cursor: pageParam, limit: 50 } : { limit: 50 },
        inProject(project, signal),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `secret.set`: creates or replaces. The value goes only here. */
export function setSecret(project: string, name: string, value: string) {
  return management.secret.set({ name, value }, inProject(project));
}

/** `secret.delete`. */
export function deleteSecret(project: string, name: string) {
  return management.secret.delete(name, inProject(project));
}

/** The server's name rule (spec 0060, AC-7). */
export const secretNamePattern = /^[A-Za-z_][A-Za-z0-9_]{0,127}$/;

const reserved = new Set([
  "PORT",
  "HOME",
  "PATH",
  "HTTP_PROXY",
  "HTTPS_PROXY",
  "NO_PROXY",
]);

/** A name the sandbox keeps for itself (spec 0060, AC-7): its own variables and every `ORVANO_` name, in any case. */
export function isReservedSecretName(name: string): boolean {
  const upper = name.toUpperCase();
  return reserved.has(upper) || upper.startsWith("ORVANO_");
}

/** The most UTF-8 bytes a value holds (spec 0060, AC-7). */
export const maxValueBytes = 32_768;

const encoder = new TextEncoder();

export const secretSchema = z.object({
  name: z
    .string()
    .min(1, "Enter a name.")
    .regex(
      secretNamePattern,
      "Use letters, digits and _, starting with a letter or _, at most 128 characters.",
    )
    .refine(
      (name) => !isReservedSecretName(name),
      "Orvano keeps this name for the sandbox. Choose another.",
    ),
  value: z
    .string()
    .min(1, "Enter a value.")
    .refine(
      (v) => !v.includes("\u0000"),
      "The value cannot hold a NUL character.",
    )
    .refine(
      (v) => encoder.encode(v).length <= maxValueBytes,
      `Use at most ${maxValueBytes.toLocaleString()} bytes.`,
    ),
});

export type SecretValues = z.infer<typeof secretSchema>;
