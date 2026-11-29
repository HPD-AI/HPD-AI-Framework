<script lang="ts">
  import type { ProviderDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioEmptyState, StudioNotice, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import { count, message, plural } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  const client = requireAgentStudioRuntime().agentClient;

  let providers = $state<ProviderDescriptorDto[] | null>(null);
  let failure = $state("");
  let search = $state("");
  let open: Record<string, boolean> = $state({});

  const filtered = $derived((providers ?? []).filter(provider => {
    const query = search.trim().toLowerCase();
    return !query || [provider.key, provider.displayName, ...provider.aliases, ...provider.families,
      ...provider.models.map(model => model.id)].some(value => value.toLowerCase().includes(query));
  }));
  const withModels = $derived((providers ?? []).filter(provider => provider.models.length > 0).length);

  $effect(() => {
    if (!client) return;
    const controller = new AbortController();
    client.composition.providers({ signal: controller.signal })
      .then(value => { providers = value; })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });
</script>

{#if !client}
  <StudioNotice tone="warning" title="Providers are unavailable">
    <p>The host does not expose the agent API to Studio. Map it with <code>MapHPDAgent()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Providers could not be read"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if providers === null}
  <p class="text-body-sm text-studio-muted">Reading providers…</p>
{:else if providers.length === 0}
  <StudioEmptyState title="No providers" description="The runtime was built without provider packages. Reference one, such as HPD-Agent.Providers.OpenAI." />
{:else}
  <div class="flex flex-wrap items-end justify-between gap-3">
    <label class="grid min-w-[16rem] gap-1"><span class="studio-label">Filter</span>
      <input class="studio-input" bind:value={search} placeholder="Provider, family, or model" />
    </label>
    <p class="text-body-sm text-studio-muted">
      {plural(providers.length, "provider")} in the runtime's composition.
      {#if withModels === 0}No model catalog is configured, so model lists are empty; definitions still name any model id.{/if}
    </p>
  </div>
  <div class="grid gap-3">
    {#each filtered as provider (provider.key)}
      <section class="studio-panel grid gap-3 p-4" aria-label={provider.displayName}>
        <header class="flex flex-wrap items-start justify-between gap-3">
          <div class="min-w-0">
            <h2 class="text-heading">{provider.displayName}</h2>
            <p class="font-mono text-xs text-studio-muted studio-text-safe">{provider.key}{#if provider.aliases.length > 0} · also {provider.aliases.join(", ")}{/if}</p>
          </div>
          <div class="flex flex-wrap gap-1.5">
            {#each provider.families as family (family)}<StudioStatusBadge tone="info">{family}</StudioStatusBadge>{/each}
          </div>
        </header>
        <dl class="grid gap-x-4 gap-y-1 text-body-sm sm:grid-cols-[10rem_minmax(0,1fr)]">
          <dt class="text-studio-muted">Secret names</dt>
          <dd class="flex flex-wrap gap-1.5">
            {#each provider.secretNames as secret (secret)}
              <code class="rounded-studio-xs bg-studio-panel-soft px-1.5 py-0.5 font-mono text-xs">{secret}</code>
            {:else}<span class="text-studio-muted">None — it needs no credential</span>{/each}
          </dd>
          {#if provider.documentationUri}
            <dt class="text-studio-muted">Documentation</dt>
            <dd><a class="text-studio-accent hover:underline studio-text-safe" href={provider.documentationUri} target="_blank" rel="noreferrer">{provider.documentationUri}</a></dd>
          {/if}
          <dt class="text-studio-muted">Models</dt>
          <dd>
            {#if provider.models.length === 0}
              <span class="text-studio-muted">None listed</span>
            {:else}
              <button type="button" class="text-studio-accent hover:underline" aria-expanded={!!open[provider.key]}
                onclick={() => (open[provider.key] = !open[provider.key])}>
                {open[provider.key] ? "Hide" : "Show"} {plural(provider.models.length, "model")}
              </button>
            {/if}
          </dd>
        </dl>
        {#if open[provider.key]}
          <div class="overflow-x-auto rounded-studio border border-studio-line">
            <table class="w-full border-collapse text-left text-xs">
              <thead>
                <tr class="border-b border-studio-line text-studio-muted">
                  <th class="px-3 py-2 font-medium">Model</th>
                  <th class="px-3 py-2 font-medium">Context</th>
                  <th class="px-3 py-2 font-medium">Max output</th>
                  <th class="px-3 py-2 font-medium">Supports</th>
                  <th class="px-3 py-2 font-medium">Status</th>
                </tr>
              </thead>
              <tbody>
                {#each provider.models as model (model.id)}
                  <tr class="border-b border-studio-line last:border-b-0">
                    <td class="px-3 py-2"><span class="font-mono">{model.id}</span>{#if model.displayName && model.displayName !== model.id}<span class="block text-studio-muted">{model.displayName}</span>{/if}</td>
                    <td class="px-3 py-2">{count(model.contextWindow)}</td>
                    <td class="px-3 py-2">{count(model.maxOutputTokens)}</td>
                    <td class="px-3 py-2 text-studio-muted">{[model.supportsToolCalls && "tools", model.supportsReasoning && "reasoning", model.supportsAttachments && "attachments", ...model.inputModalities.filter(item => item !== "text")].filter(Boolean).join(", ") || "—"}</td>
                    <td class="px-3 py-2 text-studio-muted">{model.status ?? "—"}</td>
                  </tr>
                {/each}
              </tbody>
            </table>
          </div>
        {/if}
      </section>
    {:else}
      <p class="text-body-sm text-studio-muted">No provider matches “{search}”.</p>
    {/each}
  </div>
{/if}
