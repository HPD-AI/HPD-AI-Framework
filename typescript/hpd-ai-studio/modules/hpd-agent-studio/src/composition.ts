import type {
  AgentCapabilitiesDto, AgentDefinitionDto, CapabilityFunctionDto, MiddlewareReference, ToolHarnessCapabilitiesDto,
  ToolHarnessReference,
} from "@hpd-research/hpd-agent-client";

/** A harness or middleware reference names its component directly or in an object with settings. */
export function referenceName(reference: ToolHarnessReference | MiddlewareReference | null | undefined): string {
  if (!reference) return "";
  return typeof reference === "string" ? reference : reference.name ?? "";
}

/** The functions a harness reference selects, when it narrows the harness. */
export function referenceFunctions(reference: ToolHarnessReference | null | undefined): readonly string[] {
  return reference && typeof reference !== "string" ? reference.functions ?? [] : [];
}

/** The agents whose definition references the harness by its activation identity. */
export function usedBy(agents: readonly AgentDefinitionDto[], harnessId: string): AgentDefinitionDto[] {
  return agents.filter(agent => (agent.config.toolHarnesses ?? []).some(reference => referenceName(reference) === harnessId));
}

/** The harness as one agent was built with it, when the agent attached it. */
export function builtHarness(capabilities: AgentCapabilitiesDto | null, harnessId: string): ToolHarnessCapabilitiesDto | null {
  return capabilities?.harnesses.find(harness => harness.id === harnessId) ?? null;
}

/** The function a built harness exposes under its declared name. */
export function builtFunction(harness: ToolHarnessCapabilitiesDto | null, name: string): CapabilityFunctionDto | null {
  return harness?.functions.find(item => item.name === name) ?? null;
}
