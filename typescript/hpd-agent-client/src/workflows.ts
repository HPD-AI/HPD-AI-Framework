import { HpdApiError, HpdTransport, type ClientOptions, type RequestOptions } from './runtime.js';

export type WorkflowDefinitionSource = 'Code' | 'Stored';

export type WorkflowRunState = 'Running' | 'Unfinished' | 'Succeeded' | 'Failed' | 'Cancelled';

/** A graph in the form a workflow file is written in. */
export type WorkflowConfig = Record<string, unknown>;

export interface WorkflowDefinition {
  id: string;
  source: WorkflowDefinitionSource;
  revision: string;
  isEditable: boolean;
  config: WorkflowConfig;
  description?: string;
  createdAt?: string;
  updatedAt?: string;
  metadata?: Record<string, string>;
}

export interface WorkflowChange {
  config: WorkflowConfig;
  /** When given, the update applies only if the stored workflow still has this revision. */
  expectedRevision?: string;
  description?: string;
  metadata?: Record<string, string>;
}

export interface StartWorkflowRun {
  input: string;
  sessionId?: string;
  queued?: boolean;
  /** An ISO 8601 time. A run with one is queued. */
  dueAt?: string;
  /** A run with one is queued, and the same key gives the same run. */
  idempotencyKey?: string;
  runConfigs?: WorkflowRunConfigEntry[];
}

/** Settings for all of a run's nodes, or for one. `run` is an ordinary agent run config. */
export interface WorkflowRunConfigEntry {
  node?: string;
  workflow?: string;
  run?: Record<string, unknown>;
  subAgents?: Record<string, unknown>[];
  clientInheritance?: Record<string, string>;
}

/**
 * Watch and answer the run through the routes of its root thread. The root thread carries the run's own events and node
 * approvals. The node agents run on threads beneath it, so their tool permission prompts reach a client only if it
 * observes the root with `hierarchy: 'threadAndDescendants'` (the default, `'exactThread'`, does not show them).
 */
export interface AcceptedWorkflowRun {
  runId: string;
  sessionId: string;
  rootThreadId: string;
}

export interface WorkflowRun {
  runId: string;
  workflowId: string;
  sessionId: string;
  rootThreadId: string;
  state: WorkflowRunState;
  output?: string;
  error?: string;
}

export interface WorkflowClientOptions extends ClientOptions {
  baseUrl: string;
}

const segment = encodeURIComponent;

/** The workflow routes of a hosted runtime, as `MapHPDWorkflowApi` maps them. */
export class WorkflowClient {
  private readonly transport: HpdTransport;

  constructor({ baseUrl, ...options }: WorkflowClientOptions) {
    this.transport = new HpdTransport(baseUrl, options);
  }

  list(options: RequestOptions = {}): Promise<WorkflowDefinition[]> {
    return this.send('GET', '/workflows', undefined, options);
  }

  /** Null when the runtime does not know the workflow. */
  get(workflowId: string, options: RequestOptions = {}): Promise<WorkflowDefinition | null> {
    return this.orNull(this.send('GET', `/workflows/${segment(workflowId)}`, undefined, options));
  }

  create(
    id: string,
    config: WorkflowConfig,
    details: { description?: string; metadata?: Record<string, string> } = {},
    options: RequestOptions = {},
  ): Promise<WorkflowDefinition> {
    return this.send('POST', '/workflows', { id, config, ...details }, options);
  }

  update(workflowId: string, change: WorkflowChange, options: RequestOptions = {}): Promise<WorkflowDefinition> {
    return this.send('PATCH', `/workflows/${segment(workflowId)}`, change, options);
  }

  delete(workflowId: string, options: RequestOptions = {}): Promise<void> {
    return this.send('DELETE', `/workflows/${segment(workflowId)}`, undefined, options);
  }

  start(
    workflowId: string,
    { idempotencyKey, ...run }: StartWorkflowRun,
    options: RequestOptions = {},
  ): Promise<AcceptedWorkflowRun> {
    const headers = idempotencyKey
      ? { ...options.headers, 'Idempotency-Key': idempotencyKey }
      : options.headers;
    // Repeating a start is safe only when the server can recognise it.
    return this.send(
      'POST', `/workflows/${segment(workflowId)}/runs`, run, { ...options, headers }, Boolean(idempotencyKey));
  }

  runs(sessionId: string, options: RequestOptions = {}): Promise<WorkflowRun[]> {
    return this.send('GET', `/sessions/${segment(sessionId)}/workflow-runs`, undefined, options);
  }

  run(sessionId: string, runId: string, options: RequestOptions = {}): Promise<WorkflowRun | null> {
    return this.orNull(this.send(
      'GET', `/sessions/${segment(sessionId)}/workflow-runs/${segment(runId)}`, undefined, options));
  }

  resume(runId: string, options: RequestOptions = {}): Promise<AcceptedWorkflowRun> {
    return this.send('POST', `/workflow-runs/${segment(runId)}/resume`, undefined, options);
  }

  cancel(runId: string, options: RequestOptions = {}): Promise<void> {
    return this.send('POST', `/workflow-runs/${segment(runId)}/cancel`, undefined, options);
  }

  private send<T>(
    method: string,
    path: string,
    body: unknown,
    options: RequestOptions,
    replaySafe = false,
  ): Promise<T> {
    return this.transport.requestJson<T>(method, path, new URLSearchParams(), body, replaySafe, options);
  }

  private async orNull<T>(request: Promise<T>): Promise<T | null> {
    try {
      return await request;
    } catch (error) {
      if (error instanceof HpdApiError && error.status === 404) return null;
      throw error;
    }
  }
}
