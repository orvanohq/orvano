"use client";

import { useQuery } from "@tanstack/react-query";

import type {
  OAuthProvider,
  ProjectId,
  SignInMethods,
  UpdateOAuthProviderRequest,
  UpdateSignInMethodsRequest,
} from "@orvano/management";

import { management } from "@/lib/api/transport";

/** The cache key of a project's sign in method switches. */
export function signInMethodsKey(project: string) {
  return ["sign-in-methods", project] as const;
}

/** The cache key of a project's Google and Apple settings. */
export function oauthProvidersKey(project: string) {
  return ["oauth-providers", project] as const;
}

/** `GET /v1/auth/sign_in_methods` (spec 0027, AC-12): every switch, `true` until changed. */
export function useSignInMethodsQuery(project: string) {
  return useQuery({
    queryKey: signInMethodsKey(project),
    queryFn: ({ signal }) =>
      management.signInMethods.get({ signal, project: project as ProjectId }),
    retry: false,
  });
}

/** `PATCH /v1/auth/sign_in_methods`: only the switches sent change. */
export function saveSignInMethods(
  project: string,
  body: UpdateSignInMethodsRequest,
): Promise<SignInMethods> {
  return management.signInMethods.update(body, {
    project: project as ProjectId,
  });
}

/** `GET /v1/oauth_providers` (spec 0022, AC-1): one page holding Google, then Apple, each set up or not. */
export function useOAuthProvidersQuery(project: string) {
  return useQuery({
    queryKey: oauthProvidersKey(project),
    queryFn: async ({ signal }) =>
      (
        await management.oauthProvider.list(
          {},
          { signal, project: project as ProjectId },
        )
      ).data,
    retry: false,
  });
}

/** `PATCH /v1/oauth_providers/{provider}`: the first save needs every required field; later ones only what changed. */
export function saveOAuthProvider(
  project: string,
  provider: string,
  body: UpdateOAuthProviderRequest,
): Promise<OAuthProvider> {
  return management.oauthProvider.update(provider, body, {
    project: project as ProjectId,
  });
}

/** `DELETE /v1/oauth_providers/{provider}`: removes the settings and the saved secret; linked accounts stay. */
export function deleteOAuthProvider(
  project: string,
  provider: string,
): Promise<void> {
  return management.oauthProvider.delete(provider, {
    project: project as ProjectId,
  });
}

export type MethodName = keyof Omit<SignInMethods, "updated_at">;

/** The four switches in the page's order, each with its one line (spec 0027, AC-19). */
export const methodRows: readonly {
  name: MethodName;
  label: string;
  description: string;
}[] = [
  {
    name: "password",
    label: "Email and password",
    description:
      "Users sign up and sign in with an email and a password, and reset a forgotten one by email.",
  },
  {
    name: "magic_link",
    label: "Magic link",
    description: "Users sign in with a link sent to their email.",
  },
  {
    name: "passcode",
    label: "Passcode",
    description: "Users sign in with a one time code sent to their email.",
  },
  {
    name: "sign_up",
    label: "New sign ups",
    description:
      "Any method may create a new user. Off: only existing users sign in, and your backend can still create users.",
  },
];

export type MethodValues = Record<MethodName, boolean>;

export function methodValuesOf(methods: SignInMethods): MethodValues {
  return {
    password: methods.password,
    magic_link: methods.magic_link,
    passcode: methods.passcode,
    sign_up: methods.sign_up,
  };
}

/** The update body: only the switches that differ from the saved ones. */
export function methodBodyOf(
  values: MethodValues,
  saved: SignInMethods,
): UpdateSignInMethodsRequest {
  const body: UpdateSignInMethodsRequest = {};
  for (const { name } of methodRows) {
    if (values[name] !== saved[name]) {
      body[name] = values[name];
    }
  }
  return body;
}

/** A provider card's form values. Secrets start empty: they are never read back. */
export type ProviderValues = {
  enabled: boolean;
  clientId: string;
  clientSecret: string;
  teamId: string;
  keyId: string;
  privateKey: string;
  nativeIds: string;
};

export function providerValuesOf(provider: OAuthProvider): ProviderValues {
  return {
    // A first save turns the provider on unless the switch is turned off first.
    enabled: provider.configured ? provider.enabled : true,
    clientId: provider.client_id ?? "",
    clientSecret: "",
    teamId: provider.apple_team_id ?? "",
    keyId: provider.apple_key_id ?? "",
    privateKey: "",
    nativeIds: provider.native_client_ids.join("\n"),
  };
}

/** The native client IDs typed one per line, blank lines left out. */
export function nativeIdsOf(text: string): string[] {
  return text
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((line) => line !== "");
}

/**
 * The update body: only what differs from the saved provider, a secret only when one was typed. A first save sends
 * every field that has a value, and `enabled` only when it is turned off (it defaults to on).
 */
export function providerBodyOf(
  values: ProviderValues,
  saved: OAuthProvider,
): UpdateOAuthProviderRequest {
  const body: UpdateOAuthProviderRequest = {};
  if (saved.configured ? values.enabled !== saved.enabled : !values.enabled) {
    body.enabled = values.enabled;
  }
  const text = (now: string, was: string | null) => {
    const value = now.trim();
    return value === (was ?? "") ? undefined : value === "" ? null : value;
  };
  const clientId = text(values.clientId, saved.client_id);
  if (clientId !== undefined) {
    body.client_id = clientId;
  }
  if (saved.provider === "apple") {
    const teamId = text(values.teamId, saved.apple_team_id);
    if (teamId !== undefined) {
      body.apple_team_id = teamId;
    }
    const keyId = text(values.keyId, saved.apple_key_id);
    if (keyId !== undefined) {
      body.apple_key_id = keyId;
    }
    if (values.privateKey.trim() !== "") {
      body.apple_private_key = values.privateKey.trim();
    }
  } else if (values.clientSecret !== "") {
    body.client_secret = values.clientSecret;
  }
  const native = nativeIdsOf(values.nativeIds);
  if (
    native.length !== saved.native_client_ids.length ||
    native.some((value, i) => value !== saved.native_client_ids[i])
  ) {
    body.native_client_ids = native;
  }
  return body;
}

/** The server's field names (spec 0022, AC-2) on the card's fields. */
export const providerFields: Record<string, keyof ProviderValues> = {
  enabled: "enabled",
  client_id: "clientId",
  client_secret: "clientSecret",
  apple_team_id: "teamId",
  apple_key_id: "keyId",
  apple_private_key: "privateKey",
  native_client_ids: "nativeIds",
};
