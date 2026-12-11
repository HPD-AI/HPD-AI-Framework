using System.Runtime.CompilerServices;

// Make internals visible to the FFI layer
[assembly: InternalsVisibleTo("HPD-Agent.FFI")]

// Make internals visible to the TUI layer
[assembly: InternalsVisibleTo("HPD-Agent.TUI.Legacy")]

// Make internals visible to the MCP layer (needed for AddParentToolMetadata in flat mode)
[assembly: InternalsVisibleTo("HPD-Agent.MCP")]
[assembly: InternalsVisibleTo("HPD-Agent.MCP.Tasks")]

// Make internals visible to the OpenAPI layer (needed for IOpenApiLoader, OpenApiSourceRegistration, OpenApiLoadResult)
[assembly: InternalsVisibleTo("HPD-Agent.OpenApi")]

// Make internals visible to the Evaluations layer (judge Chat resolution, run-config snapshots)
[assembly: InternalsVisibleTo("HPD-Agent.Evaluations")]

// Make internals visible to the Workflows layer (whether a run entry assigned its security, even to auto-approve)
[assembly: InternalsVisibleTo("HPD-Agent.Workflows")]

// Make internals visible to the OpenAPI test project (needed for AgentContext helpers)
[assembly: InternalsVisibleTo("HPD-Agent.OpenApi.Tests")]

// Make internals visible to the main test project (needed for Skill internals, session construction, and state assertions)
[assembly: InternalsVisibleTo("HPD-Agent.Tests")]
[assembly: InternalsVisibleTo("HPD-Agent.EventComposition.AotSmoke")]

