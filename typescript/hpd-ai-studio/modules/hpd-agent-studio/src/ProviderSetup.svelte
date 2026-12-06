<script lang="ts">
  import { StudioButton, StudioNotice, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import { onDestroy } from "svelte";
  import { message } from "./format.ts";
  import { sourceLabel, text, type ProviderAccount, type ProviderCommands, type ProviderSetup, type ReviewedCommand } from "./provider-setup.ts";

  interface Props {
    providerKey: string;
    displayName: string;
    setup: ProviderSetup;
    accounts: readonly ProviderAccount[];
    canSave: boolean;
    runner: ProviderCommands | null;
    onchanged: () => void;
  }

  let { providerKey, displayName, setup, accounts, canSave, runner, onchanged }: Props = $props();

  function focus(element: HTMLElement): void { element.focus(); }

  type Confirm = { title: string; detail: string; action: string; danger: boolean; reviewed: ReviewedCommand; then: (result: Record<string, unknown>) => void };
  type SignIn =
    | { step: "form" }
    | { step: "device"; accountId: string; backendKey: string; transactionId: string; userCode: string; verificationUri: string; status: string }
    | { step: "browser"; accountId: string; backendKey: string; transactionId: string; authorizationUri: string };

  let editing = $state("");
  let keyValue = $state("");
  let confirm = $state<Confirm | null>(null);
  let accepted = $state(false);
  let signIn = $state<SignIn | null>(null);
  let accountId = $state("default");
  let backendKey = $state("");
  let flow = $state<"browser" | "device">("device");
  let callbackUrl = $state("");
  let busy = $state(false);
  let failure = $state("");
  let notice = $state("");
  let polling: AbortController | null = null;

  const method = $derived(setup.signIn.find(value => value.backendKey === backendKey) ?? setup.signIn[0]);
  const validAccount = $derived(/^[A-Za-z0-9._-]{1,64}$/.test(accountId));

  onDestroy(() => {
    polling?.abort();
    if (confirm) runner?.discard();
  });

  async function act(work: () => Promise<void>): Promise<void> {
    if (busy || !runner) return;
    busy = true;
    failure = "";
    notice = "";
    try { await work(); } catch (error) { failure = message(error); } finally { busy = false; }
  }

  function reviewKey(name: string): Promise<void> {
    return act(async () => {
      const reviewed = await runner!.review("agent.provider.key.save", { secretName: name, value: keyValue });
      confirm = { title: `Save ${name}`, detail: `Studio stores the key encrypted on this host. Agents using ${displayName} read it from now on, unless an environment variable sets it.`,
        action: "Save key", danger: false, reviewed, then: () => { editing = ""; keyValue = ""; notice = `${name} saved.`; onchanged(); } };
    });
  }

  function reviewRemoveKey(name: string): Promise<void> {
    return act(async () => {
      const reviewed = await runner!.review("agent.provider.key.delete", { secretName: name });
      confirm = { title: `Remove ${name}`, detail: `Agents using ${displayName} fall back to the environment or host configuration, if either has the key.`,
        action: "Remove key", danger: true, reviewed, then: () => { notice = `${name} removed.`; onchanged(); } };
    });
  }

  function reviewSignIn(): Promise<void> {
    const backend = method?.backendKey ?? "";
    const id = accountId;
    const chosen = method?.flows.includes(flow) ? flow : method?.flows[0] ?? "device";
    return act(async () => {
      const reviewed = await runner!.review("agent.provider.signin.begin", { accountId: id, backendKey: backend, flow: chosen, providerKey });
      confirm = { title: `Sign in to ${displayName}`, detail: `Agents that name the account "${id}" will act with its access. You approve the sign-in at ${displayName}.`,
        action: "Start sign-in", danger: false, reviewed, then: result => started(id, backend, result) };
    });
  }

  function reviewSignOut(account: ProviderAccount): Promise<void> {
    const revokes = setup.signIn.find(value => value.backendKey === account.backendKey)?.revokesOnSignOut ?? false;
    return act(async () => {
      const reviewed = await runner!.review("agent.provider.signout", { accountId: account.accountId, backendKey: account.backendKey, providerKey });
      confirm = { title: `Sign out ${account.accountId}`,
        detail: `Studio deletes the account's tokens${revokes ? ` and asks ${displayName} to revoke them` : ""}. Agents that name it stop working until it signs in again.`,
        action: "Sign out", danger: true, reviewed, then: () => { notice = `${account.accountId} signed out.`; onchanged(); } };
    });
  }

  function confirmed(): Promise<void> {
    const pending = confirm;
    if (!pending || !accepted) return Promise.resolve();
    return act(async () => {
      try {
        pending.then(await runner!.execute(pending.reviewed));
      } finally {
        confirm = null;
        accepted = false;
      }
    });
  }

  function discard(): void {
    runner?.discard();
    confirm = null;
    accepted = false;
  }

  function started(id: string, backend: string, result: Record<string, unknown>): void {
    const transactionId = text(result.transactionId);
    if (text(result.userCode) && text(result.verificationUri)) {
      signIn = { step: "device", accountId: id, backendKey: backend, transactionId, userCode: text(result.userCode),
        verificationUri: text(result.verificationUri), status: "Pending" };
      void poll(id, backend, transactionId);
    } else {
      signIn = { step: "browser", accountId: id, backendKey: backend, transactionId, authorizationUri: text(result.authorizationUri) };
      callbackUrl = "";
    }
  }

  async function poll(id: string, backend: string, transactionId: string): Promise<void> {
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
        const result = await runner!.run("agent.provider.signin.poll", { accountId: id, backendKey: backend, providerKey, transactionId });
        const status = text(result.status);
        if (signIn?.step === "device") signIn = { ...signIn, status };
        if (status === "Authorized") { signIn = null; notice = `${id} signed in.`; onchanged(); return; }
        if (status !== "Pending" && status !== "SlowDown" && status !== "TransientFailure") {
          signIn = null;
          failure = status === "Denied" ? "The sign-in was denied." : status === "Expired" ? "The code expired. Start again." : `The sign-in ended: ${status}.`;
          return;
        }
        const next = Date.parse(text(result.nextPollAtUtc));
        delay = Number.isNaN(next) ? 5_000 : Math.min(60_000, Math.max(1_000, next - Date.now()));
      } catch (error) {
        failure = message(error);
        delay = 10_000;
      } finally {
        busy = false;
      }
    }
  }

  function cancelSignIn(): Promise<void> {
    const current = signIn;
    polling?.abort();
    polling = null;
    if (!current || current.step === "form") { signIn = null; return Promise.resolve(); }
    signIn = null;
    if (current.step === "browser") return Promise.resolve();
    return act(async () => {
      await runner!.run("agent.provider.signin.cancel", { accountId: current.accountId, backendKey: current.backendKey, providerKey, transactionId: current.transactionId });
    });
  }

  function completeBrowser(): Promise<void> {
    const current = signIn;
    if (current?.step !== "browser") return Promise.resolve();
    return act(async () => {
      await runner!.run("agent.provider.signin.complete", { accountId: current.accountId, backendKey: current.backendKey,
        callbackUrl: callbackUrl.trim(), providerKey, transactionId: current.transactionId });
      signIn = null;
      notice = `${current.accountId} signed in.`;
      onchanged();
    });
  }

  // A device code works wherever Studio runs; a browser redirect may need its callback address pasted back.
  function preferredFlow(flows: readonly ("browser" | "device")[]): "browser" | "device" {
    return flows.includes("device") ? "device" : flows[0] ?? "device";
  }

  function statusTone(status: string): "success" | "warning" | "danger" | "neutral" {
    return status === "Authorized" ? "success" : status === "Unknown" ? "neutral" : status === "Expired" || status === "Revoked" ? "danger" : "warning";
  }
</script>

<div class="grid gap-3 rounded-studio border border-studio-line p-3">
  {#if setup.secrets.length > 0}
    <div class="grid gap-2">
      <p class="text-meta font-semibold uppercase tracking-wide text-studio-muted">API keys</p>
      {#each setup.secrets as secret (secret.name)}
        <div class="grid gap-2">
          <div class="flex flex-wrap items-center justify-between gap-2">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-mono text-code">{secret.name}</span>
              <StudioStatusBadge tone={secret.source === "missing" ? "warning" : "success"}>{sourceLabel[secret.source]}</StudioStatusBadge>
            </div>
            {#if canSave && runner && editing !== secret.name}
              <div class="flex gap-2">
                <StudioButton size="small" variant="ghost" type="button" disabled={busy || !!confirm}
                  onclick={() => { editing = secret.name; keyValue = ""; }}>{secret.source === "missing" ? "Add key" : "Replace"}</StudioButton>
                {#if secret.source === "saved"}
                  <StudioButton size="small" variant="ghost" type="button" disabled={busy || !!confirm} onclick={() => reviewRemoveKey(secret.name)}>Remove</StudioButton>
                {/if}
              </div>
            {/if}
          </div>
          {#if editing === secret.name}
            <form class="flex flex-wrap items-center gap-2" onsubmit={event => { event.preventDefault(); void reviewKey(secret.name); }}>
              <input use:focus class="studio-input w-full max-w-sm font-mono" type="password" autocomplete="off" spellcheck="false"
                bind:value={keyValue} placeholder="Paste the key" aria-label={`${secret.name} value`} />
              <StudioButton size="small" variant="primary" type="submit" disabled={busy || !!confirm || keyValue.trim().length === 0}>Continue</StudioButton>
              <StudioButton size="small" variant="ghost" type="button" onclick={() => { editing = ""; keyValue = ""; }}>Cancel</StudioButton>
            </form>
          {/if}
        </div>
      {/each}
      {#if !canSave}<p class="text-meta text-studio-muted">This host doesn't let Studio save keys. Set them in the environment or host configuration.</p>{/if}
    </div>
  {/if}

  {#if setup.signIn.length > 0}
    <div class="grid gap-2">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <p class="text-meta font-semibold uppercase tracking-wide text-studio-muted">Accounts</p>
        {#if runner && signIn === null}
          <StudioButton size="small" variant="ghost" type="button" disabled={busy || !!confirm}
            onclick={() => { signIn = { step: "form" }; backendKey = setup.signIn[0]!.backendKey; flow = preferredFlow(setup.signIn[0]!.flows); }}>Add account</StudioButton>
        {/if}
      </div>
      {#if accounts.length === 0 && signIn === null}
        <p class="text-body-sm text-studio-muted">No account signed in.</p>
      {/if}
      {#each accounts as account (`${account.backendKey}\0${account.accountId}`)}
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex flex-wrap items-center gap-2">
            <span class="font-mono text-code">{account.accountId}</span>
            {#if setup.signIn.length > 1}<span class="text-meta text-studio-muted">{account.backendKey}</span>{/if}
            <StudioStatusBadge tone={statusTone(account.status)}>{account.status === "Authorized" ? "Signed in" : account.status}</StudioStatusBadge>
          </div>
          {#if runner}
            <StudioButton size="small" variant="ghost" type="button" disabled={busy || !!confirm} onclick={() => reviewSignOut(account)}>Sign out</StudioButton>
          {/if}
        </div>
      {/each}

      {#if signIn?.step === "form"}
        <form class="grid gap-2" onsubmit={event => { event.preventDefault(); void reviewSignIn(); }}>
          <div class="flex flex-wrap items-end gap-2">
            <label class="grid gap-1 text-meta text-studio-muted">Account name
              <input use:focus class="studio-input w-48 font-mono" bind:value={accountId} spellcheck="false" aria-invalid={!validAccount} />
            </label>
            {#if setup.signIn.length > 1}
              <label class="grid gap-1 text-meta text-studio-muted">Sign in with
                <select class="studio-input" bind:value={backendKey} onchange={() => (flow = preferredFlow(method?.flows ?? []))}>
                  {#each setup.signIn as option (option.backendKey)}<option value={option.backendKey}>{option.backendKey}</option>{/each}
                </select>
              </label>
            {/if}
            {#if method && method.flows.length > 1}
              <label class="grid gap-1 text-meta text-studio-muted">Method
                <select class="studio-input" bind:value={flow}>
                  <option value="device">Code on another device</option>
                  <option value="browser">Browser redirect</option>
                </select>
              </label>
            {/if}
            <StudioButton size="small" variant="primary" type="submit" disabled={busy || !!confirm || !validAccount}>Continue</StudioButton>
            <StudioButton size="small" variant="ghost" type="button" onclick={() => (signIn = null)}>Cancel</StudioButton>
          </div>
          <p class="text-meta text-studio-muted">Agents pick this account by its name. Letters, digits, dot, dash and underscore.</p>
        </form>
      {:else if signIn?.step === "device"}
        <div class="grid gap-2 rounded-studio bg-studio-subtle p-3" role="status">
          <p class="text-body-sm">Open <a class="font-semibold underline" href={signIn.verificationUri} target="_blank" rel="noreferrer">{signIn.verificationUri} ↗</a> and enter this code:</p>
          <p class="font-mono text-heading tracking-widest select-all">{signIn.userCode}</p>
          <div class="flex flex-wrap items-center gap-3">
            <span class="text-meta text-studio-muted">{signIn.status === "SlowDown" ? "Waiting (the provider asked to check less often)…" : "Waiting for you to approve…"}</span>
            <StudioButton size="small" variant="ghost" type="button" onclick={() => cancelSignIn()}>Cancel</StudioButton>
          </div>
        </div>
      {:else if signIn?.step === "browser"}
        <form class="grid gap-2 rounded-studio bg-studio-subtle p-3" onsubmit={event => { event.preventDefault(); void completeBrowser(); }}>
          <p class="text-body-sm">
            <a class="font-semibold underline" href={signIn.authorizationUri} target="_blank" rel="noreferrer">Open the {displayName} sign-in page ↗</a>.
            After you approve, your browser goes to an address that may not load. Copy that whole address and paste it here.
          </p>
          <div class="flex flex-wrap items-center gap-2">
            <input class="studio-input w-full max-w-lg font-mono" type="url" bind:value={callbackUrl} placeholder="http://localhost:…/callback?code=…" aria-label="Callback address" />
            <StudioButton size="small" variant="primary" type="submit" disabled={busy || !/^https?:\/\//i.test(callbackUrl.trim())}>Finish sign-in</StudioButton>
            <StudioButton size="small" variant="ghost" type="button" onclick={() => cancelSignIn()}>Cancel</StudioButton>
          </div>
        </form>
      {/if}
    </div>
  {/if}

  {#if confirm}
    <div class="grid gap-2 rounded-studio border p-3 {confirm.danger ? 'border-studio-danger/40' : 'border-studio-line'}" role="group" aria-label={confirm.title}>
      <p class="text-body font-semibold">{confirm.title}</p>
      <p class="max-w-prose text-body-sm text-studio-muted">{confirm.detail}</p>
      <label class="flex items-center gap-2 text-body-sm">
        <input type="checkbox" bind:checked={accepted} disabled={busy} /> I understand
      </label>
      <div class="flex gap-2">
        <StudioButton size="small" variant={confirm.danger ? "danger" : "primary"} type="button" disabled={busy || !accepted} onclick={() => confirmed()}>{confirm.action}</StudioButton>
        <StudioButton size="small" variant="ghost" type="button" disabled={busy} onclick={discard}>Cancel</StudioButton>
      </div>
    </div>
  {/if}

  {#if failure}<StudioNotice tone="danger"><p class="studio-text-safe">{failure}</p></StudioNotice>{/if}
  {#if notice}<p class="text-body-sm text-studio-muted" role="status">{notice}</p>{/if}
</div>
