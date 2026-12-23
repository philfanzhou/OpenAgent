# 并行预览实例

在多个 worktree 并行跑 agent 时，每个 agent 可以给自己部署一个**独立预览实例**供 review：
只启动 engine + router + chat，**复用主 openagent 栈的 postgres/redis/minio**（数据共享，不重建）。

## 机制

- `deploy/openagent/preview.compose.yml` — 预览 compose：仅 engine/router/chat，经 `host.docker.internal` 直连主栈共享基础设施。
- `scripts/preview.sh` — 生命周期管理（`up`/`down`/`status`/`cleanup`），flock 原子分配端口与 Redis DB 序号。
- `.claude/skills/preview-instance/SKILL.md` — 给 agent 的操作说明（部署→报地址→等确认→销毁）。
- 隔离方式：
  - 端口：每个预览独占 engine(5210+)/router(5010+)/chat(8090+) 宿主端口。
  - Redis：共享同一个 Redis 服务器，每个预览用独立 DB 序号（`/1`…`/15`），注册表/限流/缓存互不干扰。
  - 数据：postgres/minio 与主实例同库同桶（agent/会话/文件共享）。
  - trace：`service.version=preview-<slug>` 便于在 Tempo/Grafana 中区分。

## 使用（WSL）

```bash
# 先加载受保护的部署变量（至少包含 PostgreSQL/MinIO 凭据）
set -a; source .env; set +a

# 部署预览（在当前 worktree 根目录）
wsl -e bash -lc 'cd /mnt/d/Code/Agent.Matrix && bash scripts/preview.sh up <slug>'

# 查看所有预览
wsl -e bash -lc 'cd /mnt/d/Code/Agent.Matrix && bash scripts/preview.sh status'

# 销毁预览（用户确认后）
wsl -e bash -lc 'cd /mnt/d/Code/Agent.Matrix && bash scripts/preview.sh down <slug>'

# 清理 agent 崩溃残留的孤儿分配
wsl -e bash -lc 'cd /mnt/d/Code/Agent.Matrix && bash scripts/preview.sh cleanup'
```

> `up` 依赖主 openagent 栈的 postgres/redis/minio 在运行（未运行会报错并提示先启动主栈）。

## 注意

- 每个预览都从当前 worktree 构建 Engine 和 Router，Chat 使用与主 Compose 相同的 `ghcr.io/philfanzhou/openagent.chat:latest`。本地没有该镜像时才拉取。首次正式发布前，先将选定的 Chat 预览镜像在本地标记为上述名称。Chat 仅发布在本机回环地址，使用脚本输出的 `http://localhost:<端口>` 访问，服务端自动连接本实例的 Router。并行登录时请用独立浏览器配置文件，避免同域名下不同端口共用会话 Cookie。
- 预览默认使用 Basic。联调 JwtBearer 时，将 `OPENAGENT_KEYCLOAK_PUBLIC_URL` 设为浏览器和容器均可访问的 HTTPS 地址，并为对应预览源登记回调与退出地址。
- 并行建议不超过 2~3 个（每个含 3 个容器）。
- 共享同一个 postgres 库：若某 worktree 改动 EF 模型/迁移，会影响共享 schema，需谨慎。
