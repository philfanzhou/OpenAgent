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

ensure_preview_dir() { mkdir -p "$PREVIEW_DIR"; }

# 按部署默认项目名 openagent-infrastructure 查找共享基础设施容器，
# 兼容历史项目名 openagent。
infra_container() {
  local service="$1" name
  for name in "openagent-infrastructure-${service}-1" "openagent-${service}-1"; do
    if docker inspect "$name" >/dev/null 2>&1; then
      echo "$name"
      return 0
    fi
  done
  return 1
}

host_publish_port() {
  docker port "$1" "$2/tcp" 2>/dev/null | sed -E 's/.*:([0-9]+)$/\1/' | head -1
}

# 从运行中的共享基础设施容器读取实际宿主端口，不依赖任何 .env
read_infra_ports() {
  local pg_name redis_name minio_name
  pg_name="$(infra_container postgres)" \
    || die "共享基础设施容器 (postgres) 未运行。请先在主 openagent 栈启动基础设施后再开预览。"
  redis_name="$(infra_container redis)" \
    || die "共享基础设施容器 (redis) 未运行。请先在主 openagent 栈启动基础设施后再开预览。"
  minio_name="$(infra_container minio)" \
    || die "共享基础设施容器 (minio) 未运行。请先在主 openagent 栈启动基础设施后再开预览。"
  pg_port="$(host_publish_port "$pg_name" 5432)"
  minio_port="$(host_publish_port "$minio_name" 9000)"
  [[ -n "$pg_port" && -n "$minio_port" ]] \
    || die "无法读取共享基础设施的宿主端口(postgres/minio)"
}

write_env_file() {
  local line
  local slug engine_port router_port chat_port redis_db
  IFS= read -r line
  # 分配记录的第 5 列是 Redis DB 序号。预览固定复用主实例 DB 0（见 preview.compose.yml），
  # 该列只用于保持记录格式，读入即可，不再写入 env 文件。
  IFS=$'\t' read -r slug engine_port router_port chat_port redis_db <<<"$line"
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
  [[ -f deploy/openagent/chat/.env.preview ]] || die "请先按 chat/.env.example 配置 deploy/openagent/chat/.env.preview"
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

  local line
  line="$(grep -P "^${slug}\t" "$ALLOC_FILE" 2>/dev/null || true)"
  if [[ -n "$line" ]]; then
    echo "预览 '$slug' 已分配，复用现有槽位。"
    IFS=$'\t' read -r slug engine_port router_port chat_port redis_db <<<"$line"
    write_env_file <<<"$line"
  else
    exec 9>"$LOCK_FILE"
    flock 9
    line="$(grep -P "^${slug}\t" "$ALLOC_FILE" 2>/dev/null || true)"
    if [[ -z "$line" ]]; then
      local engine_port router_port chat_port redis_db
      engine_port="$(pick_next "$ENGINE_BASE" "$ENGINE_MAX" "$(used_ports 2)")" \
        || die "无可用 engine 端口($ENGINE_BASE-$ENGINE_MAX)"
      router_port="$(pick_next "$ROUTER_BASE" "$ROUTER_MAX" "$(used_ports 3)")" \
        || die "无可用 router 端口($ROUTER_BASE-$ROUTER_MAX)"
      chat_port="$(pick_next "$CHAT_BASE" "$CHAT_MAX" "$(used_ports 4)")" \
        || die "无可用 chat 端口($CHAT_BASE-$CHAT_MAX)"
      # 测试环境直接复用主实例的 Redis DB 0，便于共享 agent 目录等应用数据。
      redis_db=0
      printf '%s\t%s\t%s\t%s\t%s\n' "$slug" "$engine_port" "$router_port" "$chat_port" "$redis_db" >>"$ALLOC_FILE"
      line="$(grep -P "^${slug}\t" "$ALLOC_FILE")"
    fi
    flock -u 9
    write_env_file <<<"$line"
  fi

  echo "==> 构建并启动预览 '$slug' (engine=$engine_port router=$router_port chat=$chat_port redis_db=$redis_db)"
  docker compose -f "$COMPOSE_FILE" --env-file deploy/openagent/chat/.env.preview --env-file "$PREVIEW_DIR/$slug.env" \
    -p "openagent-preview-$slug" build --build-arg "OPENCODE_VERSION=$opencode_version"
  docker compose -f "$COMPOSE_FILE" --env-file deploy/openagent/chat/.env.preview --env-file "$PREVIEW_DIR/$slug.env" \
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

  local line engine_port router_port chat_port redis_db
  line="$(grep -P "^${slug}\t" "$ALLOC_FILE" 2>/dev/null || true)"
  if [[ -z "$line" ]]; then
    echo "预览 '$slug' 没有分配记录。"
    return 0
  fi
  IFS=$'\t' read -r slug engine_port router_port chat_port redis_db <<<"$line"

  if docker ps -a --format '{{.Names}}' | grep -q "^openagent-preview-$slug-engine-1$"; then
    # Teardown needs only the project name, not live login or Redis credentials.
    OPENAGENT_REDIS_PASSWORD=unused docker compose -f "$COMPOSE_FILE" --env-file deploy/openagent/chat/.env.example \
      -p "openagent-preview-$slug" down -v --rmi local
  fi

  exec 9>"$LOCK_FILE"
  flock 9
  grep -vP "^${slug}\t" "$ALLOC_FILE" >"$ALLOC_FILE.tmp" 2>/dev/null || true
  mv "$ALLOC_FILE.tmp" "$ALLOC_FILE" 2>/dev/null || true
  flock -u 9
  rm -f "$PREVIEW_DIR/$slug.env"

  echo "预览 '$slug' 已销毁，槽位已释放 (engine=$engine_port router=$router_port chat=$chat_port redis_db=$redis_db)。"
}

cmd_status() {
  ensure_preview_dir
  if [[ ! -s "$ALLOC_FILE" ]]; then
    echo "暂无预览实例。"
    return 0
  fi
  echo -e "SLUG\tENGINE\tROUTER\tCHAT\tREDIS_DB\t状态"
  local slug engine_port router_port chat_port redis_db
  while IFS=$'\t' read -r slug engine_port router_port chat_port redis_db; do
    local state="-"
    docker ps --format '{{.Names}}' | grep -q "^openagent-preview-$slug-chat-1$" && state="running"
    printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$slug" "$engine_port" "$router_port" "$chat_port" "$redis_db" "$state"
  done <"$ALLOC_FILE"
}

cmd_cleanup() {
  ensure_preview_dir
  if [[ ! -s "$ALLOC_FILE" ]]; then
    echo "暂无预览实例。"
    return 0
  fi
  local lines removed=0
  lines="$(cat "$ALLOC_FILE")"
  local slug engine_port router_port chat_port redis_db
  while IFS=$'\t' read -r slug engine_port router_port chat_port redis_db; do
    if ! docker ps -a --format '{{.Names}}' | grep -q "^openagent-preview-$slug-engine-1$"; then
      echo "清理孤儿分配 '$slug' (容器已消失)"
      exec 9>"$LOCK_FILE"
      flock 9
      grep -vP "^${slug}\t" "$ALLOC_FILE" >"$ALLOC_FILE.tmp" 2>/dev/null || true
      mv "$ALLOC_FILE.tmp" "$ALLOC_FILE" 2>/dev/null || true
      flock -u 9
      rm -f "$PREVIEW_DIR/$slug.env"
      removed=1
    fi
  done <<<"$lines"
  [[ "$removed" == "0" ]] && echo "没有需要清理的孤儿分配。"
}

case "${1:-}" in
  up) cmd_up "$@" ;;
  down) cmd_down "$@" ;;
  status) cmd_status ;;
  cleanup) cmd_cleanup ;;
  *) die "usage: preview.sh <up|down|status|cleanup> [slug]" ;;
esac
