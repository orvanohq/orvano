import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { z } from "zod";

import type {
  GitHubAppStatus,
  GitHubDeliveries,
  GitHubManifest,
  StartManifestRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of `github_app.get`; a create, a remove and a deliveries check refresh it. */
export const githubAppKey = ["github-app"] as const;

/** The cache key of the App's installations (`github_installation.list`). */
export const githubInstallationsKey = ["github-installations"] as const;

/** The docs section on deploying from CI with the CLI (spec 0066, AC-12), outside the console's base path. */
export const ciDocsHref = "/docs/functions/github-deploys/#deploy-from-ci";

/** The maintainer steps for an App made before pull request comments (spec 0087, AC-20), outside the console's base path. */
export const updateAppDocsHref =
  "/docs/sites/github-deploys/#update-an-app-made-before-this-release";

/**
 * `GET /v1/github/app` (spec 0066, AC-4): the App or null, the webhook URL, the last delivery received and the public
 * URL check. Every role may read it.
 */
export function useGitHubAppQuery() {
  return useQuery({
    queryKey: githubAppKey,
    queryFn: ({ signal }) => management.githubApp.get({ signal }),
    retry: false,
  });
}

/** `GET /v1/github/installations` (AC-5): the App's installations, live from GitHub, a page at a time. */
export function useGitHubInstallationsQuery() {
  return useInfiniteQuery({
    queryKey: githubInstallationsKey,
    queryFn: ({ pageParam, signal }) =>
      management.githubInstallation.list(
        pageParam ? { cursor: pageParam } : {},
        { signal },
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry: false,
  });
}

/** `POST /v1/github/app/manifest` (AC-2): the manifest and the GitHub address the browser posts it to. */
export function startGitHubApp(
  body: StartManifestRequest,
): Promise<GitHubManifest> {
  return management.githubApp.start(body);
}

/** `DELETE /v1/github/app` (AC-4): removes the App and its sealed keys from Orvano (not from GitHub). */
export function deleteGitHubApp(): Promise<void> {
  return management.githubApp.delete();
}

/** `GET /v1/github/app/deliveries` (AC-12): GitHub's 10 newest webhook deliveries and whether any reached us. */
export function checkGitHubDeliveries(): Promise<GitHubDeliveries> {
  return management.githubApp.deliveries();
}

/**
 * Sends the browser to GitHub with the manifest (AC-16): a real form `POST` to `action_url` with the one field
 * `manifest`, as GitHub's manifest flow wants it. The page leaves for GitHub.
 */
export function postManifest(actionUrl: string, manifest: string) {
  const form = document.createElement("form");
  form.method = "post";
  form.action = actionUrl;
  form.hidden = true;
  const field = document.createElement("input");
  field.type = "hidden";
  field.name = "manifest";
  field.value = manifest;
  form.appendChild(field);
  document.body.appendChild(form);
  form.submit();
}

/** A GitHub login (AC-2): letters, digits and single hyphens inside, at most 39 characters. */
const githubLogin = /^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$/;

// The browser checks only what helps you type; the server checks every rule of AC-2 again and its field errors land
// on the same fields.
export const createAppSchema = z
  .object({
    owner: z.enum(["user", "organization"]),
    organization: z.string().trim(),
    name: z
      .string()
      .trim()
      .max(34, "An App name has at most 34 characters.")
      .refine(
        (v) => !/[\u0000-\u001f\u007f]/.test(v),
        "Remove the control characters.",
      ),
  })
  .superRefine((values, context) => {
    if (values.owner !== "organization") {
      return;
    }
    if (values.organization === "") {
      context.addIssue({
        code: "custom",
        path: ["organization"],
        message: "Enter the organization's name on GitHub.",
      });
    } else if (!githubLogin.test(values.organization)) {
      context.addIssue({
        code: "custom",
        path: ["organization"],
        message:
          "Enter the organization's GitHub name, like acme-inc: letters, digits and single hyphens.",
      });
    }
  });

export type CreateAppValues = z.infer<typeof createAppSchema>;

/** The request for the form's values: the organization only for an organization owner, the name only when typed. */
export function startBodyOf(values: CreateAppValues): StartManifestRequest {
  return {
    owner: values.owner,
    ...(values.owner === "organization"
      ? { organization: values.organization.trim() }
      : {}),
    ...(values.name.trim() !== "" ? { name: values.name.trim() } : {}),
  };
}

/** The words for a `?github_error=` reason from the callback (AC-3). */
export function callbackErrorText(reason: string): {
  title: string;
  body: string;
} {
  switch (reason) {
    case "state_invalid":
      return {
        title: "The GitHub App was not created",
        body: "The request expired, was used already, or came back to another browser or an account that is no longer an admin. Start again from this page.",
      };
    case "app_exists":
      return {
        title: "A GitHub App is already set up",
        body: "This instance already has its GitHub App, so the new one was not saved. Delete the extra App on GitHub if it was made.",
      };
    case "exchange_failed":
      return {
        title: "GitHub's answer could not be used",
        body: "GitHub made the App, but Orvano could not fetch or check its keys. Delete that App on GitHub, then start again.",
      };
    default:
      return {
        title: "The GitHub App was not created",
        body: "Something went wrong on the way back from GitHub. Start again from this page.",
      };
  }
}

/** The public URL check in words and as a status (AC-12). */
export function publicUrlCheckStatus(result: string): {
  status: "success" | "warning" | "danger";
  label: string;
} {
  switch (result) {
    case "likely":
      return { status: "success", label: "GitHub can likely reach it" };
    case "unreachable":
      return { status: "danger", label: "GitHub cannot reach it" };
    case "unlikely":
      return { status: "warning", label: "GitHub probably cannot reach it" };
    default:
      return { status: "warning", label: "Not known" };
  }
}

/** The App status with the last delivery a deliveries check found, when it found one. */
export function withLastDelivery(
  status: GitHubAppStatus,
  lastDeliveryAt: string | null,
): GitHubAppStatus {
  return lastDeliveryAt === null || status.app === null
    ? status
    : { ...status, last_delivery_at: lastDeliveryAt };
}
