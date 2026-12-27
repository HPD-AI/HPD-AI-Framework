#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

if ! command -v npm >/dev/null 2>&1; then
  echo "build-studio-assets.sh needs Node.js and npm on PATH." >&2
  exit 1
fi

# Local packages the Studio modules link with file: dependencies. Packages whose
# entry point is dist/ are built; source-linked packages only need their own
# dependencies installed so Vite can resolve their imports. Order matters: each
# package comes after the local packages it depends on.
for package in \
  typescript/hpd-realtime-media-client \
  typescript/hpd-agent-client \
  typescript/hpd-agent-headless-ui \
  typescript/hpd-agent-headless-ui-svelte \
  typescript/hpd-base-client \
  typescript/hpd-gateway-client; do
  npm --prefix "$repo_root/$package" ci
  npm --prefix "$repo_root/$package" run build
done

npm --prefix "$repo_root/typescript/hpd-studio-core" ci

# Module bundles embedded by the .Studio .NET projects (dist/<module>.js).
for module in \
  typescript/hpd-ai-studio/modules/hpd-base-studio \
  typescript/hpd-ai-studio/modules/hpd-agent-studio \
  typescript/hpd-ai-studio/modules/hpd-graph-studio \
  typescript/hpd-ai-studio/modules/hpd-gateway-studio; do
  npm --prefix "$repo_root/$module" ci
  npm --prefix "$repo_root/$module" run build
done
