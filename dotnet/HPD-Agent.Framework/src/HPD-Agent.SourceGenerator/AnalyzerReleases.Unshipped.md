### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HPDENV002 | HPD.Agent.Environment | Warning | A harness does not say that it uses the environment
HPDAI010 | HPD.Agent.SourceGenerator.AIContracts | Error | Key-discriminated AI contract union validation
HPDAI011 | HPD.Agent.SourceGenerator.AIContracts | Error | Opaque JSON value member validation
HPDAI012 | HPD.Agent.SourceGenerator.AIContracts | Error | Recursive AI contract depth-limit validation
HPDAI013 | HPD.Agent.SourceGenerator.AIContracts | Info | AI function output contract availability
HPDCFG010 | HPD.Agent.Config | Error | [AgentConfig] record declaration validation
HPDCFG011 | HPD.Agent.Config | Error | [RunConfig] requires an [AgentConfig] record
HPDCFG012 | HPD.Agent.Config | Error | [RunConfig] Combine rule validation
HPDCFG013 | HPD.Agent.Config | Error | [AgentConfig] member declaration validation
HPDCFG014 | HPD.Agent.Config | Error | [AgentConfig] presence limit (64 members)
HPDCFG015 | HPD.Agent.Config | Error | [AgentConfig] member type validation
HPDCFG016 | HPD.Agent.Config | Error | [AgentConfig(AgentSection = true)] declaration validation
HPDCFG017 | HPD.Agent.Config | Error | Setting section name collides with a core member or another section
HPDCFG020 | HPD.Configuration | Error | Component takes a settings record with [RunConfig] members plainly
HPDENV001 | HPD.Agent.Environment | Warning | A harness that uses the environment opens files or starts programs past it
HPDHIN009 | HPD.Activation | Error | ToolHarness construction validation
HPDHIN010 | HPD.Activation | Error | ToolHarness construction validation
HPDHIN011 | HPD.Activation | Error | ToolHarness construction validation
HPDHIN012 | HPD.Activation | Error | ToolHarness construction validation
HPDHIN013 | HPD.Activation | Error | ToolHarness construction validation
HPDINP001 | HPD.Agent.Serialization | Error | Agent input discriminator validation
HPDINP002 | HPD.Agent.Serialization | Error | Agent input JSON metadata validation
HPDINP003 | HPD.Agent.Serialization | Warning | Generic agent input registration
HPDINP004 | HPD.Agent.Serialization | Info | Abstract agent input registration
HPDINP005 | HPD.Agent.Serialization | Error | [AgentInput] target validation
HPDINP006 | HPD.Agent.Serialization | Error | Agent input manifest closure validation
HPDP016 | HPD.Provider | Warning | Application provider exclusion validation
HPDP017 | HPD.Provider | Error | Application provider manifest validation
HPDSKILL019 | HPD.Agent.Skills | Error | Skill model-name validation

### Removed Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HPDAG1004 | HPD.Permissions | Error | Removed custom interaction descriptor contracts
HPDAG1005 | HPD.Permissions | Error | Removed typed presentation contracts
HPDAG1006 | HPD.Permissions | Error | Removed custom permission event-pair contracts
HPDSKILL016 | HPD.Agent.Skills | Error | Removed unsupported skill activation lifetimes
HPDAEVT008 | HPD.Agent.Serialization | Error | Event family validation
HPDA005 | HPD.Audio | Error | Removed audio participant catalog (HPD-Agent.Audio deleted)
HPDA006 | HPD.Audio | Error | Removed audio participant catalog (HPD-Agent.Audio deleted)
HPDA007 | HPD.Audio | Error | Removed audio participant catalog (HPD-Agent.Audio deleted)
HPDA001 | HPD.Authority | Error | Removed authority ID manifest (HPD.Agent.Authority deleted)
HPDA002 | HPD.Authority | Error | Removed authority schema ledger (HPD.Agent.Authority deleted)
HPDA003 | HPD.Authority | Error | Removed capacity dimension manifest (HPD.Agent.Authority deleted)
HPDA004 | HPD.Authority | Error | Removed capacity governance manifest (HPD.Agent.Authority deleted)
