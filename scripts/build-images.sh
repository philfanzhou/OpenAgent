#!/usr/bin/env bash
set -euo pipefail

# Build the backend images and fetch the pinned Chat image for deployment or offline export.
[[ $# -le 1 ]] || { echo 'usage: scripts/build-images.sh [output-directory]' >&2; exit 1; }
case "${1:-}" in
  -h|--help) echo 'usage: scripts/build-images.sh [output-directory]'; exit 0 ;;
  -*) echo "unknown option: $1" >&2; exit 1 ;;
esac
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
output_directory="${1:-}"
[[ -z "$output_directory" || "$output_directory" = /* ]] || output_directory="$PWD/$output_directory"
cd "$repo_root"
opencode_version="$(tr -d '[:space:]' < Backend/opencode.version)"
[[ "$opencode_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] \
  || { echo 'Backend/opencode.version must contain a strict semantic version.' >&2; exit 1; }
platform_version="$(git describe --tags --always --dirty 2>/dev/null || echo dev)"
for service in engine router; do
  args=(--label "org.opencontainers.image.version=$platform_version")
  case "$service" in
    engine) dockerfile=Backend/src/OpenAgent.Engine.Host/Dockerfile; args+=(--build-arg "OPENCODE_VERSION=$opencode_version") ;;
    router) dockerfile=Backend/src/OpenAgent.Router/Dockerfile ;;
  esac
  docker build --tag "openagent-$service:latest" "${args[@]}" --file "$dockerfile" .
done
# NOTE(local-deploy): Windows 检出的工作树可能带 CRLF，去除 \r 避免镜像引用非法。
chat_image="$(tr -d '\r' < deploy/openagent/chat-image)"
docker pull "$chat_image"
docker tag "$chat_image" openagent-chat:latest
if [[ -n "$output_directory" ]]; then
  mkdir -p "$output_directory"
  docker save --output "$output_directory/openagent-images.tar" \
    openagent-engine:latest openagent-router:latest openagent-chat:latest
fi
