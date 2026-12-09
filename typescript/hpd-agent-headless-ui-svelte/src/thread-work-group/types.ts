import type { Snippet } from 'svelte';
import type { SvelteHTMLElements } from 'svelte/elements';
import type {
  ThreadWorkGroup,
  ThreadWorkPart,
  ThreadWorkStatus,
  ThreadWorkToolPart,
  ToolGroupOptions,
} from '@hpd-research/hpd-agent-headless-ui';

type DetailsProps = Omit<SvelteHTMLElements['details'], 'children'>;
type DivProps = Omit<SvelteHTMLElements['div'], 'children'>;
type SectionProps = Omit<SvelteHTMLElements['section'], 'children'>;

export interface ThreadWorkGroupElementProps extends DetailsProps {
  'data-hpd-thread-work-group': '';
  'data-work-id': string;
  'data-work-status': ThreadWorkStatus;
  'data-open-by-default'?: '';
}

export interface ThreadWorkPartElementProps extends SectionProps {
  'data-hpd-thread-work-part': '';
  'data-work-part-type': ThreadWorkPart['type'];
  'data-tool-id'?: string;
  'data-tool-status'?: string;
  'data-tool-group-id'?: string;
}

export interface ThreadWorkPartsElementProps extends DivProps {
  'data-hpd-thread-work-parts': '';
  'data-empty'?: '';
}

export interface ThreadWorkPartsState {
  empty: boolean;
  parts: ThreadWorkPart[];
  status: ThreadWorkStatus;
  work: ThreadWorkGroup;
}

export interface ThreadWorkGroupSnippetProps {
  work: ThreadWorkGroup;
  parts: ThreadWorkPart[];
  status: ThreadWorkStatus;
}

export interface ThreadWorkGroupPartSnippetProps {
  part: ThreadWorkPart;
  index: number;
  props: ThreadWorkPartElementProps;
  work: ThreadWorkGroup;
}

export interface ThreadWorkGroupToolSnippetProps
  extends Omit<ThreadWorkGroupPartSnippetProps, 'part'> {
  part: ThreadWorkToolPart;
}

export interface ThreadWorkGroupChildProps extends ThreadWorkGroupSnippetProps {
  props: ThreadWorkGroupElementProps;
}

export interface ThreadWorkGroupProps extends DetailsProps {
  child?: Snippet<[ThreadWorkGroupChildProps]>;
  children?: Snippet<[ThreadWorkGroupSnippetProps]>;
  /** See {@link ThreadWorkPartsProps.groupTools}. */
  groupTools?: boolean | ToolGroupOptions;
  showFinalDraft?: boolean;
  toolPart?: Snippet<[ThreadWorkGroupToolSnippetProps]>;
  workPart?: Snippet<[ThreadWorkGroupPartSnippetProps]>;
  work: ThreadWorkGroup;
}

export interface ThreadWorkPartsProps extends DivProps {
  children?: Snippet<[ThreadWorkGroupSnippetProps]>;
  /**
   * Folds each run of consecutive tool calls into one `tool-group` part. Default `true` (runs of two or more);
   * `false` shows every call on its own. A `toolPart` snippet still renders each call inside an open group.
   */
  groupTools?: boolean | ToolGroupOptions;
  showFinalDraft?: boolean;
  toolPart?: Snippet<[ThreadWorkGroupToolSnippetProps]>;
  workPart?: Snippet<[ThreadWorkGroupPartSnippetProps]>;
  work: ThreadWorkGroup;
}
