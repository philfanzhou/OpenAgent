#!/usr/bin/env bash
set -euo pipefail

# Run in Linux, macOS or WSL. Infrastructure is managed separately.
repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"
action="${1:-all}"
[[ $# -le 1 ]] || { echo 'usage: scripts/deploy.sh [init|nginx|app|all|check]' >&2; exit 1; }
case "$action" in
  init)
    umask 077
    for directory in deploy/openagent deploy/openagent/{engine,router,chat} deploy/nginx; do
      file="$directory/.env"
      if [[ ! -e "$file" && ! -L "$file" ]]; then
        (set -o noclobber; cat "$file.example" > "$file")
        echo "Created $file"
      fi
    done
    echo 'Configure deploy/openagent/.env, its service .env files, and deploy/nginx/.env.'
    exit 0 ;;
  nginx) stacks=(nginx) ;;
  app) stacks=(openagent) ;;
  all|check) stacks=(nginx openagent) ;;
  -h|--help) echo 'usage: scripts/deploy.sh [init|nginx|app|all|check]'; exit 0 ;;
  *) echo "unknown action: $action" >&2; exit 1 ;;
esac

if [[ -f deploy/nginx/.env ]]; then
  # Only this public file is read by the shell. Compose alone reads OIDC secrets.
  set -a
  source deploy/nginx/.env
  set +a
fi
export OPENAGENT_CHAT_MODE="${OPENAGENT_CHAT_MODE:-legacy}"
case "$OPENAGENT_CHAT_MODE" in
  legacy) ;;
  bff)
    [[ "$action" == all || "$action" == check ]] || { echo 'Use scripts/deploy.sh all or check to switch both Chat stacks together.' >&2; exit 1; }
    [[ "${OPENAGENT_CHAT_PUBLIC_ORIGIN:-}" =~ ^https://[^/?#@[:space:]]+/?$ ]] || { echo 'BFF mode requires an exact HTTPS OPENAGENT_CHAT_PUBLIC_ORIGIN.' >&2; exit 1; }
    [[ -n "${OPENAGENT_CHAT_BFF_IMAGE:-}" && -f deploy/openagent/chat/.env ]] || { echo 'BFF mode requires a tested image and deploy/openagent/chat/.env.' >&2; exit 1; }
    export OPENAGENT_CHAT_PUBLIC_ORIGIN="${OPENAGENT_CHAT_PUBLIC_ORIGIN%/}" OPENAGENT_CHAT_BFF_IMAGE
    ;;
  *) echo 'OPENAGENT_CHAT_MODE must be legacy or bff.' >&2; exit 1 ;;
esac

if [[ "$action" != app ]]; then
  [[ -f deploy/nginx/.env ]] || { echo 'Run scripts/deploy.sh init first.' >&2; exit 1; }
  cert_dir="$OPENAGENT_TLS_CERT_DIR"
  [[ "$cert_dir" = /* ]] || cert_dir="$repo_root/deploy/nginx/$cert_dir"
  [[ -s "$cert_dir/tls.crt" && -s "$cert_dir/tls.key" ]] \
    || { echo 'TLS directory must contain tls.crt and tls.key; relative paths start in deploy/nginx.' >&2; exit 1; }
fi

compose() {
  local stack="$1" project=openagent-app
  shift
  [[ "$stack" != nginx ]] || project=openagent-nginx
  local -a files=(--file "deploy/$stack/docker-compose.yml")
  if [[ "$stack" == openagent && "$OPENAGENT_CHAT_MODE" == bff ]]; then
    files+=(--file deploy/openagent/docker-compose.bff.yml)
  fi
  docker compose --project-name "$project" --env-file "deploy/$stack/.env" "${files[@]}" "$@"
}
for stack in "${stacks[@]}"; do compose "$stack" config --quiet; done
if owner="$(docker network inspect openagent --format '{{index .Labels "com.docker.compose.project"}}/{{index .Labels "com.docker.compose.network"}}' 2>/dev/null)"; then
  [[ "$owner" == openagent-nginx/openagent ]] \
    || { echo 'Migrate the existing openagent network to Nginx ownership; see docs/operations/deployment.md.' >&2; exit 1; }
elif [[ "$action" == app ]]; then
  echo 'Deploy Nginx first: scripts/deploy.sh nginx' >&2
  exit 1
fi
[[ "$action" != check ]] || { echo 'Deployment configuration is valid.'; exit 0; }
for stack in "${stacks[@]}"; do compose "$stack" up --detach --no-build --pull never --wait; done
