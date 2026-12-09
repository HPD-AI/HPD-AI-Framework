<script lang="ts">
  import { StudioButton, StudioDialog, StudioEmptyState, StudioMenu, StudioNotice, StudioStatusBadge, StudioTabs } from "@hpd-research/hpd-studio-design";
  import { onDestroy } from "svelte";
  import ProviderModelList from "./ProviderModels.svelte";
  import { message } from "./format.ts";
  import { newSecretName, suggestedKeyName, targetConnections, type ProviderConnection, type ProviderTarget } from "./provider-connections.ts";
  import { isChatModel, readProviderModels, text, type ProviderCommands, type ProviderCredentials, type ReviewedCommand } from "./provider-setup.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  interface Props {
    target: ProviderTarget;
    credentials: ProviderCredentials;
    runner: ProviderCommands | null;
    onchanged: () => void;
  }

  let { target, credentials, runner, onchanged }: Props = $props();
  const client = requireAgentStudioRuntime().client;

  type Tab = "connections" | "models" | "settings";
  type Action = "rename" | "replace" | "default" | "remove";
  type Dialog =
    | { kind: "key"; replacing: ProviderConnection | null }
    | { kind: "rename"; connection: ProviderConnection }
    | { kind: "remove"; connection: ProviderConnection; reviewed: ReviewedCommand }
    | { kind: "account" };
  type SignIn =
    | { step: "device"; accountId: string; transactionId: string; userCode: string; verificationUri: string; status: string; expiresAt: number | null }
    | { step: "browser"; accountId: string; transactionId: string; authorizationUri: string };
  type TestResult = { connectionId: string; ok: boolean; text: string };

  let tab = $state<Tab>("connections");
  let dialog = $state<Dialog | null>(null);
  let keyValue = $state("");
  let nameValue = $state("");
  let accountId = $state("default");
  let flow = $state<"browser" | "device">("device");
  let signIn = $state<SignIn | null>(null);
  let callbackUrl = $state("");
  let busy = $state(false);
  let testing = $state("");
  let failure = $state("");
  let notice = $state("");
  let result = $state<TestResult | null>(null);
  let testModel = $state("");
  let suggestedModel = $state("");
  let now = $state(Date.now());
  let polling: AbortController | null = null;

  const connections = $derived(targetConnections(target, credentials));
  const canAddKey = $derived(target.declaredSecret !== null && credentials.canSave && !!runner);
  const canSignIn = $derived(target.signIn !== null && !!runner);
  const model = $derived(testModel.trim() || suggestedModel);
  const validAccount = $derived(/^[A-Za-z0-9._-]{1,64}$/.test(accountId));
  const accountTaken = $derived(connections.some(connection => connection.account?.accountId === accountId));

  // A different target starts clean. Keyed on the ID: every reload gives a new target object.
  const targetId = $derived(target.id);
  const providerKey = $derived(target.providerKey);
  $effect(() => {
    void targetId;
    tab = "connections";
    failure = "";
    notice = "";
    result = null;
    testModel = "";
  });

  // The test model: the cheapest listed chat model with tool calls, unless the user names one.
  $effect(() => {
    const controller = new AbortController();
    suggestedModel = "";
    client.listProviderModels(providerKey, controller.signal)
      .then(value => {
        const models = readProviderModels(value).models.filter(item => isChatModel(item) && item.toolCalls && item.status !== "deprecated");
        const cheapest = [...models].sort((left, right) => (left.cost?.output ?? Infinity) - (right.cost?.output ?? Infinity))[0];
        suggestedModel = cheapest?.id ?? "";
      })
      .catch(() => {});
    return () => controller.abort();
  });

  $effect(() => {
    if (signIn?.step !== "device") return;
    const timer = setInterval(() => (now = Date.now()), 1_000);
    return () => clearInterval(timer);
  });

  onDestroy(() => {
    polling?.abort();
    if (dialog?.kind === "remove") runner?.discard();
  });

  async function act(work: () => Promise<void>): Promise<void> {
    if (busy || !runner) return;
    busy = true;
    failure = "";
    notice = "";
    try { await work(); } catch (error) { failure = message(error); } finally { busy = false; }
  }

  function openKey(replacing: ProviderConnection | null): void {
    keyValue = "";
    nameValue = replacing?.name ?? suggestedKeyName(target, connections);
    failure = "";
    dialog = { kind: "key", replacing };
  }

  function saveKey(): Promise<void> {
    const current = dialog;
    if (current?.kind !== "key") return Promise.resolve();
    const secretName = current.replacing?.secretName ?? newSecretName(target, nameValue, credentials);
    if (!secretName) { failure = "Studio couldn't choose a name for this key. Try another name."; return Promise.resolve(); }
    const displayName = nameValue.trim() || null;
    return act(async () => {
      // Saving in this dialog is the user's confirmation, so the reviewed command is acknowledged and run at once.
      await runner!.execute(await runner!.review("agent.provider.key.save", { displayName, secretName, value: keyValue }));
      keyValue = "";
      dialog = null;
      onchanged();
      notice = current.replacing ? `${displayName ?? secretName} replaced.` : `${displayName ?? secretName} saved.`;
      if (model) await test(`key:${secretName}`, false);
    });
  }

  function rename(): Promise<void> {
    const current = dialog;
    if (current?.kind !== "rename") return Promise.resolve();
    return act(async () => {
      await runner!.run("agent.provider.connection.rename", { connectionId: current.connection.id, displayName: nameValue.trim() || null });
      dialog = null;
      onchanged();
    });
  }

  function makeDefault(connection: ProviderConnection): Promise<void> {
    return act(async () => {
      await runner!.run("agent.provider.connection.make-default",
        { backendKey: target.backendKey, connectionId: connection.id, providerKey: target.providerKey });
      notice = `Agents that name no connection now use ${connection.name}.`;
      onchanged();
    });
  }

  function reviewRemove(connection: ProviderConnection): Promise<void> {
    return act(async () => {
      const reviewed = connection.kind === "key"
        ? await runner!.review("agent.provider.key.delete", { secretName: connection.secretName })
        : await runner!.review("agent.provider.signout", { accountId: connection.account!.accountId, backendKey: target.backendKey, providerKey: target.providerKey });
      dialog = { kind: "remove", connection, reviewed };
    });
  }

  function remove(): Promise<void> {
    const current = dialog;
    if (current?.kind !== "remove") return Promise.resolve();
    return act(async () => {
      try {
        await runner!.execute(current.reviewed);
        notice = current.connection.kind === "key" ? `${current.connection.name} removed.` : `${current.connection.name} signed out.`;
        onchanged();
      } finally {
        dialog = null;
      }
    });
  }

  function closeDialog(): void {
    if (busy) return;
    if (dialog?.kind === "remove") runner?.discard();
    dialog = null;
  }

  async function test(connectionId: string, guarded = true): Promise<void> {
    const run = async () => {
      testing = connectionId;
      try {
        const outcome = await runner!.run("agent.provider.connection.test",
          { backendKey: target.backendKey, connectionId, modelId: model, providerKey: target.providerKey });
        const name = connections.find(connection => connection.id === connectionId)?.name ?? "The connection";
        result = text(outcome.status) === "succeeded"
          ? { connectionId, ok: true, text: `${name} works · ${model} answered in ${outcome.elapsedMilliseconds ?? "?"} ms` }
          : { connectionId, ok: false, text: `${name} didn't work with ${model}: ${text(outcome.failure) || "the request failed."}` };
      } finally {
        testing = "";
      }
    };
    if (guarded) return act(run);
    try { await run(); } catch (error) { failure = message(error); }
  }

  function choose(connection: ProviderConnection, action: Action): void {
    if (action === "rename") { nameValue = connection.name; failure = ""; dialog = { kind: "rename", connection }; }
    else if (action === "replace") openKey(connection);
    else if (action === "default") void makeDefault(connection);
    else void reviewRemove(connection);
  }

  function actions(connection: ProviderConnection): { id: Action; label: string; danger?: boolean; disabled?: boolean }[] {
    const items: { id: Action; label: string; danger?: boolean; disabled?: boolean }[] = [];
    if (credentials.canManage) items.push({ id: "rename", label: "Rename" });
    if (connection.kind === "key" && connection.managed && credentials.canSave) items.push({ id: "replace", label: "Replace key" });
    if (credentials.canManage && !connection.isDefault) items.push({ id: "default", label: "Make default", disabled: !connection.ready });
    if (connection.managed && (connection.kind === "account" || credentials.canSave))
      items.push({ id: "remove", label: connection.kind === "key" ? "Remove" : "Sign out", danger: true });
    return items;
  }

  function openAccount(): void {
    accountId = connections.some(connection => connection.account?.accountId === "default") ? "" : "default";
    flow = target.signIn?.flows.includes("device") ? "device" : target.signIn?.flows[0] ?? "device";
    failure = "";
    dialog = { kind: "account" };
  }

  function beginSignIn(): Promise<void> {
    const id = accountId;
    return act(async () => {
      const reviewed = await runner!.review("agent.provider.signin.begin",
        { accountId: id, backendKey: target.backendKey, flow, providerKey: target.providerKey });
      const started = await runner!.execute(reviewed);
      const transactionId = text(started.transactionId);
      if (text(started.userCode) && text(started.verificationUri)) {
        const expires = Date.parse(text(started.expiresAtUtc));
        signIn = { step: "device", accountId: id, transactionId, userCode: text(started.userCode), verificationUri: text(started.verificationUri),
          status: "Pending", expiresAt: Number.isNaN(expires) ? null : expires };
        void poll(id, transactionId);
      } else {
        signIn = { step: "browser", accountId: id, transactionId, authorizationUri: text(started.authorizationUri) };
        callbackUrl = "";
      }
    });
  }

  async function poll(id: string, transactionId: string): Promise<void> {
    polling?.abort();
    const controller = new AbortController();
    polling = controller;
    let delay = 5_000;
    while (!controller.signal.aborted) {
      await new Promise(resolve => setTimeout(resolve, delay));
      if (controller.signal.aborted) return;
      if (busy || runner?.busy) { delay = 1_000; continue; }
      busy = true;
      try {
        const polled = await runner!.run("agent.provider.signin.poll", { accountId: id, backendKey: target.backendKey, providerKey: target.providerKey, transactionId });
        const status = text(polled.status);
        if (signIn?.step === "device") signIn = { ...signIn, status };
        if (status === "Authorized") { void finishSignIn(id); return; }
        if (status !== "Pending" && status !== "SlowDown" && status !== "TransientFailure") {
          signIn = null;
          failure = status === "Denied" ? "The sign-in was denied." : status === "Expired" ? "The code expired. Start again." : `The sign-in ended: ${status}.`;
          return;
        }
        const next = Date.parse(text(polled.nextPollAtUtc));
        delay = Number.isNaN(next) ? 5_000 : Math.min(60_000, Math.max(1_000, next - Date.now()));
      } catch (error) {
        failure = message(error);
        delay = 10_000;
      } finally {
        busy = false;
      }
    }
  }

  async function finishSignIn(id: string): Promise<void> {
    signIn = null;
    dialog = null;
    notice = `${id} signed in.`;
    // With no default, a run that names no account fails; the first account signed in becomes the default.
    if (credentials.canManage && runner && !connections.some(connection => connection.isDefault && connection.ready)) {
      try {
        await runner.run("agent.provider.connection.make-default", {
          backendKey: target.backendKey, connectionId: `account:${target.providerKey}/${target.backendKey}/${id}`, providerKey: target.providerKey
        });
        notice = `${id} signed in. Agents that name no account now use it.`;
      } catch {
        notice = `${id} signed in. Make it the default so agents that name no account can use it.`;
      }
    }
    onchanged();
  }

  function cancelSignIn(): Promise<void> {
    const current = signIn;
    polling?.abort();
    polling = null;
    signIn = null;
    if (current?.step !== "device") return Promise.resolve();
    return act(async () => {
      await runner!.run("agent.provider.signin.cancel",
        { accountId: current.accountId, backendKey: target.backendKey, providerKey: target.providerKey, transactionId: current.transactionId });
    });
  }

  function completeBrowser(): Promise<void> {
    const current = signIn;
    if (current?.step !== "browser") return Promise.resolve();
    return act(async () => {
      await runner!.run("agent.provider.signin.complete", { accountId: current.accountId, backendKey: target.backendKey,
        callbackUrl: callbackUrl.trim(), providerKey: target.providerKey, transactionId: current.transactionId });
      await finishSignIn(current.accountId);
    });
  }

  function remaining(expiresAt: number | null): string {
    if (expiresAt === null) return "";
    const seconds = Math.max(0, Math.round((expiresAt - now) / 1000));
    return ` · expires in ${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, "0")}`;
  }

  function kindLabel(): string {
    return target.kind === "apiKey" ? "API key" : target.kind === "oauth" ? "Account sign-in" : target.kind === "externalIdentity" ? "Host identity" : "No sign-in";
  }

  function focus(element: HTMLElement): void { element.focus(); }
</script>

<div class="grid content-start gap-4">
  <div class="flex flex-wrap items-start justify-between gap-3">
    <div class="grid gap-1">
      <h2 class="text-heading font-semibold">{target.title}</h2>
      <p class="font-mono text-meta text-studio-muted">{target.providerKey}{#if target.backendKey} · {target.backendKey}{/if} · {kindLabel()}</p>
    </div>
    <div class="flex flex-wrap gap-2">
      {#if canAddKey}<StudioButton size="small" variant="primary" type="button" disabled={busy} onclick={() => openKey(null)}>Add API key</StudioButton>{/if}
      {#if canSignIn}<StudioButton size="small" variant={canAddKey ? "ghost" : "primary"} type="button" disabled={busy || signIn !== null} onclick={openAccount}>Connect account</StudioButton>{/if}
    </div>
  </div>

  <StudioTabs label={`${target.title} sections`} value={tab} onchange={(value: Tab) => (tab = value)}
    items={[{ id: "connections", label: "Connections" }, { id: "models", label: "Models" }, { id: "settings", label: "Settings" }]} />

  {#if tab === "connections"}
    {#if connections.length === 0}
      {#if target.kind === "anonymous"}
        <StudioEmptyState title="Nothing to connect" description={`${target.title} needs no key or account.`} />
      {:else if target.kind === "externalIdentity"}
        <StudioEmptyState title="Set up on the host" description={`${target.title} signs in with an identity the host registers, such as an Azure credential, and each agent names its endpoint and deployment.${canAddKey ? " You can add an API key here instead." : ""}`} />
      {:else}
        <StudioEmptyState title="No connections" description={target.kind === "apiKey"
          ? `Add an API key for ${target.title}${credentials.canSave ? "" : " in the environment or host configuration; this host doesn't let Studio save keys"}.`
          : target.signIn ? `Connect an account to use ${target.title}.`
          : `This host doesn't offer sign-in for ${target.title}. The host turns it on when it registers the backend's sign-in.`} />
      {/if}
    {:else}
      <ul class="grid divide-y divide-studio-line rounded-studio border border-studio-line" aria-label={`${target.title} connections`}>
        {#each connections as connection (connection.id)}
          <li class="flex flex-wrap items-center justify-between gap-3 px-4 py-3">
            <div class="grid min-w-0 gap-0.5">
              <div class="flex flex-wrap items-center gap-2">
                <span class="studio-truncate text-body font-semibold">{connection.name}</span>
                {#if connection.isDefault}<StudioStatusBadge tone="info">Default</StudioStatusBadge>{/if}
                <StudioStatusBadge tone={connection.ready ? "success" : "warning"}>{connection.ready ? "Ready" : connection.account?.status ?? "Not ready"}</StudioStatusBadge>
                {#if !connection.managed}<StudioStatusBadge>Read-only</StudioStatusBadge>{/if}
              </div>
              <span class="text-meta text-studio-muted">{connection.detail}{#if connection.secretName} · <span class="font-mono">{connection.secretName}</span>{/if}</span>
            </div>
            <div class="flex items-center gap-1">
              {#if runner}
                <StudioButton size="small" variant="ghost" type="button" disabled={busy || !model || !connection.ready}
                  title={model ? `Sends one short request to ${model}` : "Choose a test model in Settings"}
                  onclick={() => test(connection.id)}>{testing === connection.id ? "Testing…" : "Test"}</StudioButton>
                {#if actions(connection).length > 0}
                  <StudioMenu label={`More actions for ${connection.name}`} items={actions(connection)} disabled={busy}
                    onselect={(action: Action) => choose(connection, action)} />
                {/if}
              {/if}
            </div>
          </li>
        {/each}
      </ul>
    {/if}

    {#if signIn?.step === "device"}
      <div class="grid gap-2 rounded-studio border border-studio-line bg-studio-panel-soft p-4" role="status">
        <p class="text-body-sm">Enter this code at <a class="font-semibold underline" href={signIn.verificationUri} target="_blank" rel="noreferrer">{new URL(signIn.verificationUri).host} ↗</a></p>
        <p class="select-all font-mono text-heading tracking-widest">{signIn.userCode}</p>
        <div class="flex flex-wrap items-center gap-2">
          <StudioButton size="small" variant="ghost" type="button" onclick={() => navigator.clipboard?.writeText(signIn?.step === "device" ? signIn.userCode : "")}>Copy code</StudioButton>
          <a class="studio-button studio-button-sm studio-button-primary" href={signIn.verificationUri} target="_blank" rel="noreferrer">Open sign-in page</a>
        </div>
        <div class="flex flex-wrap items-center gap-3">
          <span class="text-meta text-studio-muted">{signIn.status === "SlowDown" ? "Waiting (the provider asked to check less often)" : "Waiting for you to approve"}{remaining(signIn.expiresAt)}</span>
          <StudioButton size="small" variant="ghost" type="button" onclick={() => cancelSignIn()}>Cancel</StudioButton>
        </div>
      </div>
    {:else if signIn?.step === "browser"}
      <form class="grid gap-2 rounded-studio border border-studio-line bg-studio-panel-soft p-4" onsubmit={event => { event.preventDefault(); void completeBrowser(); }}>
        <p class="text-body-sm">
          <a class="font-semibold underline" href={signIn.authorizationUri} target="_blank" rel="noreferrer">Open the {target.providerName} sign-in page ↗</a>.
          After you approve, your browser goes to an address that may not load. Copy that whole address and paste it here.
        </p>
        <div class="flex flex-wrap items-center gap-2">
          <input class="studio-input w-full max-w-lg font-mono" type="url" bind:value={callbackUrl} placeholder="http://localhost:…/callback?code=…" aria-label="Callback address" />
          <StudioButton size="small" variant="primary" type="submit" disabled={busy || !/^https?:\/\//i.test(callbackUrl.trim())}>Finish sign-in</StudioButton>
          <StudioButton size="small" variant="ghost" type="button" onclick={() => cancelSignIn()}>Cancel</StudioButton>
        </div>
      </form>
    {/if}

    {#if result}
      <StudioNotice tone={result.ok ? "success" : "danger"}><p class="studio-text-safe">{result.text}</p></StudioNotice>
    {/if}
  {:else if tab === "models"}
    {#if target.families.includes("Chat")}
      <ProviderModelList providerKey={target.providerKey} displayName={target.providerName} />
    {:else}
      <StudioEmptyState title="No chat models" description={`${target.title} serves ${target.families.join(", ") || "no model families"}.`} />
    {/if}
  {:else}
    <div class="grid max-w-xl gap-4">
      <label class="grid gap-1 text-body-sm font-medium">Test model
        <input class="studio-input font-mono" bind:value={testModel} placeholder={suggestedModel || "Model ID"} spellcheck="false" />
        <span class="text-meta font-normal text-studio-muted">Test sends "Reply with OK." to this model, at most 16 output tokens.{#if suggestedModel && !testModel.trim()} Studio picked the cheapest listed model with tool calls.{/if}</span>
      </label>
      <div class="grid gap-1 text-body-sm">
        <span class="font-medium">Default connection</span>
        <span class="text-studio-muted">{connections.find(connection => connection.isDefault)?.name ?? "None"}. Agents that name no key or account use it; an agent that names one keeps it.</span>
      </div>
      {#if target.declaredSecret}
        <div class="grid gap-1 text-body-sm">
          <span class="font-medium">Secret names</span>
          <span class="text-studio-muted">Reads <span class="font-mono">{target.declaredSecret}</span> by default. Studio saves further keys as <span class="font-mono">{target.declaredSecret}_name</span>, which production hosts can supply from the environment or a vault.</span>
        </div>
      {/if}
      {#if target.documentationUri}<a class="text-body-sm underline" href={target.documentationUri} target="_blank" rel="noreferrer">{target.providerName} documentation ↗</a>{/if}
    </div>
  {/if}

  {#if failure && !dialog}<StudioNotice tone="danger"><p class="studio-text-safe">{failure}</p></StudioNotice>{/if}
  {#if notice}<p class="text-body-sm text-studio-muted" role="status">{notice}</p>{/if}
</div>

<StudioDialog open={dialog?.kind === "key"} {busy} onclose={closeDialog}
  title={dialog?.kind === "key" && dialog.replacing ? `Replace key · ${dialog.replacing.name}` : `Add API key · ${target.title}`}>
  <form id="provider-key-form" class="grid gap-3" onsubmit={event => { event.preventDefault(); void saveKey(); }}>
    <label class="grid gap-1 text-body-sm font-medium">API key
      <input use:focus class="studio-input font-mono" type="password" autocomplete="off" spellcheck="false" bind:value={keyValue} placeholder="Paste the key" />
      <span class="text-meta font-normal text-studio-muted">Studio stores it encrypted on this host.{#if target.documentationUri} <a class="underline" href={target.documentationUri} target="_blank" rel="noreferrer">Where to get one ↗</a>{/if}</span>
    </label>
    <label class="grid gap-1 text-body-sm font-medium">Name
      <input class="studio-input" bind:value={nameValue} maxlength="80" />
    </label>
    {#if busy}<p class="text-meta text-studio-muted" role="status">Saving{model ? " and checking the key with a small request" : ""}…</p>{/if}
    {#if failure}<StudioNotice tone="danger"><p class="studio-text-safe">{failure}</p></StudioNotice>{/if}
  </form>
  {#snippet footer()}
    <StudioButton size="small" variant="ghost" type="button" disabled={busy} onclick={closeDialog}>Cancel</StudioButton>
    <StudioButton size="small" variant="primary" type="submit" form="provider-key-form" disabled={busy || keyValue.trim().length === 0}>Save key</StudioButton>
  {/snippet}
</StudioDialog>

<StudioDialog open={dialog?.kind === "rename"} {busy} onclose={closeDialog} size="small" title="Rename connection"
  description="The name is only for people. Agents keep working: they name the key or account, not this.">
  <form id="provider-rename-form" onsubmit={event => { event.preventDefault(); void rename(); }}>
    <input use:focus class="studio-input w-full" bind:value={nameValue} maxlength="80" aria-label="Name" />
    {#if failure}<StudioNotice tone="danger"><p class="studio-text-safe">{failure}</p></StudioNotice>{/if}
  </form>
  {#snippet footer()}
    <StudioButton size="small" variant="ghost" type="button" disabled={busy} onclick={closeDialog}>Cancel</StudioButton>
    <StudioButton size="small" variant="primary" type="submit" form="provider-rename-form" disabled={busy}>Rename</StudioButton>
  {/snippet}
</StudioDialog>

<StudioDialog open={dialog?.kind === "remove"} {busy} onclose={closeDialog} size="small"
  title={dialog?.kind === "remove" ? (dialog.connection.kind === "key" ? `Remove "${dialog.connection.name}"?` : `Sign out "${dialog.connection.name}"?`) : ""}
  description={dialog?.kind === "remove" ? (dialog.connection.kind === "key"
    ? "Studio deletes this saved key from the host. This can't be undone; you can add the key again later. Agents that name it stop working."
    : "Studio deletes the account's tokens from the host. Agents that name it stop working until it signs in again.") : ""}>
  {#snippet footer()}
    <StudioButton size="small" variant="ghost" type="button" disabled={busy} onclick={closeDialog}>Cancel</StudioButton>
    <StudioButton size="small" variant="danger" type="button" disabled={busy} onclick={() => remove()}>{dialog?.kind === "remove" && dialog.connection.kind === "account" ? "Sign out" : "Remove key"}</StudioButton>
  {/snippet}
</StudioDialog>

<StudioDialog open={dialog?.kind === "account" && signIn === null} {busy} onclose={closeDialog} title={`Connect account · ${target.title}`}
  description={`Agents that name this account act with its access. You approve the sign-in at ${target.providerName}.`}>
  <form id="provider-account-form" class="grid gap-3" onsubmit={event => { event.preventDefault(); void beginSignIn(); }}>
    <label class="grid gap-1 text-body-sm font-medium">Account name
      <input use:focus class="studio-input font-mono" bind:value={accountId} spellcheck="false" aria-invalid={!validAccount || accountTaken} />
      <span class="text-meta font-normal text-studio-muted">{accountTaken ? "An account with this name is already connected." : "Agents pick the account by this name. Letters, digits, dot, dash and underscore."}</span>
    </label>
    {#if (target.signIn?.flows.length ?? 0) > 1}
      <label class="flex items-center gap-2 text-body-sm">
        <input type="checkbox" checked={flow === "browser"} onchange={event => (flow = event.currentTarget.checked ? "browser" : "device")} />
        Sign in with a browser redirect instead of a code
      </label>
    {/if}
    {#if failure}<StudioNotice tone="danger"><p class="studio-text-safe">{failure}</p></StudioNotice>{/if}
  </form>
  {#snippet footer()}
    <StudioButton size="small" variant="ghost" type="button" disabled={busy} onclick={closeDialog}>Cancel</StudioButton>
    <StudioButton size="small" variant="primary" type="submit" form="provider-account-form" disabled={busy || !validAccount || accountTaken}>Continue</StudioButton>
  {/snippet}
</StudioDialog>
