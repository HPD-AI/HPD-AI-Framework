import type { StudioCommandHandle, StudioResourceProjection } from "@hpd-research/hpd-studio-core";

/** Where a provider secret comes from, as the provider credentials read reports it. */
export type SecretSource = "saved" | "environment" | "configuration" | "other" | "missing";

export interface ProviderSecret { readonly name: string; readonly source: SecretSource; }
export interface ProviderSignInMethod { readonly backendKey: string; readonly flows: readonly ("browser" | "device")[]; readonly revokesOnSignOut: boolean; }
export interface ProviderAccount {
  readonly providerKey: string;
  readonly backendKey: string;
  readonly accountId: string;
  readonly status: string;
  readonly expiresAt: string | null;
}
export type AuthenticationKind = "apiKey" | "oauth" | "externalIdentity" | "anonymous";
export interface ProviderBackendAuthentication { readonly kind: AuthenticationKind; readonly isDefault: boolean; readonly secretName: string | null; }
export interface ProviderBackend {
  readonly key: string;
  readonly isDefault: boolean;
  readonly families: readonly string[];
  readonly authentication: readonly ProviderBackendAuthentication[];
}
export interface ProviderSetup {
  readonly secrets: readonly ProviderSecret[];
  readonly signIn: readonly ProviderSignInMethod[];
  readonly backends: readonly ProviderBackend[];
}
export interface ProviderCredentials {
  readonly canSave: boolean;
  /** Whether the host keeps connection names and defaults. */
  readonly canManage: boolean;
  readonly providers: ReadonlyMap<string, ProviderSetup>;
  readonly accounts: readonly ProviderAccount[];
  /** Connection ID to the name the user gave it. */
  readonly names: ReadonlyMap<string, string>;
  /** `provider/backend` to the connection ID the runtime uses when an agent names none. */
  readonly defaults: ReadonlyMap<string, string>;
}

const kinds: readonly AuthenticationKind[] = ["apiKey", "oauth", "externalIdentity", "anonymous"];

const sources: readonly SecretSource[] = ["saved", "environment", "configuration", "other", "missing"];

/** Reads the provider credentials observation; never holds secret values or tokens. */
export function readProviderCredentials(value: unknown): ProviderCredentials {
  const root = record(value);
  const providers = new Map<string, ProviderSetup>();
  for (const item of array(root.providers)) {
    const provider = record(item);
    const key = text(provider.key);
    if (!key) continue;
    providers.set(key, {
      secrets: array(provider.secrets).flatMap(entry => {
        const secret = record(entry);
        const source = sources.find(candidate => candidate === secret.source) ?? "other";
        return text(secret.name) ? [{ name: text(secret.name), source }] : [];
      }),
      signIn: array(provider.signIn).flatMap(entry => {
        const method = record(entry);
        const flows = array(method.flows).filter((flow): flow is "browser" | "device" => flow === "browser" || flow === "device");
        return text(method.backendKey) && flows.length > 0
          ? [{ backendKey: text(method.backendKey), flows, revokesOnSignOut: method.revokesOnSignOut === true }]
          : [];
      }),
      backends: array(provider.backends).flatMap(entry => {
        const backend = record(entry);
        return text(backend.key) ? [{
          key: text(backend.key), isDefault: backend.isDefault === true,
          families: array(backend.families).filter((item): item is string => typeof item === "string"),
          authentication: array(backend.authentication).flatMap(item => {
            const auth = record(item);
            const kind = kinds.find(candidate => candidate === auth.kind);
            return kind ? [{ kind, isDefault: auth.isDefault === true, secretName: text(auth.secretName) || null }] : [];
          })
        }] : [];
      })
    });
  }
  const accounts = array(root.accounts).flatMap(entry => {
    const account = record(entry);
    return text(account.providerKey) && text(account.accountId)
      ? [{ providerKey: text(account.providerKey), backendKey: text(account.backendKey), accountId: text(account.accountId),
          status: text(account.status) || "Unknown", expiresAt: text(account.expiresAt) || null }]
      : [];
  });
  const names = new Map<string, string>();
  for (const entry of array(root.connections)) {
    const connection = record(entry);
    if (text(connection.connectionId) && text(connection.displayName)) names.set(text(connection.connectionId), text(connection.displayName));
  }
  const defaults = new Map<string, string>();
  for (const entry of array(root.defaults)) {
    const value = record(entry);
    if (text(value.providerKey) && text(value.backendKey) && text(value.connectionId))
      defaults.set(`${text(value.providerKey)}/${text(value.backendKey)}`, text(value.connectionId));
  }
  return { canSave: root.canSave === true, canManage: root.canManage === true, providers, accounts, names, defaults };
}

export const sourceLabel: Readonly<Record<SecretSource, string>> = Object.freeze({
  saved: "Saved in Studio",
  environment: "Environment variable",
  configuration: "Host configuration",
  other: "Other source",
  missing: "Not set"
});

/** A command the server reviewed and that waits for the user's acknowledgement. */
export interface ReviewedCommand { readonly acknowledgementId: string | null; }

/**
 * Runs Providers page commands through the page's single command handle: one at a time, reviewed by the server
 * before it executes. Acknowledged commands stop after review so the user can confirm.
 */
export class ProviderCommands {
  #busy = false;
  constructor(private readonly commands: StudioCommandHandle, private readonly target: StudioResourceProjection) {}

  get busy(): boolean { return this.#busy; }

  /** Asks the server to review a command; resolves with what the user must acknowledge, if anything. */
  async review(commandId: string, input: unknown): Promise<ReviewedCommand> {
    if (this.#busy) throw new Error("Another provider action is still running.");
    this.#busy = true;
    try {
      this.commands.open(commandId, this.target, input);
      await this.commands.preview();
      const state = record(this.commands.snapshot());
      if (state.kind !== "review") throw new Error("The server did not accept this request. Refresh the page and try again.");
      const acknowledgement = array(record(state.preview).acknowledgements).map(record)[0];
      return { acknowledgementId: acknowledgement ? `${text(acknowledgement.purposeId)}\0${text(acknowledgement.impactId)}` : null };
    } catch (error) {
      this.commands.close();
      if (error instanceof Error && error.message === "base.studio.commandUnavailable")
        throw new Error(commandId === "agent.provider.key.delete" || commandId === "agent.provider.signout"
          ? "This host doesn't allow this from Studio: removing keys and signing out need a sign-in that can confirm it's you again."
          : "This host doesn't allow this from Studio.");
      throw error;
    } finally {
      this.#busy = false;
    }
  }

  /** Executes the reviewed command, acknowledging it first when it needs that; returns its result. */
  async execute(reviewed: ReviewedCommand): Promise<Record<string, unknown>> {
    if (this.#busy) throw new Error("Another provider action is still running.");
    this.#busy = true;
    try {
      if (reviewed.acknowledgementId) this.commands.acknowledge(reviewed.acknowledgementId, true);
      await this.commands.execute();
      const state = record(this.commands.snapshot());
      if (state.mode === "execute") {
        this.commands.close();
        return state;
      }
      // An unresolved outcome stays open in the handle so the page does not silently retry it.
      if (state.kind !== "unresolved") this.commands.close();
      throw new Error(failure(text(state.kind) || text(state.code)));
    } finally {
      this.#busy = false;
    }
  }

  /** Reviews and executes a command that needs no acknowledgement. */
  async run(commandId: string, input: unknown): Promise<Record<string, unknown>> {
    return this.execute(await this.review(commandId, input));
  }

  /** Discards a review the user did not confirm. */
  discard(): void {
    if (!this.#busy) this.commands.close();
  }
}

function failure(kind: string): string {
  switch (kind) {
    case "freshAuthenticationUnsupported": return "This host's sign-in can't confirm it's you again, which this action needs.";
    case "freshAuthenticationRequired": return "Confirm it's you, then try again.";
    case "retryable": return "The host refused the request before changing anything. Try again.";
    case "unresolved":
    case "indeterminate": return "It isn't known whether this finished. Refresh the page to see the current state before trying again.";
    case "failed":
    case "base.studio.previewExpired": return "The review expired or no longer matches. Try again.";
    default: return "The action didn't complete.";
  }
}

function record(value: unknown): Record<string, unknown> {
  return value !== null && typeof value === "object" && !Array.isArray(value) ? value as Record<string, unknown> : {};
}

function array(value: unknown): readonly unknown[] {
  return Array.isArray(value) ? value : [];
}

export function text(value: unknown): string {
  return typeof value === "string" ? value : "";
}

export interface ProviderModel {
  readonly id: string;
  readonly name: string | null;
  readonly contextWindow: number | null;
  readonly maxOutputTokens: number | null;
  readonly toolCalls: boolean;
  readonly reasoning: boolean;
  readonly temperature: boolean;
  readonly attachments: boolean;
  readonly inputModalities: readonly string[];
  /** US dollars per million tokens. */
  readonly cost: { readonly input: number; readonly output: number; readonly cacheRead: number | null } | null;
  /** models.dev's status: deprecated, beta, alpha, or null when generally available. */
  readonly status: string | null;
  /** YYYY-MM-DD, when models.dev knows it. */
  readonly releaseDate: string | null;
  /** What the model is for when it isn't chat: embedding, image, speech, transcription, reranking, video, realtime. */
  readonly type: string | null;
}

/** A model a chat client can talk to: models.dev gives chat models no type. */
export function isChatModel(model: ProviderModel): boolean {
  return model.type === null || model.type === "chat";
}

export interface ProviderModels {
  /** `current`, `unmapped` (models.dev has no such provider) or `unavailable` (no catalog could be read). */
  readonly state: "current" | "unmapped" | "unavailable";
  readonly retrievedAt: string | null;
  readonly models: readonly ProviderModel[];
}

/** Reads one provider's models.dev models as the provider models read reports them. */
export function readProviderModels(value: unknown): ProviderModels {
  const root = record(value);
  const state = root.state === "current" || root.state === "unmapped" ? root.state : "unavailable";
  const number = (item: unknown): number | null => typeof item === "number" ? item : null;
  return {
    state,
    retrievedAt: text(root.retrievedAt) || null,
    models: array(root.models).flatMap(entry => {
      const model = record(entry);
      const cost = record(model.cost);
      return text(model.id) ? [{
        id: text(model.id), name: text(model.name) || null,
        contextWindow: number(model.contextWindow), maxOutputTokens: number(model.maxOutputTokens),
        toolCalls: model.toolCalls === true, reasoning: model.reasoning === true,
        temperature: model.temperature === true, attachments: model.attachments === true,
        inputModalities: array(model.inputModalities).filter((item): item is string => typeof item === "string"),
        cost: typeof cost.input === "number" && typeof cost.output === "number"
          ? { input: cost.input, output: cost.output, cacheRead: number(cost.cacheRead) } : null,
        status: text(model.status) || null,
        releaseDate: text(model.releaseDate) || null,
        type: text(model.type) || null
      }] : [];
    }).sort(newestFirst)
  };
}

/** Newest release first; models without a date last, then by ID. */
function newestFirst(left: ProviderModel, right: ProviderModel): number {
  return (right.releaseDate ?? "").localeCompare(left.releaseDate ?? "") || left.id.localeCompare(right.id);
}
