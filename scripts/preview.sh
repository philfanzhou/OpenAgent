#!/usr/bin/env bash
set -euo pipefail

# OpenAgent 并行预览实例管理脚本
#
# 用法（需在 WSL 中、worktree 根目录执行）:
#   wsl -e bash -lc 'cd <worktree> && bash scripts/preview.sh up <slug>'
#   wsl -e bash -lc 'cd <worktree> && bash scripts/preview.sh down <slug>'
#   wsl -e bash -lc 'cd <worktree> && bash scripts/preview.sh status'
#   wsl -e bash -lc 'cd <worktree> && bash scripts/preview.sh cleanup'
#
# 每个预览起 engine + router + chat，复用主 openagent 栈的 postgres/redis/minio
# （经 host.docker.internal 直连，宿主端口以运行中容器为准）。
# 端口经 flock 原子分配。
# 支持多个 agent 并发开预览不冲突。

PREVIEW_DIR=".preview"
LOCK_FILE="$PREVIEW_DIR/lock"
ALLOC_FILE="$PREVIEW_DIR/allocations"
COMPOSE_FILE="deploy/openagent/preview.compose.yml"
OPENAGENT_CHAT_REF="${OPENAGENT_CHAT_REF:-$(cat deploy/openagent/chat-image)}"
export OPENAGENT_CHAT_REF

# 端口区间（避开主实例 engine 5208 / router 5001 / chat 8081）
ENGINE_BASE=5210
ROUTER_BASE=5010
CHAT_BASE=8090
ENGINE_MAX=5299
ROUTER_MAX=5099
CHAT_MAX=8199

# 共享基础设施宿主端口（由 read_infra_ports 覆盖，仅 up 需要）
pg_port=5432
minio_port=9000

die() { echo "error: $*" >&2; exit 1; }

validate_slug() {
  local slug="$1"
  [[ -z "$slug" ]] && die "missing slug. usage: preview.sh <up|down> <slug>"
  [[ "$slug" =~ ^[a-z0-9][a-z0-9-]*$ ]] || die "invalid slug '$slug' (use [a-z0-9-])"
}

ensure_preview_dir() {
  mkdir -p "$PREVIEW_DIR"
  touch "$ALLOC_FILE"
}

allocation_for() {
  awk -F '\t' -v key="$1" '$1 == key {print; exit}' "$ALLOC_FILE"
}

release_allocation() {
  local slug="$1"
  validate_slug "$slug"
  exec 9>"$LOCK_FILE"
  flock 9
  awk -F '\t' -v key="$slug" '$1 != key' "$ALLOC_FILE" >"$ALLOC_FILE.tmp"
  mv "$ALLOC_FILE.tmp" "$ALLOC_FILE"
  rm -f "$PREVIEW_DIR/$slug.env"
  flock -u 9
}

infra_container() {
  local name="openagent-infrastructure-$1-1"
  [[ "$(docker inspect -f '{{.State.Running}}' "$name" 2>/dev/null)" == true ]] || return 1
  echo "$name"
}

host_publish_port() {
  docker port "$1" "$2/tcp" 2>/dev/null | sed -E 's/.*:([0-9]+)$/\1/' | head -1
}

# 从运行中的共享基础设施容器读取实际宿主端口，不依赖任何 .env
read_infra_ports() {
  local pg_name minio_name
  pg_name="$(infra_container postgres)" \
    || die "共享基础设施容器 (postgres) 未运行。请先在主 openagent 栈启动基础设施后再开预览。"
  infra_container redis >/dev/null \
    || die "共享基础设施容器 (redis) 未运行。请先在主 openagent 栈启动基础设施后再开预览。"
  minio_name="$(infra_container minio)" \
    || die "共享基础设施容器 (minio) 未运行。请先在主 openagent 栈启动基础设施后再开预览。"
  pg_port="$(host_publish_port "$pg_name" 5432)"
  minio_port="$(host_publish_port "$minio_name" 9000)"
  [[ -n "$pg_port" && -n "$minio_port" ]] \
    || die "无法读取共享基础设施的宿主端口(postgres/minio)"
}

write_env_file() {
  local slug="$1" engine_port="$2" router_port="$3" chat_port="$4"
  cat > "$PREVIEW_DIR/$slug.env" <<EOF
PREVIEW_SLUG=$slug
PREVIEW_ENGINE_PORT=$engine_port
PREVIEW_ROUTER_PORT=$router_port
PREVIEW_CHAT_PORT=$chat_port
OPENAGENT_POSTGRES_PORT=$pg_port
OPENAGENT_MINIO_PORT=$minio_port
OPENAGENT_OTLP_ENDPOINT=http://host.docker.internal:4317
OPENAGENT_SHARE_PUBLIC_BASE_URL=http://localhost:$engine_port
EOF
}

host_port_free() { ! ss -tlnH 2>/dev/null | grep -q ":$1[[:space:]]"; }

pick_next() {
  local base="$1" max="$2"
  local used="$3"
  local p
  for ((p = base; p <= max; p++)); do
    if ! grep -qw "$p" <<<"$used" && host_port_free "$p"; then
      echo "$p"
      return 0
    fi
  done
  return 1
}

used_ports() { awk -F'\t' -v c="$1" 'NR>0 {print $c}' "$ALLOC_FILE" 2>/dev/null || true; }

cmd_up() {
  [[ -f deploy/openagent/.env.preview ]] || die "请先按 .env.example 配置 deploy/openagent/.env.preview"
  local slug="$2"
  validate_slug "$slug"
  local opencode_version_file opencode_version
  opencode_version_file="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)/Backend/opencode.version"
  [[ -f "$opencode_version_file" ]] || die "OpenCode version file does not exist: $opencode_version_file"
  opencode_version="${OPENAGENT_OPENCODE_VERSION:-$(tr -d '[:space:]' < "$opencode_version_file")}"
  [[ "$opencode_version" =~ ^([0-9]+\.[0-9]+\.[0-9]+|latest)$ ]] \
    || die "invalid OpenCode version '$opencode_version' (expected strict semver, or latest via OPENAGENT_OPENCODE_VERSION override)"
  ensure_preview_dir
  read_infra_ports

  local line engine_port router_port chat_port
  exec 9>"$LOCK_FILE"
  flock 9
  line="$(allocation_for "$slug")"
  if [[ -n "$line" ]]; then
    IFS=$'\t' read -r slug engine_port router_port chat_port _ <<<"$line"
  else
    engine_port="$(pick_next "$ENGINE_BASE" "$ENGINE_MAX" "$(used_ports 2)")" || die "无可用 engine 端口"
    router_port="$(pick_next "$ROUTER_BASE" "$ROUTER_MAX" "$(used_ports 3)")" || die "无可用 router 端口"
    chat_port="$(pick_next "$CHAT_BASE" "$CHAT_MAX" "$(used_ports 4)")" || die "无可用 chat 端口"
    printf '%s\t%s\t%s\t%s\n' "$slug" "$engine_port" "$router_port" "$chat_port" >>"$ALLOC_FILE"
  fi
  write_env_file "$slug" "$engine_port" "$router_port" "$chat_port"
  flock -u 9

  echo "==> 构建并启动预览 '$slug' (engine=$engine_port router=$router_port chat=$chat_port)"
  docker compose -f "$COMPOSE_FILE" --env-file deploy/openagent/.env.preview --env-file "$PREVIEW_DIR/$slug.env" \
    -p "openagent-preview-$slug" build --build-arg "OPENCODE_VERSION=$opencode_version"
  docker compose -f "$COMPOSE_FILE" --env-file deploy/openagent/.env.preview --env-file "$PREVIEW_DIR/$slug.env" \
    -p "openagent-preview-$slug" up -d --no-build

  local i
  for i in $(seq 1 90); do
    curl -sf -o /dev/null "http://localhost:$chat_port/" && break
    sleep 2
  done
  curl -sf -o /dev/null "http://localhost:$chat_port/" \
    || die "预览 chat 未就绪: http://localhost:$chat_port"

  cat <<EOF

==> 预览就绪: '$slug'
  预览(前端): http://localhost:${chat_port}
  OIDC 回调:  http://localhost:${chat_port}/auth/callback
  Router:     http://localhost:${router_port}
  Engine:     http://localhost:${engine_port}
  Ready 检查: http://localhost:${engine_port}/health/ready
  如需销毁:   scripts/preview.sh down $slug
EOF
}

cmd_down() {
  local slug="$2"
  validate_slug "$slug"
  ensure_preview_dir

  local line engine_port router_port chat_port
  line="$(allocation_for "$slug")"
  if [[ -z "$line" ]]; then
    echo "预览 '$slug' 没有分配记录。"
    return 0
  fi
  IFS=$'\t' read -r slug engine_port router_port chat_port _ <<<"$line"

  if docker ps -a --format '{{.Names}}' | grep -q "^openagent-preview-$slug-engine-1$"; then
    # Teardown needs only the project name, not live login or Redis credentials.
    OPENAGENT_REDIS_PASSWORD=unused docker compose -f "$COMPOSE_FILE" --env-file deploy/openagent/.env.example \
      -p "openagent-preview-$slug" down -v --rmi local
  fi

  release_allocation "$slug"

  echo "预览 '$slug' 已销毁，槽位已释放 (engine=$engine_port router=$router_port chat=$chat_port)。"
}

cmd_status() {
  ensure_preview_dir
  if [[ ! -s "$ALLOC_FILE" ]]; then
    echo "暂无预览实例。"
    return 0
  fi
  echo -e "SLUG\tENGINE\tROUTER\tCHAT\t状态"
  local slug engine_port router_port chat_port
  while IFS=$'\t' read -r slug engine_port router_port chat_port _; do
    local state="-"
    docker ps --format '{{.Names}}' | grep -q "^openagent-preview-$slug-chat-1$" && state="running"
    printf '%s\t%s\t%s\t%s\t%s\n' "$slug" "$engine_port" "$router_port" "$chat_port" "$state"
  done <"$ALLOC_FILE"
}

cmd_cleanup() {
  ensure_preview_dir
  if [[ ! -s "$ALLOC_FILE" ]]; then
    echo "暂无预览实例。"
    return 0
  fi
  local slug removed=0
  while IFS=$'\t' read -r slug _; do
    if ! docker ps -a --format '{{.Names}}' | grep -q "^openagent-preview-$slug-engine-1$"; then
      echo "清理孤儿分配 '$slug' (容器已消失)"
      release_allocation "$slug"
      removed=1
    fi
  done <"$ALLOC_FILE"
  if [[ "$removed" == "0" ]]; then echo "没有需要清理的孤儿分配。"; fi
}

case "${1:-}" in
  up) cmd_up "$@" ;;
  down) cmd_down "$@" ;;
  status) cmd_status ;;
  cleanup) cmd_cleanup ;;
  *) die "usage: preview.sh <up|down|status|cleanup> [slug]" ;;
esac
