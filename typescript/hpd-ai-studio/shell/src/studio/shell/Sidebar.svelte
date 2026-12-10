<script lang="ts">
  import { getAppearance, setAppearance, type Appearance } from '../appearance.ts';
  import type { StudioArea, StudioBootstrapSnapshot } from '@hpd-research/hpd-studio-core';
  import type { StudioShellRuntime, StudioShellState } from '../shell-runtime.ts';
  let { runtime, state }: { runtime: StudioShellRuntime; state: StudioShellState } = $props();

  const moduleLabels: Readonly<Record<string, string>> = Object.freeze({
    agents: 'Agent',
    auth: 'Auth',
    base: 'Base',
    gateway: 'Gateway',
    graph: 'Graph',
    ml: 'ML',
    rag: 'RAG'
  });
  const areaOrder: readonly StudioArea[] = ['overview', 'data', 'operations', 'automations', 'subjects', 'search', 'security', 'infrastructure', 'diagnostics'];
  let activeModuleId = $derived(state.route?.route.page.moduleId ?? '');
  let pages = $derived(state.bootstrap?.pages ?? []);
  let modules = $derived((state.bootstrap?.modules ?? []).flatMap(module => {
    const candidates = pages.filter(page => page.moduleId === module.moduleId && stablePath(page));
    const page = candidates.find(item => item.pageId === `${module.moduleId}.overview`) ??
      candidates.find(item => item.pageId.endsWith('.overview')) ??
      candidates.find(item => item.pageId.endsWith('.catalog')) ??
      candidates[0];
    if (!page) return [];
    return [{
      moduleId: module.moduleId,
      path: stablePath(page)!,
      label: moduleLabels[module.moduleId] ?? titleCase(module.moduleId)
    }];
  }));
  let activeHome = $derived(
    modules.find(item => item.moduleId === activeModuleId)?.path ??
    modules.find(item => item.moduleId === 'agents')?.path ??
    '/'
  );
  let baseLandings = $derived(areaOrder.flatMap(area => {
    const page = pages.find(item => item.moduleId === 'base' && item.area === area && item.navigationRole === 'areaLanding');
    const path = page ? stablePath(page) : null;
    return path ? [{ label: titleCase(area), path, area }] : [];
  }));
  // Each section also stays current on the pages under it.
  let agentSections = $derived([
    { label: 'Agents', pageId: 'agent.catalog', under: ['agent.workspace', 'agent.creation'] },
    { label: 'Sessions', pageId: 'session.catalog', under: ['session.detail', 'thread.detail', 'execution.detail'] },
    { label: 'Harnesses', pageId: 'harness.catalog', under: ['harness.detail', 'aiFunction.detail'] },
    { label: 'Providers', pageId: 'provider.catalog', under: [] },
    { label: 'Observability', pageId: 'observability.overview', under: ['observability.metrics', 'observability.events', 'trace.catalog', 'trace.detail'] }
  ].flatMap(section => {
    const page = pages.find(item => item.moduleId === 'agents' && item.pageId === section.pageId);
    const path = page ? stablePath(page) : null;
    return path ? [{ ...section, path }] : [];
  }));
  let activeSections = $derived(activeModuleId === 'agents'
    ? agentSections
    : activeModuleId === 'base'
      ? baseLandings
      : moduleSections(activeModuleId));
  let activePageId = $derived(state.route?.route.page.pageId ?? '');

  function stablePath(page: StudioBootstrapSnapshot['pages'][number]): string | null {
    if (page.route.segments.some(segment => segment.kind !== 'literal') ||
        page.route.query.some(member => member.required)) return null;
    return `/${page.route.segments.flatMap(segment => segment.kind === 'literal' ? [segment.value] : []).join('/')}`;
  }

  function moduleSections(moduleId: string): { label: string; path: string; area?: StudioArea }[] {
    const seen = new Set<string>();
    return pages.flatMap(page => {
      if (page.moduleId !== moduleId || page.route.segments[0]?.kind !== 'literal') return [];
      const head = page.route.segments[0].value;
      const path = stablePath(page);
      if (!path || seen.has(head)) return [];
      seen.add(head);
      return [{ label: titleCase(head), path, area: page.area }];
    });
  }

  function titleCase(value: string): string {
    return value.length === 0 ? value : value.charAt(0).toUpperCase() + value.slice(1).replaceAll('-', ' ');
  }
</script>

{#snippet mark(size: number)}
  <svg class="shrink-0" width={size} height={size} viewBox="0 0 28 28" aria-hidden="true">
    <rect x="1" y="6" width="8" height="10" rx="2.5" fill="var(--studio-mark-ink)" />
    <rect x="1" y="18" width="8" height="9" rx="2.5" fill="var(--studio-mark-ink)" />
    <rect x="19" y="1" width="8" height="12" rx="2.5" fill="var(--studio-mark-ink)" />
    <rect x="19" y="15" width="8" height="12" rx="2.5" fill="var(--studio-mark-ink)" />
    <rect x="10" y="12.5" width="8" height="7" rx="2.2" fill="var(--studio-module-mark)" />
  </svg>
{/snippet}

<aside class="studio-task-navigation bg-studio-nav text-studio-nav-ink">
  <button class="flex items-center gap-2.5 px-2 text-left text-inherit" type="button" onclick={() => runtime.navigate(activeHome)}>
    <span class="flex [--studio-module-mark:var(--studio-brand)]">{@render mark(20)}</span>
    <strong class="studio-truncate text-sm font-semibold tracking-tight">HPD AI Studio</strong>
  </button>
  <nav class="grid gap-0.5" aria-label="Frameworks">
    <span class="studio-label-on-nav px-2 pb-1.5">Frameworks</span>
    {#each modules as item (item.moduleId)}
      {@const current = item.moduleId === activeModuleId}
      <div data-module-id={item.moduleId}>
        <button class={['studio-nav-item w-full gap-2.5 text-left', current && 'bg-studio-nav-active font-semibold text-studio-nav-ink']}
          type="button" aria-expanded={current} onclick={() => runtime.navigate(item.path)}>
          {@render mark(16)}<span class="studio-truncate">{item.label}</span>
        </button>
        {#if current && activeSections.length > 0}
          <div class="ml-[1.375rem] mt-0.5 mb-2 grid border-l border-studio-nav-line pl-1.5" aria-label={`${item.label} pages`} role="group">
            {#each activeSections as section (section.path)}
              <button class="studio-nav-item text-left" type="button" onclick={() => runtime.navigate(section.path)}
                aria-current={activePageId === ('pageId' in section ? section.pageId : '') ||
                  ('under' in section && section.under.includes(activePageId)) ||
                  state.route?.route.page.area === ('area' in section ? section.area : '') ? 'page' : undefined}>{section.label}</button>
            {/each}
          </div>
        {/if}
      </div>
    {/each}
  </nav>
  {#if state.quarantinedModuleIds.length > 0}
    <p class="studio-text-safe px-2 text-xs text-studio-nav-muted" role="status">{state.quarantinedModuleIds.length} optional module unavailable</p>
  {/if}
  <div class="mt-auto grid gap-2">
    <label class="flex items-center justify-between gap-2 px-2 text-xs text-studio-nav-muted">
      <span>Appearance</span>
      <select class="rounded-studio-sm bg-studio-nav px-1.5 py-1 text-xs text-studio-nav-ink" value={getAppearance()}
        onchange={event => setAppearance(event.currentTarget.value as Appearance)}>
        <option value="system">System</option>
        <option value="light">Light</option>
        <option value="dark">Dark</option>
      </select>
    </label>
  <div class="studio-nav-divider flex items-center gap-2 px-2 pt-3 text-xs text-studio-nav-muted" aria-label="Session">
    <span class="studio-truncate">{state.bootstrap?.mode === 'inspect' ? 'Inspect mode' : 'Operate mode'}</span>
    <button class="ml-auto rounded-studio-sm px-1.5 py-1 hover:bg-studio-nav-raised hover:text-studio-nav-ink" type="button"
      onclick={() => runtime.authentication.beginSignOut()}>Sign out</button>
  </div>
  </div>
</aside>
