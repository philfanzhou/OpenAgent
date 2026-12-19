# 部署指南

本指南基于 `dev`：Engine（.NET 10 + OpenCode ACP）、Router、Chat；没有独立 Runner。
基础设施配置与 Realm 保持不变。以下命令在 Linux、macOS 或 WSL 的仓库根目录执行，要求 Docker Compose >= 2.20。

## 配置与启动

```bash
scripts/deploy.sh init
# 填写 deploy/openagent/ 的共享/专用 .env，以及 deploy/nginx/.env。
scripts/build-images.sh
scripts/deploy.sh check
scripts/deploy.sh
```

`init` 只将缺失的 `.env.example` 复制为 `.env`（0600），不覆盖已有文件。
数据库连接串、S3 API 地址和凭据直接填入 Engine 文件；入口主机和端口直接填入 Nginx 文件。
可选项全部注释并说明用途。默认保留当前 dev Compose 的 Production + JwtBearer / Keycloak 选择；
共享文件中的公开 Issuer 和 Audience 必须匹配现有 IdP。只有内部发现地址不同时才填写 MetadataAddress。
Compose 从共享文件读取 `Authentication__Mode` 并将其作为 `OPENAGENT_CHAT_AUTH_MODE` 注入 Chat。Basic 展示密码表单，JwtBearer 使用 OIDC。切换模式后重建三个服务。Basic 密码只配置在后端共享文件中。

先准备已有基础设施和有效证书，再运行部署。脚本只使用本地镜像，不自动 build / pull。
默认先部署 Nginx 并由其创建网络，再启动业务并等待健康检查，也可分开执行：

```bash
scripts/deploy.sh nginx  # 不要求数据库/S3凭据或业务镜像，可先启动入口
scripts/deploy.sh app    # 业务就绪后加入 Nginx 网络
```

`check` 校验环境文件格式/路径、证书存在、Compose 结构及网络归属，不启动服务。
它不验证数据库、S3 或 IdP 的真实连接与凭据；这些由服务启动和健康检查验证。
Nginx 失败时不启动业务；业务失败时保留入口。脚本不会操作 infrastructure。
维护页与维护开关尚未实现，本次提供独立入口生命周期。

## 固定名称与环境文件

项目固定为 `openagent-nginx` / `openagent-app`；Nginx 管理 `openagent` 网络，应用以 external 方式加入。
Engine/Router 另加入既有 `openagent-infrastructure` 网络。项目、网络和镜像名称不接受环境变量覆盖。
镜像固定为 `openagent-engine:latest`、`openagent-router:latest`、`openagent-chat:latest` 和 `nginx:latest`。

| 示例文件（以 deploy/ 为根） | 对应 .env 的用途 |
|---|---|
| [openagent/.env.example](../../deploy/openagent/.env.example) | Engine / Router 共用环境、Redis、认证、遥测 |
| [openagent/engine/.env.example](../../deploy/openagent/engine/.env.example) | 数据库、对象存储、心跳、Node/OpenCode TLS |
| [openagent/router/.env.example](../../deploy/openagent/router/.env.example) | Engine 地址、意图识别超时和 Intern-Decision 密钥 |
| [nginx/.env.example](../../deploy/nginx/.env.example) | 入口主机、端口、模板变量、证书目录与维护模式目录 |

文件位置固定；Engine/Router 先读共享文件，再读专用文件，同名项以后者为准。
应用的三个文件直接填写 .NET 原生 `__` 配置，由 Compose `env_file` 加载；不再有顶层 `deploy/.env` 或 S3/数据库别名转译。
应用 Compose 显式使用 `deploy/openagent/.env` 作为 CLI 环境文件，避免隐式读取工作目录中的其他 `.env`。
Nginx 的 `.env` 同时供其 Compose `--env-file`（端口、挂载）与容器 `env_file`（模板）使用，部署脚本仅读它做证书预检。
端口变量只控制宿主机发布端口；Nginx 容器内固定监听 Chat `8081`、Router `8082`、Engine `8083`，修改外部端口无需改模板。
原生服务值可包含连接串分号；含 `$`、`#` 的值用单引号包裹，不要用 shell source 应用文件。
修改运行配置后重新部署即可生效。共享认证与遥测字段仅注入 Engine/Router，数据库与 S3 密钥只注入 Engine。

### 监听地址与容器地址

`ASPNETCORE_URLS` 的注释值来自镜像 Dockerfile 的 ENV：Engine 为 `http://+:5208`、Router 为 `http://+:5001`。
这是镜像默认监听地址，省略时仍然生效，因此作为非必填项注释；不是 ASP.NET 通用默认端口。
Router 的 `http://engine:5208` 及 Nginx 的 `engine:5208` / `router:5001` 是 Docker 服务名与内部端口，必须与监听端口一致。
它们不属于 .NET 默认路由：Router 代码兜底是 localhost，不能用于跨容器访问，故其 EngineEndpoint 保持显式配置。

Engine 文件直接配置 `FileAssets__ObjectStorage__ServiceUrl`，示例使用内置 MinIO 地址 `http://minio:9000`；外接 S3 时直接改值。
连接地址与凭据直接填写在所属环境文件中，不嵌入其他变量、默认值分支或错误提示表达式。
Nginx Compose 仅直接引用入口文件中的字段；默认值集中在其 .env.example。服务启动时仍执行自身配置/连接检查。


## 镜像构建与 OpenCode

```bash
scripts/build-images.sh               # 构建 Engine、Router，并拉取 Chat 最新正式版并更新本地 latest
scripts/build-images.sh ./dist/images # 额外导出一个 openagent-images.tar
```

Engine 的 OpenCode 版本从 `Backend/opencode.version` 读取并经 `OPENCODE_VERSION` 构建参数传入，
保留平台版本 label。升级版本先修改锁文件，并运行 Engine Dockerfile 的 `runtime-tests` 真实进程门禁。
从 1.x 升到 2.x 前，在停写后备份 `OpenCode:SessionStateRoot`。使用同一状态卷的 Engine 应统一 OpenCode 大版本。2.x 可迁移旧版原生数据库，回退时使用升级前备份的原生状态。运行时检测到检查点由更高的大版本写入、平台检查点已推进或原生恢复被拒绝时，会回放平台历史重建会话。
在 `deploy/openagent/.env` 配置 `OPENAGENT_CHAT_PUBLIC_ORIGIN`，JwtBearer 模式另填 `OPENAGENT_CHAT_OIDC_CLIENT_ID`。Compose 复用后端的模式和公开 Issuer。默认上游是 `http://router:5001`，自定义时填写 `OPENAGENT_CHAT_ROUTER_URL`。Nginx 通过 `chat:8080` 代理工作台、登录和 API。正式 Compose 仅使用本地镜像。导入 RC 后按[指定版本部署](releases.md#部署指定版本)切换标签，跳过构建步骤。详见[变量迁移清单](environment-variables.md#chat-环境变量迁移清单)。

本地并行预览使用 `deploy/openagent/.env.preview`，按共享文件的键名配置认证，公开来源由脚本按端口生成。JwtBearer 要求浏览器与容器均可访问 HTTPS Issuer，回调为 `http://localhost:<预览端口>/auth/callback`。可设置 `OPENAGENT_CHAT_REF` 使用本机构建的配套镜像。
Windows 在 WSL 中执行同一套 Bash 脚本，不再维护重复 PowerShell 实现或跨宿主 Docker 模式分支。
发布仓库中的镜像须先拉取/导入并 retag 为上述固定本地名称；入口镜像也需提前准备。版本规则与发版步骤见[版本与发布](releases.md)。

### 启用 OpenCode 文件交换

在 Engine 的 `.env` 设置 `FileAssets__Enabled=true` 并配置可读写的 S3 存储桶后，OpenCode 默认启用文件交换。已有 `FileExchange__Enabled=false` 配置时，删除该配置即可恢复默认行为。根据部署环境和任务需要配置 `OpenCode__AllowedNativeTools__0` 等原生工具白名单。处理表格的脚本依赖由执行环境预装。轮次行为与原生工具授权边界见 [OpenCode 运行时](../integrations/opencode-runtime.md)。

自动保存的成品会占用 S3 空间，包括未发布的成品和内容发生变化后的历史版本。当前没有文件资产自动清理任务，运维侧按对象存储的容量和增长量做规划。

### 单任务 CPU/内存资源隔离（#349）

Engine 支持按执行进程树配置 cgroup v2 资源约束：`OpenCode__CpuQuotaCores`（超额先限速，任务在额度内继续执行）、`OpenCode__MemoryLimitMegabytes`（超限终止该进程树并归因到对应轮次，用户收到"本次任务使用的内存超过上限，已停止"）。两者默认 `0` 即关闭。整机内存紧张（可用余量低于 `RuntimeAdmission__MemoryPressureHeadroomPercent`，默认 10%）时，准入层把新轮次排队等待，压力解除后自动放行，不影响在跑轮次。

启用前提是 cgroup v2 委托：Engine 容器以非 root 运行，标准容器内 `/sys/fs/cgroup` 通常只读，限额会自动降级关闭并记录一次 Warning（行为与未配置一致）。要真正生效：

- systemd 部署：给 Engine 服务单元加 `Delegate=yes`（或 `CPUAccounting=yes MemoryAccounting=yes` + 委托子树），使服务账户可在自身 cgroup 下建组；
- Docker/Kubernetes：`--cgroupns=private` 并把 `/sys/fs/cgroup` 以可写方式委托给容器内运行用户（如 hostPath 指向系统上 chown 给该 UID 的目录）。K8s 上更常见的替代是直接用容器级 `resources.limits` 约束整个 Engine Pod——那约束不了 Engine 内单任务的相互隔离，仅约束整机用量。

可选 `OpenCode__CgroupRoot` 显式指定委托根目录（绝对路径）；未设置时按 `/proc/self/cgroup` 自动定位。配置 `MemoryLimitMegabytes>0` 时共享进程池自动禁用（进程级限额无法归因到单个任务），行为与取舍见 [OpenCode 运行时](../integrations/opencode-runtime.md#资源隔离349)。

容器内验证真实 cgroup 用例：`docker build --target runtime-cgroup-tests`（需按上述方式委托），目录不可写时用例自动 Skip 不失败。

## 证书、数据卷与迁移

Nginx 默认证书放在 `deploy/nginx/certs/tls.crt` 和 `tls.key`。
`OPENAGENT_TLS_CERT_DIR=./certs` 相对 `deploy/nginx` 解析，也可直接填写绝对路径。
Keycloak（infrastructure）同样从 `deploy/nginx/certs` 读取证书，与 Nginx 共用同一目录。
已有部署若证书仍在旧目录 `deploy/openagent/nginx/certs`，将其迁移到 `deploy/nginx/certs`（或同时把 Nginx 证书目录指向旧目录）。
终端、应用及 IdP 必须信任所用 CA。

前端维护模式以文件为开关：`deploy/nginx/maintenance/maintenance.html` 存在时，Nginx 对前端（8081）
返回 503 与该页面内容，删除文件即恢复，无需 reload；Router 与 Engine 不受影响。
页面模板见 [maintenance.html.example](../../deploy/nginx/maintenance/maintenance.html.example)：
单文件自包含（内联样式、无脚本与外部资源），修改后复制为 `maintenance.html` 即生效。
目录可用 `OPENAGENT_MAINTENANCE_DIR` 调整，默认 `./maintenance`，相对路径以 `deploy/nginx` 为基准。
仓库不跟踪 `maintenance.html` 本身，避免新部署直接进入维护模式。
Engine 的 `engine-data-protection` 卷继续挂载到 `/home/app/.aspnet/DataProtection-Keys`，保持 dev 非 root 镜像路径。
保留该卷及原密钥，不会自动迁移数据；代码执行由 OpenCode 原生工具负责，不配置 Runner 服务或密钥。

旧自定义项目/网络需先迁移到固定名称。若已有 `openagent` 网络不属于 Nginx，需在维护窗口停止其全部连接容器，
确认无连接后手工移除旧网络，再由 `scripts/deploy.sh nginx` 创建；脚本不自动接管或删除网络。
旧应用项目中的 Nginx 容器也需先停止/移除，释放入口端口。停止整套服务时先停业务，再停入口。

顶层环境文件已移除。已有顶层 `.env` 不会自动转换或删除；请将数据库/S3 值移入 Engine，入口参数移入 Nginx，认证与遥测移入共享文件。
原 `OPENAGENT_OTLP_TRACES_ENDPOINT` / `HEADERS` 对应共享文件中的 OTEL 通用出口；也可显式采用 traces 专用变量，
使审计掩码网关仅接收 traces。旧 Basic 密码迁到 `Authentication__BasicPassword`，Intern-Decision 密钥迁到 Router 文件。
原 dev 的 `NODE_TLS_REJECT_UNAUTHORIZED=0` 改为可选项；依赖自签名回源时需按 Engine 示例显式取消注释，或配置附加 CA。
生产 OIDC metadata 保持 HTTPS；默认使用公开 Issuer 发现元数据，可单独指定内部 discovery 地址。

## 基础设施与排障

`deploy/infrastructure/` 使用单独的基础设施配置，管理 PostgreSQL、Redis、MinIO 和 Keycloak profiles。Redis 仅供容器网络访问，使用 `OPENAGENT_REDIS_PASSWORD` 启动。切换前执行 `BGSAVE` 并确认备份完成，在同一维护窗口同步 Engine、Router、预览和其他 Redis 客户端的连接配置。预览使用 `openagent-preview-redis` 网络，运行 `scripts/preview.sh up` 时从当前环境取得 `OPENAGENT_REDIS_PASSWORD`。动态 Engine 注册只接受 `RouterSettings:ServiceDiscovery:AllowedHosts` 或 `AllowedNetworks` 中的目标。启用 Keycloak profile 时需提供 `OPENAGENT_KEYCLOAK_ADMIN_PASSWORD`。已有管理员账号仍按 IdP 的凭据管理流程轮换。

Nginx 的 Engine 公共端口将 `/api/v1/agent/chat` 及其子路径交给 Router 做执行授权。文件分享及服务间接口继续使用 Engine 路径。上线时核对实际允许的入口，确认其中没有绕过 Nginx 的公共 Engine 端口，并用同一身份验证 Router 与 Engine 公共入口的允许、拒绝和文件分享行为。

### 审计 Collector 与故障补传

`deploy/openagent/audit-collector.compose.yml` 可在应用主机单独启动 Collector。配置 `OPENAGENT_AUDIT_GATEWAY_ENDPOINT` 为原网关基地址和端口，`OPENAGENT_AUDIT_GATEWAY_AUTHORIZATION` 为原网关完整授权头，`OPENAGENT_AUDIT_QUEUE_DIR` 为同一主机上的持久目录。队列内容尚未经网关脱敏。切换前确认磁盘容量、可接受的断网窗口和保留期，目录限定 Collector UID `10001` 可读写，目录权限设为 `0700`。

用 `docker compose --env-file <collector-env> -f audit-collector.compose.yml up -d` 启动后，在 Engine 和 Router 共同环境文件配置 `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT=http://audit-collector:4318` 和 `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf`。原网关授权头只放在 Collector 的环境配置。若旧配置通过 `OTEL_EXPORTER_OTLP_ENDPOINT` 或 `OpenTelemetry__OtlpEndpoint` 指向审计网关，移除该共享设置，并为其他信号单独指定各自的端点。切换后逐项核对审计会话、工具记录与 Auto 路由。

抓取应用 `openagent_trace_export_failures_total` 和 Collector 内网 `8888` 的队列容量、占用和发送失败指标。队列上限为 10000 个请求。演练时在网关离线期间生成带工具调用的轮次，重启 Collector，再恢复网关并核对积压记录。回退时将应用 traces 专用端点和授权头恢复到原网关，保留 Collector 队列目录，待核对积压状态后再停用 Collector。
MinIO 镜像源按原基础设施 Compose 中的说明配置；应用启动会执行待应用的 EF 迁移。
MinIO 启用 TLS 后健康检查与 `minio-init` 建桶仍然可用，TLS 回退不校验证书；容器日志已限制大小。
健康检查命令必须自带超时且总耗时要短于 Docker 的 `timeout`：被超时强杀的 exec 在部分 Docker 版本下会残留 `/run/containerd` 下的文件并耗尽 `/run` 的 inode，表现为全机健康检查失败、容器无法重建（上游 [moby/moby#48908](https://github.com/moby/moby/issues/48908) 未修复）。出现该症状时先用 `df -i /run` 和 `/run/containerd` 下的文件数确认。
完整变量与默认值见 [环境变量指南](environment-variables.md)，认证见 [Keycloak](../integrations/keycloak.md)，
遥测见 [可观测性](../overview/Observability.md)，OpenCode 的原生工具与版本验证见 [运行时](../integrations/opencode-runtime.md)。

## 可选的单机定时会话

在一台 Linux 调度机使用 systemd 模板和 curl 7.82+，通过 HTTPS 调用现有聊天 API。每个实例使用独立的低权限服务账号，建议只执行只读任务。不要使用个人登录令牌。

以 daily 为例，将 `deploy/openagent/systemd/openagent-chat@.*` 放到 `/etc/systemd/system/`。在仅 root 可读的 `/etc/openagent/schedules/` 准备以下文件（权限 0600）。

- `daily.env` 写入 `OPENAGENT_CHAT_URL=https://实际域名/api/v1/agent/chat`。
- `daily.header` 写入一行该部署支持的服务认证请求头。
- `daily.json` 写入 `{"message":"汇总昨日数据","context":{"agentId":"default","clientType":"System"}}`。默认每次新建会话，结果从服务账号会话历史读取，响应正文不进日志。

运行 `systemctl daemon-reload` 和 `systemctl enable --now openagent-chat@daily.timer`。默认上海时间每天 9 点，同名服务未结束时跳过，停机错过多次恢复后最多补一次。用 `systemctl edit openagent-chat@daily.timer` 覆盖时间，在 [Timer] 下先写空的 `OnCalendar=` 再写新规则。用 `journalctl -u openagent-chat@daily.service` 排查，用 `systemctl disable --now openagent-chat@daily.timer` 停止后续触发。失败不自动重试，超时后先查执行结果。默认只对单机同一实例防重。

### 每日任务跨机去重

同一任务的所有调度机在 header 文件中额外加入一行 `X-OpenAgent-Daily-Task: daily`，使用相同名称、租户和服务账号，经启用共享 Redis 的新版 Router 调用 POST /api/v1/agent/chat。不要直连 Engine，不要与 Idempotency-Key 或流式请求混用。先升级全部 Router，再启用多机触发。

按 Router 收到请求时的北京时间自然日计，每天同一任务只允许一次转发尝试。重复返回 409，无法取得共享 Redis 占位时返回 503。下游失败或超时也保留当日占位，不重放结果。Redis 丢失数据或键被提前淘汰会失去去重保护。跨日补跑可能占用当天名额，不适用于每天需要多次执行的同名任务。
