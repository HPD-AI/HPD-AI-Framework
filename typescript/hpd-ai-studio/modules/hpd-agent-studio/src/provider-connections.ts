import type { ProviderDescriptorDto } from "@hpd-research/hpd-agent-client";
import { sourceLabel, type AuthenticationKind, type ProviderAccount, type ProviderCredentials, type ProviderSignInMethod, type SecretSource } from "./provider-setup.ts";

/**
 * What the Providers page lists: one target per provider backend (OpenAI, OpenAI Codex), each with the connections
 * that can authenticate it. A connection is an API key, named by its secret name, or a signed-in account.
 */
export interface ProviderTarget {
  /** `provider/backend`, the key the runtime default is stored under. */
  readonly id: string;
  readonly providerKey: string;
  readonly backendKey: string;
  readonly title: string;
  readonly providerName: string;
  /** How the backend authenticates when an agent names nothing. */
  readonly kind: AuthenticationKind;
  /** The secret name the backend reads by default, for API-key backends. */
  readonly declaredSecret: string | null;
  readonly signIn: ProviderSignInMethod | null;
  readonly documentationUri: string | null;
  readonly families: readonly string[];
}

/** A model for the next messages: a provider backend and a model ID. The backend's default connection pays. */
export interface PickedModel { readonly providerKey: string; readonly backendKey: string | null; readonly modelId: string; }

export type TargetState = "connected" | "setup" | "open";

export interface ProviderConnection {
  readonly id: string;
  readonly kind: "key" | "account";
  readonly name: string;
  /** Where the key comes from, or the account's sign-in state. */
  readonly detail: string;
  readonly ready: boolean;
  readonly isDefault: boolean;
  /** Saved by Studio, so Studio can replace or remove it. */
  readonly managed: boolean;
  readonly secretName: string | null;
  readonly source: SecretSource | null;
  readonly account: ProviderAccount | null;
}

const maximumSlug = 40;

/** One target per backend of every composed provider, the default backend first. */
export function providerTargets(providers: readonly ProviderDescriptorDto[], credentials: ProviderCredentials | null): ProviderTarget[] {
  return providers.flatMap(provider => {
    const setup = credentials?.providers.get(provider.key);
    const backends = setup?.backends.length ? setup.backends : [{ key: "", isDefault: true, families: provider.families, authentication: [] }];
    return backends.map(backend => {
      const authentication = backend.authentication.find(item => item.isDefault) ?? backend.authentication[0];
      return {
        id: `${provider.key}/${backend.key}`,
        providerKey: provider.key,
        backendKey: backend.key,
        title: backend.isDefault ? provider.displayName : `${provider.displayName} ${titleCase(backend.key)}`,
        providerName: provider.displayName,
        kind: authentication?.kind ?? (provider.secretNames.length > 0 ? "apiKey" : "anonymous"),
        declaredSecret: backend.authentication.find(item => item.kind === "apiKey")?.secretName
          ?? (backend.authentication.length === 0 ? provider.secretNames[0] ?? null : null),
        signIn: setup?.signIn.find(method => method.backendKey === backend.key) ?? null,
        documentationUri: provider.documentationUri,
        families: backend.families
      };
    });
  });
}

/** The connections that can authenticate a target, the default first. */
export function targetConnections(target: ProviderTarget, credentials: ProviderCredentials | null): ProviderConnection[] {
  if (!credentials) return [];
  const chosen = credentials.defaults.get(target.id) ?? null;
  const keys: ProviderConnection[] = !target.declaredSecret ? [] : (credentials.providers.get(target.providerKey)?.secrets ?? [])
    .filter(secret => secret.source !== "missing" && ownedBy(secret.name, target.declaredSecret!))
    .map(secret => {
      const id = `key:${secret.name}`;
      const declared = same(secret.name, target.declaredSecret!);
      return {
        id, kind: "key", secretName: secret.name, source: secret.source, account: null,
        name: credentials.names.get(id) ?? (declared ? target.title : humanize(secret.name.slice(target.declaredSecret!.length + 1))),
        detail: sourceLabel[secret.source],
        ready: true,
        // Without a chosen default the runtime reads the declared key.
        isDefault: chosen ? chosen === id : declared && target.kind === "apiKey",
        managed: secret.source === "saved"
      } satisfies ProviderConnection;
    });
  const accounts: ProviderConnection[] = credentials.accounts
    .filter(account => account.providerKey === target.providerKey && account.backendKey === target.backendKey)
    .map(account => {
      const id = `account:${account.providerKey}/${account.backendKey}/${account.accountId}`;
      return {
        id, kind: "account", secretName: null, source: null, account,
        name: credentials.names.get(id) ?? account.accountId,
        detail: account.status === "Authorized" ? `Signed in as "${account.accountId}"` : `${account.accountId} · ${account.status}`,
        ready: account.status === "Authorized",
        isDefault: chosen === id,
        managed: true
      } satisfies ProviderConnection;
    });
  return [...keys, ...accounts].sort((left, right) => Number(right.isDefault) - Number(left.isDefault));
}

/**
 * Connected when a connection is ready, setup when it needs one and has none, open when it needs none. A backend that
 * signs in with the host's identity needs setup too: the host registers that identity, and Studio can't see it.
 */
export function targetState(target: ProviderTarget, credentials: ProviderCredentials | null): TargetState {
  if (target.kind === "anonymous") return "open";
  return targetConnections(target, credentials).some(connection => connection.ready) ? "connected" : "setup";
}

/**
 * The secret name for a new key: the declared name while it is unset, otherwise `{declared}_{slug}` from the name
 * the user typed, numbered when it is taken. Any secret resolver can supply such a name in production.
 */
export function newSecretName(target: ProviderTarget, displayName: string, credentials: ProviderCredentials | null): string | null {
  const declared = target.declaredSecret;
  if (!declared) return null;
  const taken = new Set((credentials?.providers.get(target.providerKey)?.secrets ?? [])
    .filter(secret => secret.source !== "missing").map(secret => secret.name.toLowerCase()));
  if (!taken.has(declared.toLowerCase())) return declared;
  const base = slug(displayName) || "key";
  for (let index = 1; index < 1000; index++) {
    const suffix = index === 1 ? base : `${base.slice(0, maximumSlug - String(index).length - 1)}_${index}`;
    const name = `${declared}_${suffix}`;
    if (!taken.has(name.toLowerCase())) return name;
  }
  return null;
}

/** A name for the next key that does not repeat one already listed. */
export function suggestedKeyName(target: ProviderTarget, connections: readonly ProviderConnection[]): string {
  if (!connections.some(connection => connection.kind === "key")) return target.title;
  const names = new Set(connections.map(connection => connection.name.toLowerCase()));
  for (let index = 2; ; index++) if (!names.has(`key ${index}`)) return `Key ${index}`;
}

function slug(value: string): string {
  return value.toLowerCase().replace(/[^a-z0-9]+/g, "_").replace(/^_+|_+$/g, "").slice(0, maximumSlug).replace(/_+$/, "");
}

function ownedBy(name: string, declared: string): boolean {
  return same(name, declared) || (name.toLowerCase().startsWith(`${declared.toLowerCase()}_`) && /^[a-z0-9]+(_[a-z0-9]+)*$/.test(name.slice(declared.length + 1)));
}

function same(left: string, right: string): boolean {
  return left.toLowerCase() === right.toLowerCase();
}

function humanize(value: string): string {
  const words = value.replace(/_/g, " ");
  return words.charAt(0).toUpperCase() + words.slice(1);
}

function titleCase(value: string): string {
  return value.split(/[-_]/).filter(Boolean).map(word => word.charAt(0).toUpperCase() + word.slice(1)).join(" ");
}
