# 部署指南

应用栈由 Engine（.NET 10 + OpenCode ACP）、Router 和服务端 Chat 组成。
基础设施配置与 Realm 保持不变。以下命令在 Linux、macOS 或 WSL 的仓库根目录执行。[可选环境文件](https://docs.docker.com/compose/how-tos/environment-variables/set-environment-variables/#additional-information)要求 Docker Compose >= 2.24。

## 配置与启动

### 直接使用 Docker Compose

先准备基础设施、证书及下表中的环境文件。首次部署将各目录的 `.env.example` 复制为同目录的 `.env`，限制为仅当前用户可读写。`chat/.env` 可省略。保留已有环境文件。

- 在 `deploy/openagent/.env` 统一填写 Redis 和认证配置。Engine、Router 和 Chat 共用认证模式、公开 Issuer、客户端 ID 和[出站 TLS 证书校验开关](environment-variables.md#512-其他)。仅在容器需要独立发现地址时填写 `Authentication__MetadataAddress`。
- 在 `engine/.env` 填写数据库及对象存储凭据，在共享 `.env` 填写浏览器使用的 HTTPS 源。详见[服务端 Chat](#服务端-chat)。
- 在 `deploy/nginx/.env` 核对主机、端口和证书目录。首次部署先启动 Nginx，让它创建 `openagent` 网络。

```bash
docker compose -f deploy/nginx/docker-compose.yml up -d --wait
```

### 更新正式版

OpenAgent 和 OpenAgent.Chat 分别发布正式版。确认三个 GHCR 镜像均有兼容的 `latest` 标签后，在仓库或部署包根目录运行以下命令。首次启动应用和后续升级使用同一条命令。

```bash
docker compose -f deploy/openagent/docker-compose.yml up -d --pull always --wait
```

这条命令拉取 Engine、Router 和 Chat 的正式镜像并更新业务容器，保留已有环境文件、网络、数据卷和独立 Nginx。发布标签本身不会重启服务器上的容器。升级前核对版本兼容性并备份数据库，默认启动时执行迁移。若版本要求修改配置或入口，先按对应发布说明处理。预览版不会更新 `latest`。

### 离线部署或指定配套版本

在线与离线使用相同的镜像名。部署脚本用 `--pull never` 只启动本地已有的镜像。若尚未发布正式版，先将指定版本的镜像在本地标记为主 Compose 中的完整 GHCR 名称和 `latest` 标签。需要从源码构建时见[镜像构建与 OpenCode](#镜像构建与-opencode)。

```bash
scripts/deploy.sh init   # 只补齐缺失的 .env，权限 0600
scripts/deploy.sh check  # 检查结构、证书和网络归属
scripts/deploy.sh all    # 先入口后应用，也可分别执行 nginx 或 app
```

`check` 不启动服务，数据库、S3 和 IdP 的连接与凭据还需通过实际读写和登录验证。业务升级期间可启用下文的前端维护页。在线更新时使用上面的 Compose 命令重新拉取正式镜像。

## 固定名称与环境文件

项目固定为 `openagent-nginx` / `openagent-app`；Nginx 管理 `openagent` 网络，应用以 external 方式加入。
Engine/Router 另加入既有 `openagent-infrastructure` 网络。项目和网络名称固定。
业务镜像使用 `ghcr.io/philfanzhou/` 下的 `openagent-engine:latest`、`openagent-router:latest` 和 `openagent.chat:latest`。
Nginx 的 [Compose](../../deploy/nginx/docker-compose.yml) 固定使用 `nginx:latest`，该标签对应的镜像会随上游发布变化。更新前记录现用镜像摘要，联网时执行
`docker compose -f deploy/nginx/docker-compose.yml pull nginx`。离线部署前，用 `docker image inspect nginx:latest` 确认目标主机已有该镜像。

| 示例文件（以 deploy/ 为根） | 对应 .env 的用途 |
|---|---|
| [openagent/.env.example](../../deploy/openagent/.env.example) | 共用环境、Redis、认证、遥测、Chat 公开地址与登录配置 |
| [openagent/engine/.env.example](../../deploy/openagent/engine/.env.example) | 数据库、对象存储、心跳、Node/OpenCode TLS |
| [openagent/router/.env.example](../../deploy/openagent/router/.env.example) | Engine 地址、意图识别超时和 Intern-Decision 密钥 |
| [openagent/chat/.env.example](../../deploy/openagent/chat/.env.example) | 可选的 Chat 私有配置，覆盖 [chat.keys](../../deploy/openagent/chat.keys) 中列出的同名项 |
| [nginx/.env.example](../../deploy/nginx/.env.example) | 入口主机、端口、模板变量、证书目录与维护模式目录 |

Engine 和 Router 先加载共享 `.env`，再加载各自的专用文件，Compose 会清空这两个容器的 Chat 客户端密钥。Chat 只从共享文件读取指定配置，详见[环境变量指南](environment-variables.md#7-前端连接)。
直接运行 Compose 时，避免在工作目录或 Shell 中设置同名变量。若根目录另有 `.env`，可进入 `deploy/openagent` 运行 `docker compose up -d --pull always --wait`。
Nginx 的 `.env` 同时供 Compose 配置端口、挂载和容器模板使用。
端口变量只控制宿主机发布端口；Nginx 容器内固定监听 Chat `8081`、Router `8082`、Engine `8083`，修改外部端口无需改模板。
原生服务值可包含连接串分号；含 `$`、`#` 的值用单引号包裹，不要用 shell source 应用文件。
修改运行配置后重新部署即可生效。数据库与 S3 密钥只注入 Engine。请勿在 Engine 或 Router 专用文件中覆盖共享的认证配置。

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
scripts/build-images.sh               # 构建 Engine、Router，复用本地 Chat 镜像，缺失时拉取
scripts/build-images.sh ./dist/images # 额外导出一个 openagent-images.tar
```

Engine 的 OpenCode 版本从 `Backend/opencode.version` 读取并经 `OPENCODE_VERSION` 构建参数传入，
保留平台版本 label。升级版本先修改锁文件，并运行 Engine Dockerfile 的 `runtime-tests` 真实进程门禁。
从 1.x 升到 2.x 前，在停写后备份 `OpenCode:SessionStateRoot`。使用同一状态卷的 Engine 应统一 OpenCode 大版本。2.x 可迁移旧版原生数据库，回退时使用升级前备份的原生状态。运行时检测到检查点由更高的大版本写入、平台检查点已推进或原生恢复被拒绝时，会回放平台历史重建会话。

### 服务端 Chat

主 Compose 直接启动 [OpenAgent.Chat](https://github.com/philfanzhou/OpenAgent.Chat)。在线部署、离线构建和预览统一使用 `ghcr.io/philfanzhou/openagent.chat:latest`（Linux amd64），ARM 主机需要 amd64 模拟支持。Nginx 固定转发至 `chat:8080`，Chat 通过 `http://router:5001` 访问 Router。浏览器只访问 Chat，凭据由服务端会话持有。

1. 在 `deploy/openagent/.env` 填写 `OPENAGENT_CHAT_PUBLIC_ORIGIN`，例如 `https://chat.example.com:8081`。包含对外非默认端口，不含路径。修改入口后同步更新此值。旧版 `chat/.env` 的同名项优先，改用共享配置时请删除该项。
2. Basic 模式无需 OIDC 配置。JwtBearer 模式下，浏览器和 Chat 容器均需能访问并信任共享配置中的公开 Issuer。在共享文件的 `Authentication__ClientId` 填写已注册的客户端 ID，按公开源登记登录回调 `/auth/callback` 和退出回调 `/`。以上例为准，SSO 客户端的退出回调地址（`post_logout_redirect_uri`）应填写 `https://chat.example.com:8081/`，保留非默认端口和末尾斜杠。
3. 从旧版本升级时，将旧 `OPENAGENT_CHAT_OIDC_CLIENT_ID` 的值迁到共享 `Authentication__ClientId`，确认三个服务使用同一客户端 ID。同步更新 Nginx 与应用，入口须指向 `chat:8080`。验证 Chat 的 `/health/live` 和实际登录。回滚需恢复配套的旧部署包和镜像。

Chat 会话存于单个进程，重启后需要重新建立会话。

主 Compose 和预览默认开启 OIDC 静默登录，在共享环境文件中设置 `OPENAGENT_CHAT_OIDC_AUTO_LOGIN=false` 可关闭。旧 `chat/.env` 中的自动登录开关仍不生效。首次打开且没有 Chat 会话时，浏览器向企业 SSO 发起一次 `prompt=none` 请求。企业会话有效且无需交互时直接进入工作台。若需要输入密码、验证码或授权，返回 Chat 登录页，用户点击企业登录后再跳转。主动退出后暂停自动登录。Basic 模式不受影响。

本地并行预览使用 `deploy/openagent/.env.preview`，沿用相同的认证键名，公开来源按端口生成。详见[本地预览](local-preview.md#并行预览实例)。
版本规则与发版步骤见[版本与发布](releases.md)。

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

### MinIO 探针超时与 /run 的 inode 占用

旧探针 `mc ready local` 在存储未就绪或协议不匹配时可能一直等待。部分 Docker 版本强制终止探针后会残留 `.pid` 文件，长期累积可耗尽 `/run` 的 inode，影响同机其他容器。见 [moby/moby#48908](https://github.com/moby/moby/issues/48908)。容器日志轮转只限制日志大小。

在 Docker 所在的 Linux 主机上执行以下只读检查。若修改了项目名，先用 `docker ps --filter label=com.docker.compose.service=minio` 确认容器名。检查结果可能包含内部地址，对外分享前请脱敏。

```bash
name=openagent-infrastructure-minio-1
df -i /run
df -h /run
docker inspect -f '{{json .Config.Healthcheck}}' "$name"
docker inspect -f '{{json .State.Health}}' "$name"
if id=$(docker inspect -f '{{.Id}}' "$name"); then
  dir="/run/containerd/io.containerd.runtime.v2.task/moby/$id"
  if sudo test -d "$dir"; then
    sudo df -i "$dir"
    sudo find "$dir" -maxdepth 1 -type f -name '*.pid' -printf . | wc -c
  else
    echo "未找到默认运行目录，请核对本机 containerd 的 state 路径"
  fi
fi
```

间隔一分钟复查。若 `IUse%` 接近 100%、该容器的 PID 文件持续增加，且探针日志反复出现 `Health check exceeded timeout`，符合这一故障特征。单次检查留有少量 PID 文件或收到 503 不能确认泄漏。若文件数稳定，请核实其他容器和实际占满的挂载点。不要手工清空运行中的 `/run/containerd` 目录。若 inode 已耗尽，先由主机运维恢复余量。

当前 MinIO 探针依次请求环回 HTTPS 和 HTTP，各自最多 1 秒，Docker 超时为 5 秒。只有请求完整结束且返回 200 才允许 `minio-init` 建桶。保留 TLS 兼容与日志轮转。Engine 和 Router 的 curl 探针在 2 秒后自行退出，Docker 超时为 3 秒。

更新业务栈不会变更独立的 MinIO 容器。[单纯重启](https://docs.docker.com/reference/cli/docker/compose/restart/)不会应用新探针。需更新时，先核对原项目名、镜像、环境文件、数据卷和备份，在维护窗口使用原有 Compose 参数[仅重建 MinIO](https://docs.docker.com/reference/cli/docker/compose/up/)。此时对象存储会短暂中断。下面的命令适用于默认项目、默认环境文件和本机已有镜像的部署。

```bash
docker compose -f deploy/infrastructure/docker-compose.yml --profile storage up -d --no-deps --pull never --force-recreate --wait minio
```

重建后重新获取容器 ID，复查探针、健康记录和 inode 趋势。镜像源见[基础设施配置](../../deploy/infrastructure/docker-compose.yml)。

完整变量与默认值见 [环境变量指南](environment-variables.md)，认证见 [Keycloak](../integrations/keycloak.md)，
遥测见 [可观测性](../overview/Observability.md)，OpenCode 的原生工具与版本验证见 [运行时](../integrations/opencode-runtime.md)。

## 可选的单机定时会话

在一台 Linux 调度机使用 systemd 模板和 curl 7.82+，通过 HTTPS 调用现有聊天 API。每个实例使用独立的低权限服务账号，建议只执行只读任务。不要使用个人登录令牌。

以 daily 为例，将 `deploy/openagent/systemd/openagent-chat@.*` 放到 `/etc/systemd/system/`。在仅 root 可读的 `/etc/openagent/schedules/` 准备以下文件（权限 0600）。

- `daily.env` 写入 `OPENAGENT_CHAT_URL=https://实际域名/api/v1/agent/chat`。
- `daily.header` 写入一行该部署支持的服务认证请求头。
- `daily.json` 写入 `{"message":"汇总昨日数据","context":{"agentId":"default"}}`。按服务账号的授权替换 agentId。受限服务账号不能传 clientType 等保留字段。模板请求跳过 Router 查询缓存，每次新建会话。响应正文不进日志，需要查看结果时请授予服务账号会话读取权限。

运行 `systemctl daemon-reload` 和 `systemctl enable --now openagent-chat@daily.timer`。默认上海时间每天 9 点，同名服务未结束时跳过，停机错过多次恢复后最多补一次。用 `systemctl edit openagent-chat@daily.timer` 覆盖时间，在 [Timer] 下先写空的 `OnCalendar=` 再写新规则。用 `journalctl -u openagent-chat@daily.service` 排查，用 `systemctl disable --now openagent-chat@daily.timer` 停止后续触发。失败不自动重试，超时后先查执行结果。默认只对单机同一实例防重。

### 每日任务跨机去重

同一任务的所有调度机在 header 文件中额外加入一行 `X-OpenAgent-Daily-Task: daily`，使用相同名称、租户和服务账号，经启用共享 Redis 的新版 Router 调用 POST /api/v1/agent/chat。不要直连 Engine，不要与 Idempotency-Key 或流式请求混用。先升级全部 Router，再启用多机触发。

按 Router 收到请求时的北京时间自然日计，每天同一任务只允许一次转发尝试。重复返回 409，无法取得共享 Redis 占位时返回 503。下游失败或超时也保留当日占位，不重放结果。Redis 丢失数据或键被提前淘汰会失去去重保护。跨日补跑可能占用当天名额，不适用于每天需要多次执行的同名任务。
