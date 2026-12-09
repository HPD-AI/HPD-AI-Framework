<script lang="ts">
  import type { ProviderDescriptorDto } from "@hpd-research/hpd-agent-client";
  import type { StudioCommandHandle, StudioResourceProjection } from "@hpd-research/hpd-studio-core";
  import { StudioEmptyState, StudioNotice, StudioPageHeader, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import ProviderTarget from "./ProviderTarget.svelte";
  import { message } from "./format.ts";
  import { providerTargets, targetConnections, targetState, type TargetState } from "./provider-connections.ts";
  import { ProviderCommands, readProviderCredentials, type ProviderCredentials } from "./provider-setup.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  interface Props { commands: StudioCommandHandle; resource: StudioResourceProjection | null; }
  let { commands, resource }: Props = $props();

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;
  const runner = $derived(resource ? new ProviderCommands(commands, resource) : null);

  let credentials = $state<ProviderCredentials | null>(null);
  let credentialsFailure = $state("");
  let providers = $state<ProviderDescriptorDto[] | null>(null);
  let failure = $state("");
  let search = $state("");
  let selected = $state("");

  const targets = $derived(providerTargets(providers ?? [], credentials));
  const shown = $derived(targets.filter(target => {
    const query = search.trim().toLowerCase();
    return !query || [target.title, target.providerKey, target.backendKey].some(value => value.toLowerCase().includes(query));
  }));
  const groups: readonly { state: TargetState; title: string }[] = [
    { state: "connected", title: "Connected" },
    { state: "setup", title: "Needs setup" },
    { state: "open", title: "No key needed" }
  ];
  const current = $derived(targets.find(target => target.id === selected) ?? shown[0] ?? null);

  async function loadCredentials(signal?: AbortSignal): Promise<void> {
    try {
      credentials = readProviderCredentials(await runtime.client.listProviderCredentials(signal));
      credentialsFailure = "";
    } catch (error) {
      if (!signal?.aborted) credentialsFailure = message(error);
    }
  }

  function summary(id: string): string {
    const target = targets.find(value => value.id === id)!;
    const connections = targetConnections(target, credentials);
    if (target.kind === "anonymous") return "No sign-in";
    if (target.kind === "externalIdentity") return "Host identity";
    if (connections.length === 0) return "No connections";
    const accounts = connections.filter(connection => connection.kind === "account").length;
    const keys = connections.length - accounts;
    return [keys ? `${keys} ${keys === 1 ? "key" : "keys"}` : "", accounts ? `${accounts} ${accounts === 1 ? "account" : "accounts"}` : ""].filter(Boolean).join(", ");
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

<StudioPageHeader title="Providers" description="The model providers this runtime can call, the keys and accounts it calls them with, and their models." />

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
  <div class="grid gap-6 md:grid-cols-[16rem_minmax(0,1fr)]">
    <nav class="grid content-start gap-3" aria-label="Providers">
      <input class="studio-input w-full" type="search" bind:value={search} placeholder="Search providers" aria-label="Search providers" />
      {#each groups as group (group.state)}
        {@const items = shown.filter(target => targetState(target, credentials) === group.state)}
        {#if items.length > 0}
          <div class="grid gap-0.5">
            <p class="px-2 text-meta font-semibold uppercase tracking-wide text-studio-muted">{group.title}</p>
            {#each items as target (target.id)}
              {@const active = current?.id === target.id}
              <button type="button" aria-current={active ? "true" : undefined} onclick={() => (selected = target.id)}
                class="studio-focus-ring grid gap-0.5 rounded-studio-sm px-2 py-1.5 text-left {active ? 'bg-studio-accent-soft' : 'hover:bg-studio-panel-soft'}">
                <span class="flex items-center justify-between gap-2">
                  <span class="studio-truncate text-body-sm font-medium {active ? 'text-studio-accent-ink' : 'text-studio-ink'}">{target.title}</span>
                  {#if group.state === "setup"}<StudioStatusBadge tone="warning">Set up</StudioStatusBadge>{/if}
                </span>
                <span class="text-meta text-studio-muted">{summary(target.id)}</span>
              </button>
            {/each}
          </div>
        {/if}
      {/each}
      {#if shown.length === 0}<p class="px-2 text-body-sm text-studio-muted">Nothing matches "{search.trim()}".</p>{/if}
    </nav>
    <section class="min-w-0 rounded-studio border border-studio-line bg-studio-panel p-5" aria-label={current?.title ?? "Provider"}>
      {#if current && credentials}
        <ProviderTarget target={current} {credentials} {runner} onchanged={() => void loadCredentials()} />
      {:else if current}
        <p class="text-body-sm text-studio-muted" role="status">Loading provider setup…</p>
      {/if}
    </section>
  </div>
{/if}
