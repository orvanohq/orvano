"use client";

import { useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type {
  ProjectId,
  SecurityLimits,
  SecuritySettings,
  UpdateSecuritySettingsRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's security settings; every change replaces it. */
export function securitySettingsKey(project: string) {
  return ["security-settings", project] as const;
}

/** `GET /v1/auth/security_settings` (spec 0026, AC-1): the effective values, each marked default or not. */
export function useSecuritySettingsQuery(project: string) {
  return useQuery({
    queryKey: securitySettingsKey(project),
    queryFn: ({ signal }) =>
      management.securitySettings.get({
        signal,
        project: project as ProjectId,
      }),
    retry: false,
  });
}

/** `PATCH /v1/auth/security_settings`: only the keys sent change; `null` resets one to the instance default. */
export function saveSecuritySettings(
  project: string,
  body: UpdateSecuritySettingsRequest,
): Promise<SecuritySettings> {
  return management.securitySettings.update(body, {
    project: project as ProjectId,
  });
}

export type LimitName = keyof SecurityLimits;

/** The seven limits in the API's order, with what each counts (spec 0026, "Limits and defaults"). */
export const limitRows: readonly {
  name: LimitName;
  label: string;
  counts: string;
}[] = [
  {
    name: "sign_in_per_ip",
    label: "Sign ins per address",
    counts:
      "Password, magic link, passcode, password reset and Google or Apple sign ins from one address.",
  },
  {
    name: "sign_up_per_ip",
    label: "Sign ups per address",
    counts: "Password sign ups from one address.",
  },
  {
    name: "sign_up_per_email",
    label: "Sign ups per email",
    counts: "Password sign ups for one email, from any address.",
  },
  {
    name: "email_per_ip",
    label: "Emails per address",
    counts:
      "Magic link, passcode, verification and password reset emails asked for from one address.",
  },
  {
    name: "email_per_email",
    label: "Emails per email",
    counts: "The same emails sent to one email, from any address.",
  },
  {
    name: "passcode_per_email",
    label: "Passcode tries per email",
    counts: "Passcode sign ins for one email, from any address.",
  },
  {
    name: "oauth_start_per_ip",
    label: "Google and Apple starts per address",
    counts: "Google and Apple sign in starts from one address.",
  },
];

/** The six windows a limit or the lock may use (mirrors AC-3). */
export const windowChoices: readonly { seconds: number; label: string }[] = [
  { seconds: 60, label: "1 minute" },
  { seconds: 300, label: "5 minutes" },
  { seconds: 900, label: "15 minutes" },
  { seconds: 3600, label: "1 hour" },
  { seconds: 21600, label: "6 hours" },
  { seconds: 86400, label: "1 day" },
];

/** The window choices for one select: the six, plus the current value when it is none of them. */
export function windowOptions(
  current: number,
): readonly { seconds: number; label: string }[] {
  if (windowChoices.some((c) => c.seconds === current)) {
    return windowChoices;
  }
  const minutes = Math.round(current / 60);
  return [
    ...windowChoices,
    {
      seconds: current,
      label: `Custom (${minutes} minute${minutes === 1 ? "" : "s"})`,
    },
  ];
}

const count = (min: number, max: number, what: string) =>
  z
    .string()
    .trim()
    .min(1, `Enter ${what}.`)
    .refine((v) => /^\d+$/.test(v), "Enter a whole number.")
    .refine(
      (v) => Number(v) >= min && Number(v) <= max,
      `Enter a number from ${min} to ${max.toLocaleString("en")}.`,
    );

const limitSchema = z.object({
  max: count(1, 10_000, "how many requests"),
  window: z.string(),
});

export const securitySchema = z.object({
  limits: z.object({
    sign_in_per_ip: limitSchema,
    sign_up_per_ip: limitSchema,
    sign_up_per_email: limitSchema,
    email_per_ip: limitSchema,
    email_per_email: limitSchema,
    passcode_per_email: limitSchema,
    oauth_start_per_ip: limitSchema,
  }),
  lock: z.object({
    max: count(1, 100, "how many failed sign ins"),
    window: z.string(),
  }),
  minLength: count(8, 64, "the minimum length"),
  breachCheck: z.boolean(),
});

export type SecurityValues = z.infer<typeof securitySchema>;

/** The form's values from the settings. */
export function valuesOf(settings: SecuritySettings): SecurityValues {
  const limit = (name: LimitName) => ({
    max: String(settings.limits[name].max),
    window: String(settings.limits[name].window_seconds),
  });
  return {
    limits: {
      sign_in_per_ip: limit("sign_in_per_ip"),
      sign_up_per_ip: limit("sign_up_per_ip"),
      sign_up_per_email: limit("sign_up_per_email"),
      email_per_ip: limit("email_per_ip"),
      email_per_email: limit("email_per_email"),
      passcode_per_email: limit("passcode_per_email"),
      oauth_start_per_ip: limit("oauth_start_per_ip"),
    },
    lock: {
      max: String(settings.sign_in_lock.max_failures),
      window: String(settings.sign_in_lock.window_seconds),
    },
    minLength: String(settings.password_min_length.value),
    breachCheck: settings.breached_password_check.value,
  };
}

/** The update body: only what differs from the saved settings. */
export function bodyOf(
  values: SecurityValues,
  settings: SecuritySettings,
): UpdateSecuritySettingsRequest {
  const saved = valuesOf(settings);
  const body: UpdateSecuritySettingsRequest = {};
  const limits: NonNullable<UpdateSecuritySettingsRequest["limits"]> = {};
  for (const { name } of limitRows) {
    const now = values.limits[name];
    const was = saved.limits[name];
    if (now.max !== was.max || now.window !== was.window) {
      limits[name] = {
        max: Number(now.max),
        window_seconds: Number(now.window),
      };
    }
  }
  if (Object.keys(limits).length > 0) {
    body.limits = limits;
  }
  if (
    values.lock.max !== saved.lock.max ||
    values.lock.window !== saved.lock.window
  ) {
    body.sign_in_lock = {
      max_failures: Number(values.lock.max),
      window_seconds: Number(values.lock.window),
    };
  }
  if (values.minLength !== saved.minLength) {
    body.password_min_length = Number(values.minLength);
  }
  if (values.breachCheck !== saved.breachCheck) {
    body.breached_password_check = values.breachCheck;
  }
  return body;
}
