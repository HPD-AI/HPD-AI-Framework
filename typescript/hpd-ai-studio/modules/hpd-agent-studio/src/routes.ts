import { studioOutwardResourceChecksum, type StudioResourceKind } from "@hpd-research/hpd-studio-core";

/**
 * Studio routes address a resource by an opaque token: the resource identity, with its authority checksum, written
 * as JSON with sorted member names and encoded as base64url. Pages that read the public agent client have no
 * server-issued tokens, so they write the same token the server writes; the server still resolves it and checks
 * that the resource exists before the page opens.
 */
export function studioResourceToken(
  applicationId: string,
  kind: StudioResourceKind,
  members: Readonly<Record<string, string>>,
): string {
  const identity = { kind, applicationId, ...members };
  const value: Record<string, string> = { ...identity, authorityChecksum: studioOutwardResourceChecksum(identity) };
  const json = `{${Object.keys(value).sort().map(name => `${jsonString(name)}:${jsonString(value[name]!)}`).join(",")}}`;
  let binary = "";
  for (const byte of new TextEncoder().encode(json)) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/gu, "-").replace(/\//gu, "_").replace(/=+$/gu, "");
}

export function agentHref(applicationId: string, agentId: string): string {
  return `/studio/operations/agents/${studioResourceToken(applicationId, "agent", { agentId })}`;
}

export function harnessHref(applicationId: string, harnessId: string): string {
  return `/studio/operations/harnesses/${studioResourceToken(applicationId, "toolHarness", { harnessId })}`;
}

export function functionHref(applicationId: string, harnessId: string, functionId: string): string {
  return `/studio/operations/agent-functions/${studioResourceToken(applicationId, "aiFunction", { harnessId, functionId })}`;
}

export const agentsHref = "/studio/operations/agents";
export const agentCreationHref = "/studio/operations/agent-creation";
export const harnessesHref = "/studio/operations/harnesses";
export const providersHref = "/studio/operations/providers";

// System.Text.Json's default encoder: printable ASCII except HTML-sensitive characters is written as is; everything
// else is a \uXXXX escape with uppercase hex, and a backslash is doubled. The token must match it byte for byte.
function jsonString(value: string): string {
  let result = '"';
  for (let index = 0; index < value.length; index++) {
    const character = value[index]!;
    const code = value.charCodeAt(index);
    if (character === "\\") result += "\\\\";
    else if (code >= 0x20 && code < 0x7f && !"\"&'+<>`".includes(character)) result += character;
    else result += `\\u${code.toString(16).toUpperCase().padStart(4, "0")}`;
  }
  return `${result}"`;
}
