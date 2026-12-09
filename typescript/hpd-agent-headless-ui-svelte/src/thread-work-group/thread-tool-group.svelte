<svelte:options runes={true} />

<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { ThreadWorkGroup, ThreadWorkToolGroupPart } from '@hpd-research/hpd-agent-headless-ui';
  import ToolCall from '../tool-call/tool-call.svelte';
  import { createThreadWorkPartElementProps } from './props.js';
  import type { ThreadWorkGroupToolSnippetProps, ThreadWorkPartElementProps } from './types.js';

  /** A run of tool calls shown as one row ("Used 5 tools · multiply, add, divide") that opens to the calls. */
  let {
    part,
    work,
    props,
    toolPart,
  }: {
    part: ThreadWorkToolGroupPart;
    work: ThreadWorkGroup;
    props: ThreadWorkPartElementProps;
    toolPart?: Snippet<[ThreadWorkGroupToolSnippetProps]>;
  } = $props();

  const uid = $props.id();
  const group = $derived(part.group);
  // Starts as the group asks, opens by itself when a call fails, and otherwise stays as the reader left it.
  let expanded = $state(part.group.openByDefault);
  $effect(() => {
    if (group.status === 'error') expanded = true;
  });
</script>

<section {...props} data-tool-group-status={group.status}>
  <button
    type="button"
    data-hpd-tool-group-trigger
    aria-expanded={expanded}
    aria-controls={`${uid}-calls`}
    onclick={() => (expanded = !expanded)}
  >
    <span data-hpd-tool-group-label>{group.label}</span>
    <span data-hpd-tool-group-summary>{group.summary}</span>
  </button>
  {#if expanded}
    <div id={`${uid}-calls`} data-hpd-tool-group-calls>
      {#each group.tools as tool, index (tool.callId)}
        {@const toolPartValue = { type: 'tool' as const, id: `tool:${tool.callId}`, tool }}
        {@const callProps = createThreadWorkPartElementProps(toolPartValue)}
        {#if toolPart}
          {@render toolPart({ part: toolPartValue, index, props: callProps, work })}
        {:else}
          <ToolCall {tool} {...callProps} />
        {/if}
      {/each}
    </div>
  {/if}
</section>
