# HPD-RealtimeMedia: working rules

- **Pre-1.0: break freely, never retrofit.** The API may change in any stage. Design each type for the end state when it first ships, and change existing types to the right shape rather than working around them.
  - No shims, no `[Obsolete]` members, and no parallel or legacy paths.
  - No adapters kept for old callers.
  - A feature a stage does not build yet is absent, or refused with a clear reason, never a placeholder (V1 P1).
- **Quality bar:**
  - native AOT- and trim-safe, with 0 warnings on net10.0 and net11.0;
  - `[LoggerMessage]` logging only, in the package's assigned event-ID range;
  - no allocation per packet or per frame;
  - never log secrets or payloads.
- **Designs** live in the internal docs (`HPD-AI-Framework/HPD.Audio/investigation - video/`): V1 (the target architecture) and the per-stage `V-S*` designs, with their reviews and acceptance records.
