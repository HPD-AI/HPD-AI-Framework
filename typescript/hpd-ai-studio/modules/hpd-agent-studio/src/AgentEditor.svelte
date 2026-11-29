<script lang="ts">
  import type {
    AgentConfig, AgentDefinitionDto, MiddlewareDescriptorDto, ProviderDescriptorDto, ToolHarnessDescriptorDto,
  } from "@hpd-research/hpd-agent-client";
  import { StudioButton, StudioNotice, StudioPanel, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import { materializeAgentConfigYaml } from "./agent-config-yaml.ts";
  import { referenceName } from "./composition.ts";
  import { definitionErrors, errorsAt, replacementUpdate, type DefinitionError, type DefinitionErrors } from "./definition.ts";
  import { clearDraft, readDraft, writeDraft } from "./drafts.ts";
  import { message } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import StructuredConfigurationEditor from "./StructuredConfigurationEditor.svelte";

  type Draft = Record<string, any>;
  type SectionId = "identity" | "model" | "runtime" | "capabilities" | "reliability" | "advanced";

  interface Props {
    /** `create` saves a new stored agent; `edit` replaces the portable settings of the stored agent `agentId`. */
    mode: "create" | "edit";
    /** The definition to start from: defaults, a code agent's portable part, or the stored agent being edited. */
    initial: AgentConfig;
    agentId?: string;
    /** The id a new agent starts with; the user can change it. */
    suggestedId?: string;
    saveLabel?: string;
    /** Where the unsaved draft is kept, so it survives the page being mounted again. */
    draftKey: string;
    onsaved: (definition: AgentDefinitionDto) => void;
    oncancel?: () => void;
  }

  let { mode, initial, agentId: fixedId = "", suggestedId = "", saveLabel, draftKey, onsaved, oncancel }: Props = $props();

  const client = requireAgentStudioRuntime().agentClient;
  const sections: readonly { id: SectionId; label: string; summary: string; roots: readonly string[] }[] = Object.freeze([
    { id: "identity", label: "Identity", summary: "Id, display name, and instructions.", roots: ["id", "name", "systemInstructions"] },
    { id: "model", label: "Model", summary: "Provider, model, endpoint, and sampling.", roots: ["clients", "providerProfiles", "providerDefaults"] },
    { id: "runtime", label: "Runtime", summary: "Loop limits, continuation, subagents, and history.",
      roots: ["maxAgenticIterations", "maxSubAgentDepth", "continuationExtensionAmount", "agenticLoop", "enableParentCommunication",
        "allowUserQuestions", "includeReasoningInModelHistory", "coalesceDeltas"] },
    { id: "capabilities", label: "Capabilities", summary: "Harnesses, middleware, collapsing, skills, and tool output.",
      roots: ["toolHarnesses", "middlewares", "collapsing", "toolSelection", "toolOutputs", "skills", "mcp"] },
    { id: "reliability", label: "Reliability", summary: "Validation, retries, Goals, retention, and shutdown.",
      roots: ["validation", "errorHandling", "resilience", "goals", "backgroundResponses", "operationRetention", "shutdown"] },
    { id: "advanced", label: "Advanced", summary: "Every other section, with typed controls.", roots: [] },
  ]);

  interface SavedDraft { draft: Draft; newId: string; section: SectionId; }
  // svelte-ignore state_referenced_locally
  const restored = readDraft<SavedDraft>(draftKey);
  let section: SectionId = $state(restored?.section ?? "identity");
  let materialization: "json" | "yaml" = $state("json");
  // svelte-ignore state_referenced_locally
  let newId = $state(restored?.newId ?? suggestedId);
  // svelte-ignore state_referenced_locally
  let draft: Draft = $state(restored?.draft ?? JSON.parse(JSON.stringify(initial)) as Draft);
  let busy = $state(false);
  let showRestored = $state(restored !== null);
  let errors = $state<DefinitionErrors | null>(null);
  let providers = $state<ProviderDescriptorDto[]>([]);
  let harnesses = $state<ToolHarnessDescriptorDto[]>([]);
  let middleware = $state<MiddlewareDescriptorDto[]>([]);
  let compositionFailure = $state("");

  const id = $derived(mode === "edit" ? fixedId : newId.trim());
  const materialized = $derived(prune(clone(draft)) as AgentConfig ?? {});
  const configJson = $derived(JSON.stringify(materialized, null, 2));
  const configYaml = $derived(materializeAgentConfigYaml(materialized));
  const idValid = $derived(/^[A-Za-z0-9._-]{1,128}$/u.test(id));
  const ready = $derived(idValid && text(draft.name).trim().length > 0);
  const chatProviders = $derived(providers.filter(provider => provider.families.includes("Chat")));
  const selectedProvider = $derived(chatProviders.find(provider => provider.key === get("clients.chat.provider.key")
    || provider.aliases.includes(text(get("clients.chat.provider.key")))) ?? null);
  const harnessNames = $derived(((draft.toolHarnesses ?? []) as unknown[]).map(item => referenceName(item as never)));
  const middlewareNames = $derived(((draft.middlewares ?? []) as unknown[]).map(item => referenceName(item as never)));

  // Only a draft that differs from where the editor started is kept.
  // svelte-ignore state_referenced_locally
  const pristine = JSON.stringify({ draft: initial, newId: suggestedId });
  $effect(() => {
    if (JSON.stringify({ draft, newId }) === pristine) clearDraft(draftKey);
    else writeDraft(draftKey, { draft, newId, section } satisfies SavedDraft);
  });

  function discardDraft(): void {
    draft = JSON.parse(JSON.stringify(initial)) as Draft;
    newId = suggestedId;
    errors = null;
    showRestored = false;
  }

  function cancel(): void {
    clearDraft(draftKey);
    oncancel?.();
  }

  $effect(() => {
    if (!client) return;
    const controller = new AbortController();
    Promise.all([
      client.composition.providers({ signal: controller.signal }),
      client.composition.harnesses({ signal: controller.signal }),
      client.composition.middleware({ signal: controller.signal }),
    ])
      .then(([p, h, m]) => { providers = p; harnesses = h; middleware = m; })
      .catch(error => { if (!controller.signal.aborted) compositionFailure = message(error); });
    return () => controller.abort();
  });

  async function save(): Promise<void> {
    if (!client || busy || !ready) return;
    busy = true;
    errors = null;
    try {
      const config = materialized;
      const saved = mode === "edit"
        ? await client.agents.update(id, { config: replacementUpdate(initial, config) })
        : await client.agents.create({ agentId: id, config });
      clearDraft(draftKey);
      onsaved(saved);
    } catch (error) {
      errors = definitionErrors(error);
      const first = errors.items.map(sectionOf).find(value => value !== null);
      if (first) section = first;
    } finally {
      busy = false;
    }
  }

  function sectionOf(item: DefinitionError): SectionId | null {
    if (!item.path) return null;
    const root = item.path.split(/[.[]/u)[0]!;
    return sections.find(candidate => candidate.roots.includes(root))?.id ?? "advanced";
  }

  function sectionErrors(id: SectionId): number {
    return errors?.items.filter(item => sectionOf(item) === id).length ?? 0;
  }

  function at(path: string): readonly DefinitionError[] {
    return errorsAt(errors, path);
  }

  function text(value: unknown): string {
    return typeof value === "string" ? value : "";
  }

  function get(path: string): unknown {
    return path.split(".").reduce<unknown>((current, key) =>
      current !== null && typeof current === "object" ? (current as Record<string, unknown>)[key] : undefined, draft);
  }

  function set(path: string, value: unknown): void {
    const next = clone(draft);
    const keys = path.split(".");
    let current: Record<string, any> = next;
    for (const key of keys.slice(0, -1)) {
      const child = current[key];
      current[key] = child !== null && typeof child === "object" && !Array.isArray(child) ? child : {};
      current = current[key];
    }
    const last = keys.at(-1)!;
    if (value === undefined || (typeof value === "string" && value.length === 0)) delete current[last];
    else current[last] = value;
    draft = next;
  }

  function clone(value: Draft): Draft {
    return JSON.parse(JSON.stringify(value)) as Draft;
  }

  function setNumber(path: string, value: string, integer = true): void {
    if (value.trim() === "") { set(path, undefined); return; }
    const parsed = Number(value);
    if (!Number.isFinite(parsed)) return;
    set(path, integer ? Math.trunc(parsed) : parsed);
  }

  function numberText(value: unknown): string {
    return typeof value === "number" && Number.isFinite(value) ? String(value) : "";
  }

  function triState(value: unknown): string {
    return typeof value === "boolean" ? String(value) : "inherit";
  }

  function setProvider(key: string): void {
    set("clients.chat.provider.key", key || undefined);
    const provider = chatProviders.find(candidate => candidate.key === key);
    const model = text(get("clients.chat.modelName"));
    if (provider && provider.models.length > 0 && !provider.models.some(candidate => candidate.id === model))
      set("clients.chat.modelName", provider.models[0]!.id);
  }

  function toggleHarness(identity: string, on: boolean): void {
    const current = (draft.toolHarnesses ?? []) as unknown[];
    set("toolHarnesses", on
      ? [...current, { name: identity }]
      : current.filter(item => referenceName(item as never) !== identity));
  }

  function removeReference(path: "toolHarnesses" | "middlewares", index: number): void {
    set(path, ((draft[path] ?? []) as unknown[]).filter((_, position) => position !== index));
  }

  function toggleMiddleware(identity: string, on: boolean): void {
    const current = (draft.middlewares ?? []) as unknown[];
    set("middlewares", on
      ? [...current, { name: identity }]
      : current.filter(item => referenceName(item as never) !== identity));
  }

  function prune(value: unknown): unknown {
    if (Array.isArray(value)) {
      const items = value.map(prune).filter(item => item !== undefined);
      return items.length > 0 ? items : undefined;
    }
    if (value !== null && typeof value === "object") {
      const result: Record<string, unknown> = {};
      for (const [key, member] of Object.entries(value as Record<string, unknown>)) {
        const pruned = prune(member);
        if (pruned !== undefined) result[key] = pruned;
      }
      return Object.keys(result).length > 0 ? result : undefined;
    }
    if (value === undefined || value === null || value === "") return undefined;
    return value;
  }
</script>

{#snippet fieldErrors(path: string)}
  {#each at(path) as item (item.message)}
    <span class="text-meta text-studio-danger studio-text-safe" role="alert">{item.message}</span>
  {/each}
{/snippet}

<div class="grid gap-4">
  {#if showRestored}
    <StudioNotice tone="info" title="Unsaved changes restored">
      <p>This tab kept the changes you had not saved yet.</p>
      <div class="mt-2 flex gap-2">
        <StudioButton size="small" type="button" onclick={() => (showRestored = false)}>Keep them</StudioButton>
        <StudioButton size="small" type="button" onclick={discardDraft}>Start over</StudioButton>
      </div>
    </StudioNotice>
  {/if}
  {#if errors}
    <StudioNotice tone="danger" title={errors.title}>
      <ul class="grid gap-1.5">
        {#each errors.items as item (item.path + item.message)}
          <li class="studio-text-safe">
            {#if item.path}
              <button type="button" class="font-mono text-xs underline" onclick={() => { const target = sectionOf(item); if (target) section = target; }}>{item.path}</button>
            {/if}
            {#if item.code}<span class="font-mono text-xs text-studio-muted">{item.code}</span>{/if}
            <span class="block">{item.message}</span>
          </li>
        {/each}
      </ul>
    </StudioNotice>
  {/if}
  {#if compositionFailure}
    <StudioNotice tone="warning" title="The runtime's composition could not be read">
      <p class="studio-text-safe">{compositionFailure}. Provider, harness, and middleware lists are empty; names typed in the advanced section are still checked when you save.</p>
    </StudioNotice>
  {/if}

  <div class="grid gap-4 xl:grid-cols-[minmax(10rem,.55fr)_minmax(28rem,1.35fr)_minmax(22rem,.9fr)]">
    <nav class="flex flex-wrap content-start gap-2 xl:grid" aria-label="Definition sections">
      {#each sections as item (item.id)}
        {@const count = sectionErrors(item.id)}
        <button type="button" aria-current={section === item.id ? "step" : undefined}
          class={["rounded-studio border px-3 py-2 text-left xl:p-3", section === item.id ? "border-studio-focus bg-studio-panel-raised" : "border-studio-line bg-studio-panel", count > 0 && "!border-studio-danger"]}
          onclick={() => section = item.id}>
          <span class="flex items-center justify-between gap-2">
            <strong class="text-body-sm">{item.label}</strong>
            {#if count > 0}<StudioStatusBadge tone="danger">{count}</StudioStatusBadge>{/if}
          </span>
          <span class="mt-1 hidden text-meta text-studio-muted xl:block">{item.summary}</span>
        </button>
      {/each}
    </nav>

    <div class="grid content-start gap-4">
      {#if section === "identity"}
        <StudioPanel title="Identity and instructions">
          <div class="grid gap-4">
            <label class="grid gap-1"><span class="studio-label">Agent id *</span>
              {#if mode === "edit"}
                <input class="studio-input font-mono" value={fixedId} disabled />
                <span class="text-meta text-studio-muted">A stored agent keeps its id.</span>
              {:else}
                <input class="studio-input font-mono" bind:value={newId} maxlength="128" placeholder="research-agent" aria-invalid={at("id").length > 0 || (newId.length > 0 && !idValid)} />
                <span class="text-meta text-studio-muted">1–128 letters, digits, dots, hyphens, or underscores. It cannot change later.</span>
              {/if}
              {@render fieldErrors("id")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Display name *</span>
              <input class="studio-input" value={text(draft.name)} maxlength="256" aria-invalid={at("name").length > 0}
                oninput={event => set("name", event.currentTarget.value)} />
              {@render fieldErrors("name")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Instructions</span>
              <textarea class="studio-input min-h-64" value={text(draft.systemInstructions)} maxlength="65536" aria-invalid={at("systemInstructions").length > 0}
                oninput={event => set("systemInstructions", event.currentTarget.value)}></textarea>
              <span class="text-meta text-studio-muted">Saved as <code>systemInstructions</code>.</span>
              {@render fieldErrors("systemInstructions")}
            </label>
          </div>
        </StudioPanel>
      {:else if section === "model"}
        <StudioPanel title="Chat model" description="A provider of the runtime's composition and one of its models. Credentials stay with the host: a definition names secrets, never keys.">
          <div class="grid gap-4 md:grid-cols-2">
            <label class="grid gap-1"><span class="studio-label">Provider</span>
              <select class="studio-input" value={text(get("clients.chat.provider.key"))} aria-invalid={at("clients.chat.provider").length > 0}
                onchange={event => setProvider(event.currentTarget.value)}>
                <option value="">None</option>
                {#each chatProviders as provider (provider.key)}<option value={provider.key}>{provider.displayName} ({provider.key})</option>{/each}
                {#if text(get("clients.chat.provider.key")) && !selectedProvider}
                  <option value={text(get("clients.chat.provider.key"))}>{text(get("clients.chat.provider.key"))} (not in the composition)</option>
                {/if}
              </select>
              {@render fieldErrors("clients.chat.provider")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Model</span>
              <input class="studio-input font-mono" list="agent-editor-models" value={text(get("clients.chat.modelName"))} placeholder="model-id"
                aria-invalid={at("clients.chat.modelName").length > 0} oninput={event => set("clients.chat.modelName", event.currentTarget.value)} />
              <datalist id="agent-editor-models">
                {#each selectedProvider?.models ?? [] as model (model.id)}<option value={model.id}>{model.displayName ?? model.id}</option>{/each}
              </datalist>
              <span class="text-meta text-studio-muted">{selectedProvider && selectedProvider.models.length > 0 ? `${selectedProvider.models.length} models listed; any model id is accepted.` : "Any model id the provider serves."}</span>
              {@render fieldErrors("clients.chat.modelName")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Endpoint override</span>
              <input class="studio-input font-mono" value={text(get("clients.chat.endpoint"))} placeholder="Provider default"
                oninput={event => set("clients.chat.endpoint", event.currentTarget.value)} />
              {@render fieldErrors("clients.chat.endpoint")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Provider backend</span>
              <input class="studio-input font-mono" value={text(get("clients.chat.provider.backend"))} placeholder="Default backend"
                oninput={event => set("clients.chat.provider.backend", event.currentTarget.value)} />
            </label>
            <label class="grid gap-1"><span class="studio-label">Temperature</span>
              <input class="studio-input" type="number" min="0" max="2" step="0.1" value={numberText(get("clients.chat.temperature"))}
                oninput={event => setNumber("clients.chat.temperature", event.currentTarget.value, false)} />
            </label>
            <label class="grid gap-1"><span class="studio-label">Top P</span>
              <input class="studio-input" type="number" min="0" max="1" step="0.05" value={numberText(get("clients.chat.topP"))}
                oninput={event => setNumber("clients.chat.topP", event.currentTarget.value, false)} />
            </label>
            <label class="grid gap-1"><span class="studio-label">Max output tokens</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("clients.chat.maxOutputTokens"))}
                oninput={event => setNumber("clients.chat.maxOutputTokens", event.currentTarget.value)} />
            </label>
            <label class="grid gap-1"><span class="studio-label">Transport</span>
              <select class="studio-input" value={numberText(get("clients.transport")) || "0"}
                onchange={event => setNumber("clients.transport", event.currentTarget.value)}>
                <option value="0">Auto</option><option value="1">Chat</option><option value="2">Realtime</option>
              </select>
            </label>
          </div>
          {#if selectedProvider && selectedProvider.secretNames.length > 0}
            <p class="text-body-sm text-studio-muted">{selectedProvider.displayName} reads <span class="font-mono">{selectedProvider.secretNames.join(", ")}</span> from the host's secrets.</p>
          {/if}
        </StudioPanel>
        {#if at("clients").some(item => !item.path.startsWith("clients.chat"))}
          <StudioNotice tone="danger" title="Other client families">
            {#each at("clients").filter(item => !item.path.startsWith("clients.chat")) as item (item.message)}<p class="studio-text-safe"><span class="font-mono text-xs">{item.path}</span> {item.message}</p>{/each}
            <p>Edit them in the advanced section.</p>
          </StudioNotice>
        {/if}
      {:else if section === "runtime"}
        <StudioPanel title="Agent loop" description="Bound model turns, delegation depth, continuation, and history behavior.">
          <div class="grid gap-4 md:grid-cols-2">
            <label class="grid gap-1"><span class="studio-label">Maximum iterations</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("maxAgenticIterations"))} aria-invalid={at("maxAgenticIterations").length > 0}
                oninput={event => setNumber("maxAgenticIterations", event.currentTarget.value)} />
              {@render fieldErrors("maxAgenticIterations")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Maximum subagent depth</span>
              <input class="studio-input" type="number" min="0" value={numberText(get("maxSubAgentDepth"))}
                oninput={event => setNumber("maxSubAgentDepth", event.currentTarget.value)} />
              {@render fieldErrors("maxSubAgentDepth")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Continuation extension</span>
              <input class="studio-input" type="number" min="0" value={numberText(get("continuationExtensionAmount"))}
                oninput={event => setNumber("continuationExtensionAmount", event.currentTarget.value)} />
            </label>
            <label class="grid gap-1"><span class="studio-label">Parallel functions</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("agenticLoop.maxParallelFunctions"))}
                placeholder="Unlimited" oninput={event => setNumber("agenticLoop.maxParallelFunctions", event.currentTarget.value)} />
            </label>
            <label class="grid gap-1"><span class="studio-label">Maximum turn duration</span>
              <input class="studio-input font-mono" value={text(get("agenticLoop.maxTurnDuration"))} placeholder="00:05:00"
                oninput={event => set("agenticLoop.maxTurnDuration", event.currentTarget.value)} />
              {@render fieldErrors("agenticLoop")}
            </label>
            <label class="grid gap-1"><span class="studio-label">Parent communication</span>
              <select class="studio-input" value={triState(get("enableParentCommunication"))}
                onchange={event => set("enableParentCommunication", event.currentTarget.value === "inherit" ? undefined : event.currentTarget.value === "true")}>
                <option value="inherit">Framework default</option><option value="true">Enabled</option><option value="false">Disabled</option>
              </select>
            </label>
          </div>
        </StudioPanel>
        <StudioPanel title="Behavior">
          <div class="grid gap-3 sm:grid-cols-2">
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={draft.allowUserQuestions === true}
              onchange={event => set("allowUserQuestions", event.currentTarget.checked)} />Let the agent ask the user questions</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={draft.includeReasoningInModelHistory === true}
              onchange={event => set("includeReasoningInModelHistory", event.currentTarget.checked)} />Include prior reasoning in model history</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={draft.coalesceDeltas === true}
              onchange={event => set("coalesceDeltas", event.currentTarget.checked)} />Coalesce streaming deltas</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("agenticLoop.terminateOnUnknownCalls") === true}
              onchange={event => set("agenticLoop.terminateOnUnknownCalls", event.currentTarget.checked)} />Stop on unknown function calls</label>
          </div>
        </StudioPanel>
      {:else if section === "capabilities"}
        <StudioPanel title="Tool harnesses" description="Harnesses of the runtime's composition, referenced by activation identity. Narrow one to some of its functions in the advanced section.">
          <div class="grid gap-1">
            {#each harnesses as harness (harness.identity)}
              {@const index = harnessNames.indexOf(harness.identity)}
              <label class="flex items-start gap-2 rounded-studio px-2 py-1.5 text-body-sm hover:bg-studio-panel-soft">
                <input class="mt-1" type="checkbox" checked={index >= 0} onchange={event => toggleHarness(harness.identity, event.currentTarget.checked)} />
                <span class="min-w-0">
                  <span class="font-semibold">{harness.name}</span>
                  <span class="text-studio-muted"> · {harness.functions.length} functions</span>
                  <span class="block font-mono text-xs text-studio-muted studio-text-safe">{harness.identity}</span>
                  {#if index >= 0}{@render fieldErrors(`toolHarnesses[${index}]`)}{/if}
                </span>
              </label>
            {:else}
              <p class="text-body-sm text-studio-muted">The runtime's composition has no harnesses.</p>
            {/each}
            {#each harnessNames as name, index (index)}
              {#if !harnesses.some(harness => harness.identity === name)}
                <div class="flex items-start justify-between gap-2 rounded-studio border border-studio-danger px-2 py-1.5 text-body-sm">
                  <span class="min-w-0"><span class="font-mono text-xs studio-text-safe">{name || "(empty)"}</span><span class="block text-meta text-studio-muted">Not in the runtime's composition.</span>{@render fieldErrors(`toolHarnesses[${index}]`)}</span>
                  <StudioButton class="shrink-0" size="small" type="button" onclick={() => removeReference("toolHarnesses", index)}>Remove</StudioButton>
                </div>
              {/if}
            {/each}
          </div>
        </StudioPanel>
        <StudioPanel title="Middleware" description="Middleware of the runtime's composition, run in the order listed.">
          <div class="grid gap-1">
            {#each middleware as item (item.identity)}
              {@const index = middlewareNames.indexOf(item.identity)}
              <label class="flex items-start gap-2 rounded-studio px-2 py-1.5 text-body-sm hover:bg-studio-panel-soft">
                <input class="mt-1" type="checkbox" checked={index >= 0} onchange={event => toggleMiddleware(item.identity, event.currentTarget.checked)} />
                <span class="min-w-0">
                  <span class="font-semibold">{item.name}</span>
                  {#if item.keepsSessionState || item.keepsThreadState}<span class="text-studio-muted"> · keeps {item.keepsSessionState ? "session" : "thread"} state</span>{/if}
                  <span class="block font-mono text-xs text-studio-muted studio-text-safe">{item.identity}</span>
                  {#if index >= 0}{@render fieldErrors(`middlewares[${index}]`)}{/if}
                </span>
              </label>
            {:else}
              <p class="text-body-sm text-studio-muted">The runtime's composition has no middleware a definition can declare.</p>
            {/each}
            {#each middlewareNames as name, index (index)}
              {#if !middleware.some(item => item.identity === name)}
                <div class="flex items-start justify-between gap-2 rounded-studio border border-studio-danger px-2 py-1.5 text-body-sm">
                  <span class="min-w-0"><span class="font-mono text-xs studio-text-safe">{name || "(empty)"}</span><span class="block text-meta text-studio-muted">Not in the runtime's composition.</span>{@render fieldErrors(`middlewares[${index}]`)}</span>
                  <StudioButton class="shrink-0" size="small" type="button" onclick={() => removeReference("middlewares", index)}>Remove</StudioButton>
                </div>
              {/if}
            {/each}
          </div>
        </StudioPanel>
        <StudioPanel title="Tool visibility and collapsing">
          <div class="grid gap-3 sm:grid-cols-2">
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("collapsing.enabled") !== false}
              onchange={event => set("collapsing.enabled", event.currentTarget.checked)} />Collapse harness functions</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("collapsing.collapseClientTools") === true}
              onchange={event => set("collapsing.collapseClientTools", event.currentTarget.checked)} />Collapse client tools</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("collapsing.enableErrorRecovery") !== false}
              onchange={event => set("collapsing.enableErrorRecovery", event.currentTarget.checked)} />Recover invalid container calls</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("collapsing.hideToolHarnessInteractionsWithinTurn") !== false}
              onchange={event => set("collapsing.hideToolHarnessInteractionsWithinTurn", event.currentTarget.checked)} />Hide container interactions within the turn</label>
            <label class="grid gap-1"><span class="studio-label">Tool selection mode</span>
              <select class="studio-input" value={text(get("toolSelection.toolMode")) || "Auto"}
                onchange={event => set("toolSelection.toolMode", event.currentTarget.value)}>
                {#each ["Auto", "None", "RequireAny", "RequireSpecific"] as option (option)}<option value={option}>{option}</option>{/each}
              </select>
            </label>
            {#if get("toolSelection.toolMode") === "RequireSpecific"}
              <label class="grid gap-1"><span class="studio-label">Required function</span>
                <input class="studio-input font-mono" value={text(get("toolSelection.requiredFunctionName"))}
                  oninput={event => set("toolSelection.requiredFunctionName", event.currentTarget.value)} />
              </label>
            {/if}
          </div>
          {@render fieldErrors("collapsing")}
          {@render fieldErrors("toolSelection")}
        </StudioPanel>
        <StudioPanel title="Tool output and skills">
          <div class="grid gap-3 sm:grid-cols-2">
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("toolOutputs.enabled") !== false}
              onchange={event => set("toolOutputs.enabled", event.currentTarget.checked)} />Offload large tool results</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("toolOutputs.contentRetrievalEnabled") !== false}
              onchange={event => set("toolOutputs.contentRetrievalEnabled", event.currentTarget.checked)} />Allow stored-content retrieval</label>
            <label class="grid gap-1"><span class="studio-label">Inline result bytes</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("toolOutputs.maxInlineResultBytes"))}
                oninput={event => setNumber("toolOutputs.maxInlineResultBytes", event.currentTarget.value)} />
            </label>
            <label class="grid gap-1"><span class="studio-label">Skill instruction delivery</span>
              <select class="studio-input" value={numberText(get("skills.instructionDelivery")) || "0"}
                onchange={event => setNumber("skills.instructionDelivery", event.currentTarget.value)}>
                <option value="0">Tool result</option><option value="1">Tool result and system reinforcement</option>
              </select>
            </label>
          </div>
          {@render fieldErrors("toolOutputs")}
          {@render fieldErrors("skills")}
          {@render fieldErrors("mcp")}
        </StudioPanel>
      {:else if section === "reliability"}
        <StudioPanel title="Validation and errors">
          <div class="grid gap-3 sm:grid-cols-2">
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("validation.enableAsyncValidation") === true}
              onchange={event => set("validation.enableAsyncValidation", event.currentTarget.checked)} />Validate the provider when the agent is built</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("validation.failOnValidationError") === true}
              onchange={event => set("validation.failOnValidationError", event.currentTarget.checked)} />Fail the build on validation errors</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("errorHandling.normalizeErrors") !== false}
              onchange={event => set("errorHandling.normalizeErrors", event.currentTarget.checked)} />Normalize provider errors</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("errorHandling.includeDetailedErrorsInChat") !== false}
              onchange={event => set("errorHandling.includeDetailedErrorsInChat", event.currentTarget.checked)} />Include detailed tool errors in chat</label>
          </div>
        </StudioPanel>
        <StudioPanel title="Retries and loop protection">
          <div class="grid gap-4 md:grid-cols-2">
            <label class="grid gap-1"><span class="studio-label">Model retries</span>
              <input class="studio-input" type="number" min="0" value={numberText(get("resilience.retry.modelRetries.maxRetries"))}
                oninput={event => setNumber("resilience.retry.modelRetries.maxRetries", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Function retries</span>
              <input class="studio-input" type="number" min="0" value={numberText(get("resilience.retry.functionRetries.maxRetries"))}
                oninput={event => setNumber("resilience.retry.functionRetries.maxRetries", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Circuit breaker calls</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("resilience.circuitBreaker.maxConsecutiveCalls"))}
                oninput={event => setNumber("resilience.circuitBreaker.maxConsecutiveCalls", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Consecutive error limit</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("resilience.consecutiveErrors.maxConsecutiveErrors"))}
                oninput={event => setNumber("resilience.consecutiveErrors.maxConsecutiveErrors", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Function timeout</span>
              <input class="studio-input font-mono" value={text(get("resilience.functionTimeout"))} placeholder="00:00:30"
                oninput={event => set("resilience.functionTimeout", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Maximum total errors</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("resilience.totalErrors.maxTotalErrors"))}
                oninput={event => setNumber("resilience.totalErrors.maxTotalErrors", event.currentTarget.value)} /></label>
          </div>
          {@render fieldErrors("resilience")}
        </StudioPanel>
        <StudioPanel title="Goals and background responses">
          <div class="grid gap-3 sm:grid-cols-2">
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("goals.enabled") === true}
              onchange={event => set("goals.enabled", event.currentTarget.checked)} />Enable persistent Goals</label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("goals.allowModelCreatedGoals") !== false}
              onchange={event => set("goals.allowModelCreatedGoals", event.currentTarget.checked)} />Let the model create Goals</label>
            <label class="grid gap-1"><span class="studio-label">Goal objective limit</span>
              <input class="studio-input" type="number" min="1" value={numberText(get("goals.maximumObjectiveLength"))}
                oninput={event => setNumber("goals.maximumObjectiveLength", event.currentTarget.value)} /></label>
            <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" checked={get("backgroundResponses.defaultAllow") === true}
              onchange={event => set("backgroundResponses.defaultAllow", event.currentTarget.checked)} />Allow background responses by default</label>
          </div>
          {@render fieldErrors("goals")}
        </StudioPanel>
        <StudioPanel title="Retention and shutdown">
          <div class="grid gap-4 md:grid-cols-2">
            <label class="grid gap-1"><span class="studio-label">Terminal retention</span>
              <input class="studio-input font-mono" value={text(get("operationRetention.terminalRetention"))} placeholder="30.00:00:00"
                oninput={event => set("operationRetention.terminalRetention", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Provider deduplication retention</span>
              <input class="studio-input font-mono" value={text(get("operationRetention.providerDeduplicationRetention"))} placeholder="90.00:00:00"
                oninput={event => set("operationRetention.providerDeduplicationRetention", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Graceful drain timeout</span>
              <input class="studio-input font-mono" value={text(get("shutdown.gracefulDrainTimeout"))} placeholder="00:00:30"
                oninput={event => set("shutdown.gracefulDrainTimeout", event.currentTarget.value)} /></label>
            <label class="grid gap-1"><span class="studio-label">Cancellation drain timeout</span>
              <input class="studio-input font-mono" value={text(get("shutdown.cancellationDrainTimeout"))} placeholder="00:00:10"
                oninput={event => set("shutdown.cancellationDrainTimeout", event.currentTarget.value)} /></label>
          </div>
          {@render fieldErrors("operationRetention")}
          {@render fieldErrors("shutdown")}
        </StudioPanel>
      {:else}
        {#if errors && errors.items.some(item => sectionOf(item) === "advanced")}
          <StudioNotice tone="danger" title="Errors in these sections">
            {#each errors.items.filter(item => sectionOf(item) === "advanced") as item (item.path + item.message)}
              <p class="studio-text-safe"><span class="font-mono text-xs">{item.path}</span> {item.message}</p>
            {/each}
          </StudioNotice>
        {/if}
        <StructuredConfigurationEditor config={draft} onchange={(path, value) => set(path, value)} />
      {/if}
    </div>

    <aside class="grid content-start gap-4 xl:sticky xl:top-4 xl:max-h-[calc(100vh-2rem)]">
      <StudioPanel title="Definition" description="The portable definition these controls write. It is what Studio saves.">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex gap-2" role="group" aria-label="Format">
            <StudioButton size="small" variant={materialization === "json" ? "primary" : "default"} aria-pressed={materialization === "json"}
              type="button" onclick={() => materialization = "json"}>JSON</StudioButton>
            <StudioButton size="small" variant={materialization === "yaml" ? "primary" : "default"} aria-pressed={materialization === "yaml"}
              type="button" onclick={() => materialization = "yaml"}>YAML</StudioButton>
          </div>
          <StudioStatusBadge>{Object.keys(materialized).length} sections</StudioStatusBadge>
        </div>
        <pre class="max-h-[38rem] overflow-auto whitespace-pre-wrap rounded-studio border border-studio-line bg-studio-panel-raised p-3 font-mono text-xs studio-text-safe">{materialization === "json" ? configJson : configYaml}</pre>
      </StudioPanel>
      <div class="flex flex-wrap gap-2">
        <StudioButton variant="primary" type="button" loading={busy} disabled={!ready || !client} onclick={() => void save()}>
          {saveLabel ?? (mode === "edit" ? "Save changes" : "Create agent")}
        </StudioButton>
        {#if oncancel}<StudioButton type="button" disabled={busy} onclick={cancel}>Cancel</StudioButton>{/if}
      </div>
      {#if !idValid && id.length > 0}<p class="text-meta text-studio-danger">The id must be 1–128 letters, digits, dots, hyphens, or underscores.</p>{/if}
      <p class="text-meta text-studio-muted">The runtime checks the definition against its composition when it is saved; errors appear on the fields they name.</p>
    </aside>
  </div>
</div>
