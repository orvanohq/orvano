// The agent's environment (spec 0081, AC-6): an allow list, never the runner's environment with things removed. No
// GITHUB_TOKEN, ACTIONS_*, RUNNER_* or cloud credential can reach the agent, its build or its check.

export interface AgentEnvInput {
  /** The runner's own environment, read for PATH, LANG and the shared caches only (never CI: pnpm would then refuse an install with no lockfile). */
  readonly base: Readonly<Record<string, string | undefined>>;
  /** `<attempt>/bin`, holding the `orvano` link; first on PATH. */
  readonly binDir: string;
  readonly home: string;
  readonly tmp: string;
  readonly url: string;
  readonly project: string;
  /** The agent token for ORVANO_TOKEN, or null when the CLI is signed in instead (`agent_login`). */
  readonly token: string | null;
  /** The CLI's config folder inside the attempt. */
  readonly configDir: string;
  readonly evalId: string;
  /** The model key, or null (local sign in mode, or a build or check). */
  readonly apiKey: string | null;
  /**
   * Local sign in mode (AC-16): the real HOME and the person's own Claude login. USER is then passed too, because
   * Claude Code finds that login in the macOS keychain by the account's name.
   */
  readonly localSignIn: boolean;
  /** The scenario's `env` and the resolved `env_file` values. */
  readonly extra: Readonly<Record<string, string>>;
}

/** Shared caches the runner may pass on, so every attempt does not download the world again. */
export const cacheNames: readonly string[] = [
  "npm_config_store_dir",
  "PUB_CACHE",
  "PLAYWRIGHT_BROWSERS_PATH",
  "FLUTTER_ROOT",
  "COREPACK_HOME",
  "PNPM_HOME",
];

export function agentEnv(input: AgentEnvInput): Record<string, string> {
  const env: Record<string, string> = {
    PATH: [
      input.binDir,
      input.base.PATH ?? "/usr/local/bin:/usr/bin:/bin",
    ].join(":"),
    HOME: input.home,
    TMPDIR: input.tmp,
    LANG: input.base.LANG ?? "C.UTF-8",
    TERM: "dumb",
    NO_COLOR: "1",
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: "1",
    NEXT_TELEMETRY_DISABLED: "1",
  };
  if (input.localSignIn && input.base.USER !== undefined) {
    env.USER = input.base.USER;
  }
  for (const name of cacheNames) {
    const value = input.base[name];
    if (value !== undefined && value !== "") {
      env[name] = value;
    }
  }
  for (const [name, value] of Object.entries(input.extra)) {
    env[name] = value;
  }
  env.ORVANO_URL = input.url;
  env.ORVANO_PROJECT = input.project;
  if (input.token !== null) {
    env.ORVANO_TOKEN = input.token;
  }
  env.ORVANO_CONFIG_DIR = input.configDir;
  env.ORVANO_EVAL_ID = input.evalId;
  if (input.apiKey !== null) {
    env.ANTHROPIC_API_KEY = input.apiKey;
  }
  return env;
}

/** The same environment for a build or a check: never the model key. */
export function withoutApiKey(
  env: Readonly<Record<string, string>>,
): Record<string, string> {
  const copy = { ...env };
  delete copy.ANTHROPIC_API_KEY;
  return copy;
}
