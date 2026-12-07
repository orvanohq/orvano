// `<OrvanoProvider>`: a Server Component that hands the browser's settings to the client provider (spec 0023, AC-12).
// It reads no cookie and no header, so a page that uses it stays static.

import { createElement, type ReactElement, type ReactNode } from "react";

import { browserConfig } from "./config.ts";
import { OrvanoClientProvider } from "./client/provider-client.ts";

/** The props of `<OrvanoProvider>`. */
export type OrvanoProviderProps = {
  /** The Orvano instance the browser calls. Default `NEXT_PUBLIC_ORVANO_URL` (never `ORVANO_URL`). */
  readonly url?: string;
  /** The project. Default `NEXT_PUBLIC_ORVANO_PROJECT`. */
  readonly project?: string;
  /** The path of the route handlers. Default `/api/orvano`; include a Next `basePath`. */
  readonly apiPath?: string;
  readonly children?: ReactNode;
};

/** Makes one browser client for the app's client components. Put it in the root layout. */
export function OrvanoProvider(props: OrvanoProviderProps): ReactElement {
  const config = browserConfig(props);
  return createElement(
    OrvanoClientProvider,
    { url: config.url, project: config.project, apiPath: config.apiPath },
    props.children,
  );
}
