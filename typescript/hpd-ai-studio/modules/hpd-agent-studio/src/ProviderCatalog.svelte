<script lang="ts">
  import type { ProviderDescriptorDto } from "@hpd-research/hpd-agent-client";
  import type { StudioCommandHandle, StudioResourceProjection } from "@hpd-research/hpd-studio-core";
  import { StudioButton, StudioEmptyState, StudioList, StudioNotice, StudioPageHeader, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import ProviderModelList from "./ProviderModels.svelte";
  import ProviderSetupPanel from "./ProviderSetup.svelte";
  import { message } from "./format.ts";
  import { ProviderCommands, readProviderCredentials, type ProviderCredentials } from "./provider-setup.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  interface Props { commands: StudioCommandHandle; resource: StudioResourceProjection | null; }
  let { commands, resource }: Props = $props();

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;
  const runner = $derived(resource ? new ProviderCommands(commands, resource) : null);

  let credentials = $state<ProviderCredentials | null>(null);
  let credentialsFailure = $state("");
  let setupOpen: Record<string, boolean> = $state({});

  let providers = $state<ProviderDescriptorDto[] | null>(null);
  let failure = $state("");
  let search = $state("");
  let open: Record<string, boolean> = $state({});

  const filtered = $derived((providers ?? []).filter(provider => {
    const query = search.trim().toLowerCase();
    return !query || [provider.key, provider.displayName, ...provider.aliases, ...provider.families]
      .some(value => value.toLowerCase().includes(query));
  }));

  async function loadCredentials(signal?: AbortSignal): Promise<void> {
    try {
      credentials = readProviderCredentials(await runtime.client.listProviderCredentials(signal));
      credentialsFailure = "";
    } catch (error) {
      if (!signal?.aborted) credentialsFailure = message(error);
    }
  }

  /** Ready when every secret has a source or an account is signed in; null when the provider needs nothing. */
  function readiness(key: string): "ready" | "setup" | null {
    const setup = credentials?.providers.get(key);
    if (!setup || (setup.secrets.length === 0 && setup.signIn.length === 0)) return null;
    const keys = setup.secrets.length > 0 && setup.secrets.every(secret => secret.source !== "missing");
    const signedIn = credentials!.accounts.some(account => account.providerKey === key && account.status === "Authorized");
    return keys || signedIn ? "ready" : "setup";
  }

  $effect(() => {
    const controller = new AbortController();
    void loadCredentials(controller.signal);
    return () => controller.abort();
  });

  $effect(() => {
    if (!client) return;
    const controller = new AbortController();
    client.composition.providers({ signal: controller.signal })
      .then(value => { providers = value; })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });
</script>

<StudioPageHeader title="Providers" description="Model providers in the runtime's composition: their API keys and accounts, and the models they list.">
  {#snippet meta()}{#if providers}<StudioStatusBadge>{providers.length}</StudioStatusBadge>{/if}{/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Studio can't reach the agent API">
    <p>Map it on the host with <code>MapHPDAgent()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Couldn't load providers"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if providers === null}
  <p class="text-body-sm text-studio-muted" role="status">Loading providers…</p>
{:else if providers.length === 0}
  <StudioEmptyState title="No providers" description="The runtime was built without provider packages. Reference one, such as HPD-Agent.Providers.OpenAI." />
{:else}
  {#if credentialsFailure}
    <StudioNotice tone="warning" title="Couldn't load provider setup"><p class="studio-text-safe">{credentialsFailure}</p></StudioNotice>
  {/if}
  <div class="flex flex-wrap items-center gap-4">
    <input class="studio-input w-full max-w-sm" type="search" bind:value={search} placeholder="Search providers" aria-label="Search providers" />
  </div>
  {#if filtered.length === 0}
    <StudioEmptyState title="No matching providers" description={`Nothing matches "${search.trim()}".`} />
  {:else}
    <StudioList label="Providers">
      {#each filtered as provider (provider.key)}
        <li class="grid gap-3 px-4 py-3.5">
          <div class="flex flex-wrap items-start justify-between gap-3">
            <div class="grid min-w-0 gap-1">
              <div class="flex flex-wrap items-center gap-2">
                <span class="text-body font-semibold">{provider.displayName}</span>
                {#each provider.families as family (family)}<StudioStatusBadge>{family}</StudioStatusBadge>{/each}
                {#if readiness(provider.key) === "ready"}<StudioStatusBadge tone="success">Ready</StudioStatusBadge>
                {:else if readiness(provider.key) === "setup"}<StudioStatusBadge tone="warning">Needs setup</StudioStatusBadge>{/if}
              </div>
              <div class="flex flex-wrap gap-x-4 gap-y-1 text-meta text-studio-muted">
                <span class="font-mono">{provider.key}{#if provider.aliases.length > 0} · {provider.aliases.join(", ")}{/if}</span>
                <span>{provider.secretNames.length === 0 ? "Needs no secret" : `Reads ${provider.secretNames.join(", ")}`}</span>
                {#if provider.documentationUri}<a class="hover:text-studio-ink hover:underline" href={provider.documentationUri} target="_blank" rel="noreferrer">Documentation ↗</a>{/if}
              </div>
            </div>
            <div class="flex flex-wrap gap-2">
            {#if readiness(provider.key) !== null}
              {@const shown = setupOpen[provider.key] ?? readiness(provider.key) === "setup"}
              <StudioButton size="small" variant="ghost" type="button" aria-expanded={shown}
                onclick={() => (setupOpen[provider.key] = !shown)}>{shown ? "Hide setup" : readiness(provider.key) === "setup" ? "Set up" : "Manage"}</StudioButton>
            {/if}
            {#if provider.families.includes("Chat")}
              <StudioButton size="small" variant="ghost" type="button" aria-expanded={!!open[provider.key]}
                onclick={() => (open[provider.key] = !open[provider.key])}>{open[provider.key] ? "Hide models" : "Models"}</StudioButton>
            {/if}
            </div>
          </div>
          {#if credentials && readiness(provider.key) !== null && (setupOpen[provider.key] ?? readiness(provider.key) === "setup")}
            <ProviderSetupPanel providerKey={provider.key} displayName={provider.displayName} setup={credentials.providers.get(provider.key)!}
              accounts={credentials.accounts.filter(account => account.providerKey === provider.key)} canSave={credentials.canSave}
              {runner} onchanged={() => { setupOpen[provider.key] = true; void loadCredentials(); }} />
          {/if}
          {#if open[provider.key]}
            <ProviderModelList providerKey={provider.key} displayName={provider.displayName} />
          {/if}
        </li>
      {/each}
    </StudioList>
  {/if}
{/if}
