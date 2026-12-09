<script lang="ts">
  import { onMount, tick } from 'svelte';
  import { studioModuleDescriptor as baseStudioModule } from '@hpd-research/hpd-base-studio';
  import { StudioButton } from '@hpd-research/hpd-studio-design';
  import type { StudioPageProps } from '@hpd-research/hpd-studio-core';
  import type { StudioShellRuntime, StudioShellState } from './studio/shell-runtime.ts';
  import Sidebar from './studio/shell/Sidebar.svelte';
  import StudioMountedPage from './studio/shell/StudioMountedPage.svelte';
  import StudioUnavailable from './studio/shell/StudioUnavailable.svelte';

  let { runtime }: { runtime: StudioShellRuntime } = $props();
  let revision = $state(0);
  let shellState = $derived.by<StudioShellState>(() => { revision; return runtime.current; });
  let focusedPageId = '';
  let currentRoute = $derived(shellState.route);
  let currentPage = $derived(currentRoute?.route.page);
  let currentModuleId = $derived(currentPage?.moduleId ?? '');
  let documentTitle = $derived((({
    agents: 'HPD Agent Studio',
    base: 'HPD Base Studio',
    graph: 'HPD Graph Studio',
    gateway: 'HPD Gateway Studio'
  } as Readonly<Record<string, string>>)[currentModuleId] ?? 'HPD Studio'));
  // Studio renews its authority every half minute by building the route's runtime again, whose resource stays null
  // until it is read again. Pages keep the resource they had for the same route meanwhile: a page that renders only
  // with a resource would otherwise unmount and lose what the user typed.
  let kept: { route: string; resource: StudioPageProps['resource'] } | null = null;
  function routeResource(): StudioPageProps['resource'] {
    if (!currentRoute) return null;
    const route = `${currentRoute.route.page.moduleId}:${currentRoute.route.page.pageId}:${JSON.stringify(currentRoute.route.match.parameters)}`;
    const resource = currentRoute.runtime.resource;
    if (resource) { kept = { route, resource }; return resource; }
    return kept?.route === route ? kept.resource : null;
  }
  let pageProps = $derived.by((): StudioPageProps | null => currentRoute ? Object.freeze({
    page: currentRoute.route.page,
    route: currentRoute.route.match, resource: routeResource(),
    observation: currentRoute.runtime.snapshot(), navigation: currentRoute.runtime.navigation, commands: currentRoute.runtime.commands
  }) : null);
  let observationState = $derived((pageProps?.observation as { state?: string } | undefined)?.state ?? '');
  let observationCode = $derived((pageProps?.observation as { code?: string } | undefined)?.code ?? '');

  onMount(() => {
    const unsubscribe = runtime.subscribe(value => {
      document.documentElement.dataset.studioModule = value.route?.route.page.moduleId ?? value.kind;
      revision++;
      document.documentElement.dataset.studioAssigned = value.route?.route.page.moduleId ?? value.kind;
      void tick();
    });
    return () => { unsubscribe(); void runtime.dispose(); };
  });
  // Below the sidebar breakpoint the navigation is a drawer.
  let navigationOpen = $state(false);
  let workspaceLabel = $derived(documentTitle.replace(/^HPD /, ''));
  $effect(() => { const pageId = shellState.route?.route.page.pageId ?? ''; if (!pageId || pageId === focusedPageId) return;
    focusedPageId = pageId; navigationOpen = false; queueMicrotask(() => document.getElementById('studio-main')?.focus()); });
  $effect(() => { document.title = documentTitle; });
</script>

<div class="studio-shell-layout bg-studio-bg text-studio-ink" data-navigation={shellState.kind === 'ready' ? 'present' : 'absent'}>
  <a class="studio-skip-link" href="#studio-main">Skip to workspace</a>
  {#if shellState.kind === 'ready'}
    <header class="studio-shell-topbar">
      <button class="studio-button studio-button-ghost studio-button-sm" type="button" aria-controls="shell-navigation"
        aria-expanded={navigationOpen} onclick={() => (navigationOpen = true)}>
        <span aria-hidden="true">☰</span><span class="sr-only">Open navigation</span>
      </button>
      <span class="studio-truncate text-body font-semibold">{workspaceLabel}</span>
    </header>
    {#if navigationOpen}
      <button class="studio-shell-backdrop" type="button" aria-label="Close navigation" onclick={() => (navigationOpen = false)}></button>
    {/if}
    <div id="shell-navigation" class="studio-shell-navigation" data-open={navigationOpen}
      onkeydown={event => { if (event.key === 'Escape') navigationOpen = false; }} role="presentation">
      <Sidebar {runtime} state={shellState} />
    </div>
  {/if}
  <section id="studio-main" tabindex="-1" class="studio-shell-main"
    data-module-id={currentModuleId}
    data-page-id={currentPage?.pageId ?? ''}
    data-resource-kind={pageProps?.resource?.kind ?? ''}
    data-observation-state={observationState}
    data-observation-code={observationCode}>
    {#if shellState.kind === 'authenticationRequired'}
      <main class="grid min-h-screen place-items-center p-6">
        <section class="studio-panel grid max-w-lg gap-4 p-8" aria-labelledby="sign-in-title">
          <p class="studio-label">HPD Studio</p><h1 id="sign-in-title" class="text-2xl font-extrabold">Sign in to continue</h1>
          <p class="text-sm text-studio-muted">Authentication is managed by this application. Studio never receives or stores your credential.</p>
          <StudioButton variant="primary" type="button"
            onclick={() => runtime.authentication.beginSignIn(location.pathname + location.search)}>Sign in</StudioButton>
        </section>
      </main>
    {:else if shellState.kind === 'loading'}
      <main class="grid min-h-screen place-items-center p-6" aria-live="polite"><p>Loading authorized Studio workspace…</p></main>
    {:else if shellState.kind === 'failed'}
      <main class="grid min-h-screen place-items-center p-6"><StudioUnavailable /><p class="studio-text-safe text-xs">{shellState.failure}</p></main>
    {:else if pageProps && currentModuleId === 'base'}
      {@const BasePage = baseStudioModule.pageComponents[currentPage!.pageId]!.component}
      {#key `${currentModuleId}:${currentPage?.pageId}`}
        <BasePage {...pageProps} />
      {/key}
    {:else if pageProps && currentRoute?.mounter}
      {#key `${currentModuleId}:${currentPage?.pageId}`}
        <StudioMountedPage mounter={currentRoute.mounter} props={pageProps} />
      {/key}
    {:else if pageProps && currentRoute?.component}
      {@const ModulePage = currentRoute.component}
      {#key `${currentModuleId}:${currentPage?.pageId}`}
        <ModulePage {...pageProps} />
      {/key}
    {:else}
      <StudioUnavailable />
    {/if}
  </section>
</div>

<style>
  /* Narrow: one column, a top bar, and the sidebar as a drawer. */
  .studio-shell-layout {
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    grid-template-rows: auto minmax(0, 1fr);
    min-block-size: 100dvh;
  }

  .studio-shell-layout[data-navigation="absent"] { grid-template-rows: minmax(0, 1fr); }

  .studio-shell-topbar {
    position: sticky;
    z-index: 30;
    inset-block-start: 0;
    display: flex;
    align-items: center;
    gap: 0.5rem;
    border-block-end: 1px solid var(--color-studio-nav-line);
    background: var(--color-studio-nav);
    padding: 0.5rem 0.75rem;
  }

  .studio-shell-navigation {
    position: fixed;
    z-index: 50;
    inset-block: 0;
    inset-inline-start: 0;
    display: flex;
    inline-size: min(17rem, 86vw);
    border-inline-end: 1px solid var(--color-studio-nav-line);
    background: var(--color-studio-nav);
    transform: translateX(-100%);
    visibility: hidden;
    transition: transform var(--duration-studio-standard) ease, visibility var(--duration-studio-standard);
  }

  .studio-shell-navigation[data-open="true"] {
    transform: none;
    visibility: visible;
    box-shadow: 0 1rem 3rem color-mix(in oklch, var(--studio-text) 18%, transparent);
  }

  .studio-shell-navigation > :global(*) { flex: 1; }

  .studio-shell-backdrop {
    position: fixed;
    z-index: 40;
    inset: 0;
    border: 0;
    background: color-mix(in oklch, var(--studio-text) 28%, transparent);
  }

  /* The work surface: pages sit on it, and query its width rather than the window's. */
  .studio-shell-main {
    display: grid;
    min-inline-size: 0;
    align-content: start;
    background: var(--color-studio-panel);
    container-type: inline-size;
  }

  /* Wide: the sidebar is always there, beside the work surface. */
  @media (min-width: 48rem) {
    .studio-shell-layout,
    .studio-shell-layout[data-navigation="absent"] {
      grid-template-columns: clamp(12.5rem, 22vw, var(--spacing-studio-sidebar)) minmax(0, 1fr);
      grid-template-rows: minmax(0, 1fr);
    }

    .studio-shell-layout[data-navigation="absent"] { grid-template-columns: minmax(0, 1fr); }

    .studio-shell-topbar,
    .studio-shell-backdrop { display: none; }

    .studio-shell-navigation {
      position: sticky;
      inset-block-start: 0;
      align-self: start;
      block-size: 100dvh;
      inline-size: auto;
      transform: none;
      visibility: visible;
      box-shadow: none;
      transition: none;
    }

    .studio-shell-main { min-block-size: 100dvh; }
  }
</style>
