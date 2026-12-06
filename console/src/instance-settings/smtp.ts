"use client";

import { useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type {
  SmtpSettings,
  TestEmail,
  UpdateSmtpSettingsRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of the instance's SMTP settings; every change replaces it. */
export const smtpSettingsKey = ["smtp-settings"] as const;

/** `GET /v1/email/smtp` (spec 0017, AC-1): the one settings row, or `configured: false`. Never the password. */
export function useSmtpSettingsQuery() {
  return useQuery({
    queryKey: smtpSettingsKey,
    queryFn: ({ signal }) => management.smtpSettings.get({ signal }),
    retry: false,
  });
}

/** `PATCH /v1/email/smtp`: sends only the fields given; for `password`, `null` removes it. */
export function saveSmtpSettings(
  body: UpdateSmtpSettingsRequest,
): Promise<SmtpSettings> {
  return management.smtpSettings.update(body);
}

/** `DELETE /v1/email/smtp`: removes the settings and the saved password. */
export function deleteSmtpSettings(): Promise<void> {
  return management.smtpSettings.delete();
}

/** `POST /v1/email/smtp/test` (AC-3): one email through the saved settings; a `502` carries the SMTP error. */
export function sendSmtpTest(to: string): Promise<TestEmail> {
  return management.smtpSettings.test({ to });
}

/** The three security modes, with the words the select shows (spec 0017, "Console"). */
export const securityOptions = [
  { value: "starttls", label: "STARTTLS (port 587)" },
  { value: "tls", label: "TLS (port 465)" },
  { value: "none", label: "None (no encryption)" },
] as const;

export type Security = (typeof securityOptions)[number]["value"];

const noControl = (value: string) => !/[\u0000-\u001f\u007f]/.test(value);

// The browser checks only what helps you type; the server checks every rule of AC-2 again and its field errors land
// on the same fields.
export const smtpSchema = z.object({
  host: z
    .string()
    .trim()
    .min(1, "Enter the SMTP server's host name.")
    .max(253, "A host name has at most 253 characters.")
    .refine(
      (v) => !/[\s/:]/.test(v),
      "Enter the host name only, with no scheme, path, port or space.",
    ),
  port: z
    .string()
    .trim()
    .min(1, "Enter the port.")
    .refine(
      (v) => /^\d+$/.test(v) && Number(v) >= 1 && Number(v) <= 65535,
      "Enter a port from 1 to 65535.",
    ),
  security: z.enum(["starttls", "tls", "none"]),
  username: z
    .string()
    .max(256, "A username has at most 256 characters.")
    .refine(noControl, "Remove the control characters."),
  password: z.string().max(1024, "A password has at most 1,024 characters."),
  removePassword: z.boolean(),
  fromAddress: z
    .string()
    .trim()
    .min(1, "Enter the address emails are sent from.")
    .max(254, "An email address has at most 254 characters.")
    .refine(
      (v) => /^[^\s@]+@[^\s@]+$/.test(v),
      "Enter an email address, like auth@example.com.",
    ),
  fromName: z
    .string()
    .max(100, "A sender name has at most 100 characters.")
    .refine(noControl, "Remove the control characters."),
});

export type SmtpValues = z.infer<typeof smtpSchema>;

/** The form's values for saved settings, or the empty form with STARTTLS chosen. */
export function valuesOf(settings: SmtpSettings | undefined): SmtpValues {
  return {
    host: settings?.host ?? "",
    port: settings?.port != null ? String(settings.port) : "",
    security: (settings?.security as Security | null) ?? "starttls",
    username: settings?.username ?? "",
    password: "",
    removePassword: false,
    fromAddress: settings?.from_address ?? "",
    fromName: settings?.from_name ?? "",
  };
}

/**
 * The `PATCH` body: every filled field on a first save, only the changed ones afterwards. An empty username or
 * sender name removes it; the password goes only when typed (a new one) or when "Remove saved password" is ticked.
 */
export function bodyOf(
  values: SmtpValues,
  dirty: Partial<Record<keyof SmtpValues, boolean | undefined>>,
  configured: boolean,
): UpdateSmtpSettingsRequest {
  const send = (field: keyof SmtpValues) =>
    !configured || dirty[field] === true;
  const body: UpdateSmtpSettingsRequest = {};
  if (send("host")) body.host = values.host.trim();
  if (send("port")) body.port = Number(values.port.trim());
  if (send("security")) body.security = values.security;
  if (send("fromAddress")) body.from_address = values.fromAddress.trim();
  if (send("username") && (configured || values.username !== "")) {
    body.username = values.username === "" ? null : values.username;
  }
  if (send("fromName") && (configured || values.fromName !== "")) {
    body.from_name = values.fromName === "" ? null : values.fromName;
  }
  if (values.removePassword) {
    body.password = null;
  } else if (values.password !== "") {
    body.password = values.password;
  }
  return body;
}
