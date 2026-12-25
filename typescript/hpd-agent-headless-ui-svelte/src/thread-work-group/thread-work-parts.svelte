<svelte:options runes={true} />

<script lang="ts">
  import MarkdownText from '../markdown-text/markdown-text.svelte';
  import Reasoning from '../reasoning/reasoning.svelte';
  import { groupToolParts } from '@hpd-research/hpd-agent-headless-ui';
  import ToolCall from '../tool-call/tool-call.svelte';
  import ThreadToolGroup from './thread-tool-group.svelte';
  import {
    createThreadWorkPartElementProps,
    createThreadWorkPartsElementProps,
    createThreadWorkPartsState,
    getVisibleThreadWorkParts,
  } from './props.js';
  import type { ThreadWorkPartsProps } from './types.js';

  let {
    work,
    children,
    showFinalDraft = false,
    groupTools = true,
    toolPart,
    workPart,
    ...restProps
  }: ThreadWorkPartsProps = $props();

  const visible = $derived(getVisibleThreadWorkParts(work, showFinalDraft));
  const parts = $derived(groupTools === false
    ? visible
    : groupToolParts(visible, groupTools === true ? {} : groupTools));
  const state = $derived(createThreadWorkPartsState(work, parts));
  const elementProps = $derived(createThreadWorkPartsElementProps(parts, restProps));
</script>

{#if children}
  {@render children(state)}
{:else}
  <div {...elementProps}>
    {#each parts as part, index (part.id)}
      {@const partProps = createThreadWorkPartElementProps(part)}
      {#if workPart}
        {@render workPart({ part, index, props: partProps, work })}
      {:else if part.type === 'tool' && toolPart}
        {@render toolPart({ part, index, props: partProps, work })}
      {:else if part.type === 'reasoning'}
        <Reasoning
          text={part.text}
          status={part.status}
          {...partProps}
        />
      {:else if part.type === 'assistant-draft'}
        <!-- The reply as it streams: rendered the way it will be once it becomes the turn's message. -->
        <MarkdownText
          {...partProps}
          message={part.message}
          streaming={part.message.streaming}
          features={{ katex: true, mermaid: true }}
        />
      {:else if part.type === 'tool'}
        <ToolCall tool={part.tool} {...partProps} />
      {:else if part.type === 'tool-group'}
        <ThreadToolGroup {part} {work} props={partProps} {toolPart} />
      {:else if part.type === 'warning'}
        <section {...partProps}>
          <strong>Warning</strong>
          <p>{part.message}</p>
        </section>
      {:else if part.type === 'extension'}
        <!-- Only the app knows how an extension's row looks: it draws it with `workPart`. -->
        <section {...partProps}></section>
      {:else}
        <section {...partProps}>
          <strong>{part.label}</strong>
        </section>
      {/if}
    {/each}
  </div>
{/if}
