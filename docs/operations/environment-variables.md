# 环境变量指南

本文件是 OpenAgent 环境变量的唯一事实源：覆盖 Engine.Host、Router 两个宿主实际读取的全部配置环境变量、按服务加载的 Compose 环境文件，以及不同场景的最小配置集。部署流程本身见 [部署指南](deployment.md)。

## 1. 配置加载规则

两个宿主均使用 `WebApplication.CreateBuilder` 默认配置管线（`Backend/src/OpenAgent.Engine.Host/Program.cs`、`Backend/src/OpenAgent.Router/Program.cs`），**没有应用级环境变量前缀**：

- 优先级从低到高：`appsettings.json` → `appsettings.{Environment}.json` → User Secrets（仅 Development）→ **全部环境变量** → 命令令行。
- 环境变量用双下划线 `__` 表示配置层级，等价于 `:`。例如 `Authentication__Mode` 覆盖 `appsettings.json` 的 `Authentication:Mode`。数组用 `节__键__0`、`节__键__1` 形式。
- 不存在 `OPENAGENT__SECTION__KEY` 之类的应用前缀；`deploy/` 中应用参数直接填写原生变量，Nginx 模板变量单独放在入口配置（见第 6 节）。

少数变量绕过 IConfiguration 直读：`OTEL_EXPORTER_OTLP_ENDPOINT`（OTLP 回退地址）、`ASPNETCORE_URLS` / `ASPNETCORE_HTTP_PORTS`（心跳端口探测）、`PATH` / `PATHEXT` 等（OpenCode 子进程可执行解析与最小环境透传）。

## 2. 场景速查

| 场景 | 需要设置的环境变量 |
|---|---|
| 本地裸机开发（`dotnet run`） | **零配置**。Development 配置默认 Basic 匿名登录、连接本机 PostgreSQL（`localhost:5432`，账号 openagent/openagent）。前置条件：本机可用的 PostgreSQL 与 `opencode` 可执行；否则见第 5.2 / 5.6 节覆盖 |
| 本地 Docker 全栈 | 运行 `scripts/deploy.sh init`，填写 Engine 连接/凭据及共享运行配置；当前 dev 部署选择 Production + JWT/Keycloak |
| 内网/生产部署 | 填写应用共享与各服务 `.env`；端口和运行参数可配置，项目/网络/镜像名称固定，见第 6 节 |
| 启用代码执行 | 平台无独立沙箱：经 `OpenCode__AllowedNativeTools__0..n` 放行 OpenCode 原生工具（如 `read`/`edit`/`write`/`bash`），见第 5.6 节与 [OpenCode 运行时](../integrations/opencode-runtime.md) |
| 外接 S3/MinIO | `deploy/openagent/engine/.env` 中的 `FileAssets__ObjectStorage__ServiceUrl`、`BucketName`、`AccessKey`、`SecretKey` |
| 接入日志中心 | `.env` 设置 `OPENAGENT_OTLP_ENDPOINT`（OTLP gRPC/HTTP 地址）；规则见 [可观测性](../overview/Observability.md) |
| 自签证书内网 | `OPENAGENT_ALLOW_INSECURE_TLS=true`（逃生门，默认关闭；详见第 5.12 节） |

## 3. 启用 Keycloak（JwtBearer）

Engine 与 Router 共用同一套认证（都经 `AddAgentHost` 组合，`Backend/src/OpenAgent.Engine/Hosting/ServiceCollectionExtensions.cs`），**两个服务的变量必须设置一致**；应用 Compose 已把同一组 `Authentication__*` 同时注入 engine 与 router。

### 3.1 需要改动的变量

以下参数直接填写在 `deploy/openagent/.env`，Engine / Router 共用，不经过包装变量。

| 原生变量 | 要求 | 默认来源与示例部署值 | 说明 |
|---|---|---|---|
| `Authentication__Mode` | 部署选择 | 应用默认 Basic；本部署示例显式 JwtBearer | 选择认证模式 |
| `Authentication__Authority` | JWT 必填 | 应用为空；部署文件直接填写完整 Realm URL | OIDC 签发方 |
| `Authentication__Audience` | JWT 必填 | openagent-api | API 受众 |
| `Authentication__MetadataAddress` | 可选 | 默认根据 Authority 发现；仅内部地址不同才填写 | 服务端发现地址，与公开 Issuer 分开配置 |
| `Authentication__RequireHttpsMetadata` | 可选 | 默认 true | 生产 metadata 必须 HTTPS |
| `Authentication__ClockSkewSeconds` | 可选 | 默认 60（0..300） | JWT 时钟容差 |

**校验规则**（`Backend/src/OpenAgent.Engine/Hosting/Authentication/AgentAuthenticationOptionsValidator.cs`，启动即校验、失败拒绝启动）：

- JWT 启动时校验 `Authority` 和 `Audience`；
- Authority 必须是绝对 HTTP(S) URI；`RequireHttpsMetadata=true` 时 Authority 必须 HTTPS；
- `RequireHttpsMetadata=false` 仅允许 Development 环境 + localhost Authority（本地 Docker 联调可用；生产置 false 会启动失败）；
- 非 Development 环境 `MetadataAddress` 必须 HTTPS。

### 3.2 Keycloak 侧需要准备

基础设施 Compose（`deploy/infrastructure/docker-compose.yml`）首次启动自动导入 Realm（`deploy/infrastructure/keycloak/openagent-realm.json`）：Realm `openagent`、公开 OIDC Client `openagent-chat`（Authorization Code + PKCE）、audience mapper（把 `openagent-api` 写入 access token）、`tenant_id`/`roles` claim mapper。**由管理员维护单值用户属性 `tenant_id`**，用户不可自行编辑。组织成员资格不会自动产生租户声明。已有 Realm 需单独更新映射器。完整步骤见 [Keycloak 本地认证集成](../integrations/keycloak.md)。

### 3.3 最小配置示例

裸机 / 非 Compose 环境（Engine 与 Router 都要设）：

```dotenv
ASPNETCORE_ENVIRONMENT=Production
Authentication__Mode=JwtBearer
Authentication__Authority=https://keycloak.example.com/realms/openagent
Authentication__Audience=openagent-api
Authentication__RequireHttpsMetadata=true
```


Chat 的登录配置见第 7 节。

## 4. Basic 认证（应用默认，可按部署显式启用）

Basic 使用账号密码登录，内置双账号 `admin` / `test`（默认密码与用户名相同），任意环境可用，不区分 Development 与 Production，Engine 与 Router 共用（`Backend/src/OpenAgent.Engine/Hosting/Authentication/BasicCredentials.cs`）。设置 `Authentication__BasicPassword` 后两个账号共用该密码，覆盖内置密码（固定时间比较）；租户默认 `development`。

| 环境变量 | 默认 | 说明 |
|---|---|---|
| `Authentication__Mode=Basic` | 应用默认 | 任意环境可用，无需 Development |
| `Authentication__BasicPassword` | 空 | 可选；设置后覆盖内置双账号密码（`admin` 与 `test` 共用该密码） |
| `Authentication__BasicTenantId` | `development` | Basic 登录租户；Engine 与 Router 必须一致 |
| `Authentication__AllowDevelopmentAnonymous` | 默认 false；Development 可另行覆盖 | `true` 时无凭据请求认证为 `development-user`；`false` 时必须带 Basic 头 |
| `Authentication__DevelopmentUserId` / `__DevelopmentTenantId` | `development-user` / `development` | 匿名身份与租户 |

正式 Compose 将 `Authentication__Mode` 注入 Chat 的 `OPENAGENT_CHAT_AUTH_MODE`，不向 Chat 注入后端密码。独立运行 Chat 时显式配置 `OPENAGENT_CHAT_AUTH_MODE=Basic` 或 `JwtBearer`。只有 JwtBearer 需要 OIDC 参数。

## 5. .NET 配置环境变量参考

以下变量对 Engine.Host（E）、Router（R）生效，未标注则适用于 E+R。默认值指当前 `appsettings.json` / 选项类的生效值。

### 5.1 ASP.NET Core 宿主

| 变量 | 适用 | 默认 | 作用 / 缺失影响 |
|---|---|---|---|
| `ASPNETCORE_ENVIRONMENT` | E/R | `Production`（应用 Compose 同为 `Production`；预览栈用 `Development`） | 选择 appsettings 覆盖文件；门控管理端点、Swagger。Basic 认证与启动迁移（`Database__ApplyMigrationsOnStartup`）在任意环境均按开关生效 |
| `ASPNETCORE_URLS` | E/R | 镜像 Dockerfile 固定：engine `http://+:5208`、router `http://+:5001` | Kestrel 绑定；也用于心跳端口探测 |
| `ASPNETCORE_HTTP_PORTS` | E | — | 心跳端口探测优先于此变量 |
| `DOTNET_ENVIRONMENT` | E/R | — | `ASPNETCORE_ENVIRONMENT` 缺失时的回退 |
| `AllowedHosts` | E/R | `*` | 主机过滤 |
| `Cors__AllowedOrigins__0..n` | E/R | `*` | 默认允许任意来源、方法和请求头；主/预览 Compose 不覆盖。通配模式不启用跨域 Cookie，支持 Authorization 头；如需白名单，用完整来源地址替换 `*`（协议、主机、端口，无路径和末尾斜杠），白名单来源沿用允许 credentials 的行为 |

### 5.2 数据库与存储（Engine）

实现：`Backend/src/OpenAgent.Framework/ServiceCollectionExtensions.cs`。

| 变量 | 默认 | 必填 | 作用 / 缺失影响 |
|---|---|---|---|
| `ConnectionStrings__OpenAgentDatabase` | json 兜底 `Host=localhost;...;Password=openagent` | 生产必填 | EF Core / Npgsql 主库连接串。配置源完全没有该键时启动抛异常；不覆盖默认值则连本机库 |
| `Storage__Provider` | `PostgreSql` | 否 | 目前仅支持 PostgreSql，其他值启动抛 `NotSupportedException` |
| `Storage__ConnectionStringName` | `OpenAgentDatabase` | 否 | 使用哪个连接串键 |
| `Database__ApplyMigrationsOnStartup` | `false`（应用 Compose `true`） | 否 | **仅 Development 生效**，启动时执行 EF 迁移 |

### 5.3 Redis 与缓存

| 变量 | 适用 | 默认 | 作用 / 缺失影响 |
|---|---|---|---|
| `ConnectionStrings__Redis` | E/R | 空（Development json 置空） | 否。Engine 缺失时降级：无会话热缓存、引擎注册表孤岛模式（Router 发现不到）、DataProtection 密钥不落 Redis；Router 缺失时回退静态路由表与内存缓存 |
| `ConversationCache__Enabled` | E | `true`（Development json `false`） | 会话 Redis 写穿缓存开关 |
| `ConversationCache__TimeToLiveMinutes` | E | `30` | 缓存 TTL（分钟） |
| `ConversationCache__ConnectionString` | E | 空 | 专用缓存连接串，优先于 `ConnectionStrings__Redis` |
| `ConfigurationStore__RedisCacheTtlSeconds` | E | `300` | Agent/LLM 配置的 Redis 缓存 TTL |

Redis 行为细节见 [Redis 集成](../overview/DataOwnership.md#redis-键与生命周期)。

### 5.4 认证（Engine 与 Router 共用）

主认证模式和配置见第 3、4 节。Basic 与 JwtBearer 均默认支持[第三方 API Key](../modules/security.md#第三方-api-key-模式)，无需额外环境变量。升级前请核查已启用的密钥。

### 5.5 授权（Engine 能力域）

| 变量 | 默认 | 作用 / 缺失影响 |
|---|---|---|
| `OPENAGENT_INITIAL_ADMIN_USERNAME` | Engine 专用，默认留空 | 可指定初始管理员登录名，非空即关闭首登自动授权。详见[管理员初始化](../modules/security.md#平台用户角色与-agent-可见性) |
| `Authorization__Mode` | 已移除 | Engine 统一执行平台授权。旧值 `Claims`、`Platform` 和 `AllowAll` 均不再切换策略，可以删除该环境变量。见 [权限文档](../modules/security.md) |

已认证用户访问 `/api/v1/agent`、`/api/v1/admin` 必须携带 `tenant_id`（或 `tid`）claim，缺失即 403；与 `X-Tenant-Id` 头冲突也 403。

### 5.6 OpenCode / ACP 运行时（Engine）

实现：`Backend/src/OpenAgent.Runtime/OpenCode/OpenCodeOptions.cs`、`OpenCodeProcess.cs`；注册 `Backend/src/OpenAgent.Runtime/RuntimeServiceExtensions.cs`。

| 变量 | 默认 | 作用 / 缺失影响 |
|---|---|---|
| `OpenCode__Executable` | `opencode`（容器镜像内嵌绝对路径） | 可执行名或绝对路径。找不到时**启动正常、首次聊天抛错**（DependencyUnavailable）；显式路径不存在为配置错误 |
| `OpenCode__Arguments__0..n` | `["acp"]` | 子进程参数 |
| `OpenCode__WorkspaceRoot` | `%TEMP%\openagent-acp` | ACP 会话工作区根，必须绝对路径，否则启动校验失败 |
| `OpenCode__SessionStateRoot` | `%LOCALAPPDATA%\openagent\sessions`（镜像 `/home/app/openagent-sessions`） | 已提交原生会话状态根目录，必须绝对路径，否则启动校验失败；应挂持久卷 |
| `OpenCode__RequestTimeoutSeconds` | `30` | 单 JSON-RPC 请求超时（1..3600） |
| `OpenCode__TurnTimeoutSeconds` | `1800` | 单轮对话超时（1..86400） |
| `OpenCode__MaxConcurrentTurns` | `8`（1..128） | 全局并发轮次上限，适用于独占和共享模式 |
| `OpenCode__MaxPromptCharacters` | `2097152` | 提示词长度上限 |
| `OpenCode__LogUsageUpdates` | `false` | usage_update 事件日志开关 |
| `OpenCode__KeepAliveSeconds` | `300`（0..86400） | 独占和共享进程的空闲保活窗口，设为 0 时空闲进程立即进入回收 |
| `OpenCode__MaxKeptProcesses` | `16`（1..128） | 独占模式的空闲进程池上限，池满时淘汰最久未用的实例 |
| `OpenCode__SharedSessionsPerProcess` | `1`（1..32） | 共享实例的并发会话上限，设为 1 使用独占模式 |
| `OpenCode__MaxSharedProcesses` | `4`（1..128） | 每个 Engine 的共享 OpenCode 实例总数上限 |
| `OpenCode__MaxSessionsPerProcess` | `64` | 单进程会话数上限 |
| `OpenCode__SessionStateRetentionDays` | `14`（0..3650） | 已提交原生会话状态的保留天数，自最后一次成功提交起算，超期且无进程在用即回收；0 表示不按时间回收，大于 0 时必须长于 `KeepAliveSeconds` |
| `OpenCode__AllowedNativeTools__0..n` | 空（Development json：`read,edit,write,bash`） | 放行给模型的 OpenCode 原生工具名。平台已无独立代码执行沙箱：需要模型执行代码时须在此放行（如 `bash`），放行即把对应主机读写/执行面交给 harness 进程 |
| `OpenCode__CpuQuotaCores` | `0`（0..64） | #349 单任务 CPU 配额（核数）：超额先限速，任务在额度内继续执行；仅 Linux cgroup v2 委托可写时生效，探测失败降级关闭 |
| `OpenCode__MemoryLimitMegabytes` | `0`（0..1048576） | #349 单任务内存上限（MB）：超限终止该进程树并归因到当轮（错误码 8204）；大于 0 时共享进程池自动禁用 |
| `OpenCode__CgroupRoot` | 空（按 `/proc/self/cgroup` 自动定位） | #349 可选的 cgroup v2 委托根目录（绝对路径）；须由运维委托给服务账户可写 |

宿主会向 OpenCode 子进程白名单透传 `NODE_TLS_REJECT_UNAUTHORIZED`、`NODE_EXTRA_CA_CERTS`（自签模型端点场景）及 `PATH`/`PATHEXT`/`COMSPEC`/`SystemRoot`/`WINDIR`，以及宿主显式设置的 `BUN_JSC_*`（JavaScriptCore 运行时参数，见下方「降低单进程内存」）。`OPENAGENT_MODEL_API_KEY`、`OPENCODE_CONFIG_CONTENT` 等由代码注入子进程，不是用户配置项。详见 [OpenCode 运行时](../integrations/opencode-runtime.md)。

**独占模式内存基线（1.19.3）。** OpenCode 1.19.3 每个进程空闲约 0.5 GB，首轮约 0.6 GB，建会话期间短暂可到 0.75 GB。Engine 自身约 0.3 GB。默认独占模式按 `MaxConcurrentTurns + MaxKeptProcesses`（8 + 16）估算实例数。容器起始预算可取 `0.5 GB + 0.55 GB × (MaxConcurrentTurns + MaxKeptProcesses)`，再留约 25% 余量。2026-11-30 的 16 GB 主机实测中，Engine 容器限额 9.5 GiB，8 并发新会话持续 90 秒。空闲上限 16 时发生 7 次 OOM，成功 36/40；上限 8 时成功 105/105，容器峰值 7.6 GB；上限 4 时成功 128/128，容器峰值 5.9 GB。空闲上限仍为 16 时，把保活缩短到 60 秒或 120 秒，两组各发生 6 次 OOM。混用共享与独占模式时，两类实例的内存都纳入预算，按共享池的会话密度和实际负载校准。详见 [共享 ACP 进程](../integrations/opencode-runtime.md#共享-acp-进程)。

2.4.3 的单会话容器峰值对照见 [OpenCode 运行时](../integrations/opencode-runtime.md#配置与启动)。旧版预算公式适用于 1.19.3 的实测负载，2.x 的容量按实际 Engine 容器峰值和响应时间重新校准。

**降低单进程内存（可选）。** 显式设置在 Engine 环境中的 `BUN_JSC_*` 参数会透传给 OpenCode，并参与独占与共享进程的启动身份。使用随仓库提供的 Compose 部署时，可将变量设在 `deploy/openagent/engine/.env`。OpenCode 1.19.3 使用 Bun。2026-11-30 的 WSL2 独占模式对照中，21 轮后空闲进程 RSS 为 526 MB，设置 `BUN_JSC_useDFGJIT=0` 后为 473 MB（约 −10%，追问 p50 接近基线）。设置 `BUN_JSC_useJIT=0` 后为 326 MB（约 −38%），冷启动整轮从 3.9 秒升至 7.1 秒，追问 p50 从 1.41 秒升至 1.63 秒。共享进程可同时使用这些参数，实际收益取决于 OpenCode 版本、并发与负载。升级运行时后重新测量。原对照中 `BUN_JSC_forceRAMSize`、`BUN_JSC_gcMaxHeapSize` 和 `BUN_GC_TIMER_INTERVAL` 等选项的变化在波动范围内。

进程内准入（`RuntimeAdmission`，Engine；队列满返回 429，详见 [OpenCode 运行时](../integrations/opencode-runtime.md#n03并发准入排队与取消)）：

| 变量 | 默认 | 作用 / 缺失影响 |
|---|---|---|
| `RuntimeAdmission__MaxConcurrentTurns` | `8`（1..128） | 整个进程同时执行的轮次上限；与 `OpenCode__MaxConcurrentTurns` 保持一致 |
| `RuntimeAdmission__MaxQueuedTurns` | `16`（0..4096） | 整个进程的等待队列上限，超出立即返回 429；0 表示不排队 |
| `RuntimeAdmission__MaxConcurrentPerTenant` | `8`（1..进程上限） | 单个租户同时执行的轮次上限；多租户部署可调低以保证公平 |
| `RuntimeAdmission__MaxQueuedPerTenant` | `16`（0..进程队列上限） | 单个租户的等待队列上限 |
| `RuntimeAdmission__MaxConcurrentPerUser` | `2`（≥1） | 同租户内单账号同时执行的轮次上限 |
| `RuntimeAdmission__MaxQueuedPerUser` | `4`（≥0） | 同租户内单账号等待上限，0 表示不排队 |
| `RuntimeAdmission__QueueTimeoutSeconds` | `120`（1..3600） | 排队最长等待时间，超时按错误收尾 |
| `RuntimeAdmission__ExecutionTimeoutSeconds` | `1800`（1..86400） | 从获准执行到持久化结束的时限，与所选 Runtime 的时限取较小值 |
| `RuntimeAdmission__RetryAfterSeconds` | `1`（1..3600） | 429 与排队超时提示的重试间隔（秒）；不自动重试 |
| `RuntimeAdmission__MemoryPressureHeadroomPercent` | `10`（1..50） | #349 整机内存压力阈值（可用余量百分比）：低于时新轮次排队等待（不 429、不终止在跑），压力解除自动放行；优先采样引擎 cgroup，兜底 /proc/meminfo |
| `RuntimeAdmission__MemoryPressureSamplingSeconds` | `2`（1..60） | #349 内存压力采样的缓存秒数 |

租户限额高于进程限额会导致启动校验失败。账号限额与前两级共同生效，各 Engine 进程独立计数。


### 5.7 文件资产 / 对象存储（Engine）

实现：`Backend/src/OpenAgent.Capabilities/Extensions/FileAssetServiceExtensions.cs` 等。

| 变量 | 默认 | 必填 | 作用 |
|---|---|---|---|
| `FileAssets__Enabled` | 生产 json `false` / Development json 与 Compose `true` | 否 | 上传、分享、内联图片总开关 |
| `FileAssets__ObjectStorage__BucketName` | `openagent-files` | Enabled 时非空必填 | S3 桶名 |
| `FileAssets__ObjectStorage__Region` | `us-east-1` | Enabled 时非空必填 | 区域（MinIO 任意非空） |
| `FileAssets__ObjectStorage__KeyPrefix` | `files` | 须安全路径段 | 对象键前缀 |
| `FileAssets__ObjectStorage__ServiceUrl` | `null` | 否 | 自建/MinIO 端点；`null` 走 AWS 默认端点与凭证链 |
| `FileAssets__ObjectStorage__ForcePathStyle` | `false` | 否 | MinIO 需 `true` |
| `FileAssets__ObjectStorage__AccessKey` / `__SecretKey` | `null` | 否，但**必须成对** | 静态凭证；缺省走 AWS 默认凭证链 |
| `FileAssets__Share__PublicBaseUrl` | `null` | 否 | 分享链接公网基地址 |
| `FileAssets__Share__TemporaryLifetimeSeconds` 等 4 个生命周期键 | `900` / `86400` / `2592000` / `259200` | 否（≤365 天） | 分享链接有效期 |
| `FileAssets__MaxFileSizeBytes` / `__MaxFileCount` | `104857600` / `10` | 否 | 单文件 100 MB、单次附件数上限 |
| `FileAssets__MaxFunctionReadBytes` | `131072` | 否 | 工具读文件字节上限 |
| `FileAssets__MaxInlineImageBytes` / `__MaxInlineImageCount` / `__InlineImageHistoryTurns` | `4194304` / `4` / `2` | 否 | 内联图片限额 |
| `LocalDevelopment__FileStorageRoot` | `%LOCALAPPDATA%\OpenAgent\objects` | 否 | 仅 Development 的本地对象存储根 |

详见 [文件资产](../integrations/file-assets.md)。

### 5.8 遥测与日志（E/R）

| 变量 | 默认 | 作用 / 缺失影响 |
|---|---|---|
| `OpenTelemetry__OtlpEndpoint` | 空 | OTLP 导出地址；空时回退 `OTEL_EXPORTER_OTLP_ENDPOINT`，两者都空则禁用 OTLP 导出（Prometheus `/metrics` 仍可用）；**设置了但非绝对 HTTP(S) URI → 启动抛异常** |
| `OpenTelemetry__ServiceName` | `openagent-engine` / `openagent-router` | OTel 资源名 |
| `OpenTelemetry__ServiceVersion` | `1.0.0`（Compose 注入构建版本） | OTel 资源版本 |
| `Serilog__MinimumLevel__Default` | `Information`（Development `Debug`） | 日志级别，任意 Serilog 节均可 env 覆盖（如 `Serilog__MinimumLevel__Override__Microsoft.AspNetCore=Debug`） |

### 5.9 LLM 与会话行为（Engine）

| 变量 | 默认 | 作用 |
|---|---|---|
| `ConversationStore__TitleTruncateLength` | `50` | 从首轮用户消息截取初始标题的最大字符数 |
| `AgentExecution__ToolCallTimeoutSeconds` | `300` | 工具调用超时 |
| `AgentExecution__ReadToolResultCharBudget` / `__DefaultToolResultCharBudget` | `80000` / `60000` | 工具结果字符预算 |

模型 Endpoint / ApiKey 本身存数据库（`LlmConfig`），**不是环境变量**；录入界面见管理端点。

### 5.10 心跳与停机（Engine）

| 变量 | 默认 | 作用 |
|---|---|---|
| `Heartbeat__IntervalSeconds` / `__RetryDelaySeconds` / `RegistryTtlSeconds` | `10` / `5` / `30` | 引擎注册心跳周期与 TTL |
| `Heartbeat__AdvertisedHost` / `__AdvertisedPort` | 机器名 / 自动探测（`ASPNETCORE_HTTP_PORTS`→`ASPNETCORE_URLS`→80） | 通告给 Router 的地址（Compose 设 `engine` / `5208`） |
| `Heartbeat__Intents__0..n` | `["chat"]` | 通告能力意图 |
| `Shutdown__TimeoutSeconds` | `30` | 优雅停机宽限 |

### 5.11 Router 专属

| 变量 | 默认 | 作用 |
|---|---|---|
| `RouterSettings__Routing__EngineEndpoint` | `http://localhost:5208`（Compose `http://engine:5208`） | 静态兜底的 Engine 地址 |
| `RouterSettings__Routing__RequestTimeoutSeconds` | `100` | 同步聊天转发空闲超时（秒），最小 16，独立于执行器的整轮时限 |
| `RouterSettings__Routing__StreamingIdleTimeoutSeconds` | `120` | 流式聊天转发空闲超时（秒），最小 16 |
| `RouterSettings__Routing__WorkflowEndpoint` | `http://localhost:5003` | workflow 意图路由目标 |
| `RouterSettings__Caching__MaxRequestBodyBytes` / `__MaxResponseBodyBytes` | `1048576` / `4194304` | 幂等/查询缓存体上限 |
| `RouterSettings__Caching__IdempotencyTtlSeconds` / `__IdempotencyPendingTtlSeconds` / `__QueryTtlSeconds` | `86400` / `120` / `300` | 缓存 TTL |
| `RouterSettings__RateLimiting__RequestsPerSecond` / `__BurstCapacity` / `__FailureMode` | `100` / `200` / `Local` | 令牌桶限流 |
| `RouterSettings__ServiceDiscovery__RefreshIntervalSeconds` / `__HeartbeatStaleAfterSeconds` / `__SnapshotMaxAgeSeconds` / `__RedisFailureMode` | `5` / `60` / `15` / `StaticOnly` | Redis 服务发现 |
| `RouterSettings__IntentRecognition__Enabled` / `__TimeoutMs` / `__MinimumConfidence` | `true` / `5000`/ `0.5` | 意图识别路由 |
| `RouterSettings__AgentProviders__DefaultProviderId` 等 | appsettings.json 提供 `self-engine` | Provider 注册表；结构无效时 Router 启动失败（默认配置已满足，一般无需 env） |

### 5.12 其他

| 变量 | 默认 | 作用 |
|---|---|---|
| `OPENAGENT_ALLOW_INSECURE_TLS` | `false` | 正式与预览 Compose 共用此开关。设为 `true` 会跳过 Engine、Router 和 Chat 服务端的出站证书校验，涉及 LLM、S3、MCP、RAG 及 Chat 访问的 OIDC 和 Router。浏览器仍校验证书。仅限受控环境临时使用，生产请安装内部 CA |
| `Secrets__{tenantId}__{name}` | 无 | 租户密钥的配置引用形式（`Backend/src/OpenAgent.Engine/Config/ConfigurationSecretResolver.cs`） |

## 6. Compose 部署配置

应用的共享 `.env` 位于 `deploy/openagent/`；Engine / Router / Chat 专用配置在各自的子目录，Nginx 配置在 `deploy/nginx/`。
不再使用顶层 `.env` 或数据库/S3的 `OPENAGENT_*` 别名，各文件直接填写原生变量。
项目/网络/镜像名称固定，可选项均注释；加载过程见 [部署指南](deployment.md)。

| 位置 | 主要配置 |
|---|---|
| `deploy/openagent/.env` | Production、Redis、客户端 ID、JWT/Keycloak、Issuer/discovery、Audience、Chat 公开地址与可选登录配置、Basic、CORS、OTLP 与服务版本 |
| `deploy/openagent/engine/.env` | 完整数据库连接串、迁移开关、S3 地址与凭据、文件资产、心跳；可选 bucket/region、分享基地址、Node TLS |
| `deploy/openagent/router/.env` | Engine 内部地址、意图识别超时；可选 Intern-Decision 密钥 |
| `deploy/openagent/chat/.env` | 可选。Chat 的私有配置和同名覆盖项 |
| `deploy/nginx/.env` | server name、入口端口、请求体上限、证书目录、维护模式目录 |

只有 Nginx 文件由脚本做证书预检时 source；应用文件仅由 Compose 解析，连接串的分号不经过 shell 执行。
含 `$` / `#` 的凭据应将整个值放在单引号内，避免 Compose 插值改变字面量。
`ASPNETCORE_URLS` 默认来自两个 Dockerfile 的 ENV（Engine 5208、Router 5001）；容器服务地址仍需显式指向 `engine` / `router`。
基础设施 Compose 与自身变量保持原样，使用单独的基础设施环境文件。


## 7. 前端连接

Chat 使用 8080 端口，Nginx 宿主机端口仍由 `deploy/nginx/.env` 中的 `OPENAGENT_CHAT_PORT` 指定。Compose 只向 Chat 传入所需变量，不传后端密码或连接字符串。浏览器通过 `GET /auth/session` 获取登录方式。

使用支持 Inline 的 Chat 镜像时，JwtBearer 可在私有 `chat/.env` 配置 `OPENAGENT_CHAT_LOGIN_MODE=Inline`。默认 Redirect 保留 Keycloak 跳转。Basic 禁止 Inline。站内登录要求部署私网 embedded v1 身份协议、受信 HTTPS、独立机密客户端和 `OPENAGENT_CHAT_OIDC_SCOPES=openid profile offline_access`。发行人须为无路径 HTTPS 源，`OPENAGENT_CHAT_EMBEDDED_BASE_URL` 可指定私网协议源。客户端 ID 同时作为直接访问令牌的受众。配置 Router 和 Engine 的受众、租户、角色策略并验证 /api/v1/agent/me。Inline 不触发自动跳转。

在 Chat 私有文件中设置 `OPENAGENT_CHAT_GRANT_KEY`（独立随机 32 字节的 Base64 编码）和 `OPENAGENT_CHAT_GRANT_DIRECTORY=/home/app/grants`。Compose 为一个实例挂载独占持久卷。重启后用户重新登录，进程使用加密记录继续关闭上游授权。观察关闭失败告警，切换登录模式、密钥或发行人前先停止新登录并排空记录。预览时通过 HTTPS 反向代理并指定 `PREVIEW_CHAT_ORIGIN`，只转发同源应用路由和三个站内 POST 路径 `/auth/inline/start`、`/auth/inline/continue`、`/auth/inline/cancel`，禁止转发身份服务。部署向导默认保留 Redirect。

支持角色准入的 Chat 版本可在 JwtBearer 模式下设置 `OPENAGENT_CHAT_OIDC_REQUIRED_ROLE`，例如 `staff`。默认留空。登录和续期时，Chat 要求签名有效的 JWT 访问令牌（类型 `at+jwt` 或 `application/at+jwt`），签发方匹配配置、受众包含客户端 ID、主体与 ID 令牌一致，且 `role` 中包含该角色（区分大小写）。角色缺失时拒绝建立或延续会话。角色变更在下一次换取令牌时生效。此设置只保护 Chat 会话，直接暴露的 API 仍需独立授权。Basic 模式下配置非空角色会阻止启动。部署前请确认 Chat 镜像已支持此设置，旧版会忽略它。

### Chat 环境变量及优先级

1. 在共享 `deploy/openagent/.env` 中设置 `Authentication__Mode`。JwtBearer 模式复用 `Authentication__Authority`，将旧 Chat 客户端 ID 迁到 `Authentication__ClientId`。
2. 共享文件中的 `OPENAGENT_CHAT_PUBLIC_ORIGIN` 与浏览器的 HTTPS 来源一致，包含非默认端口。主 Compose 通过 [chat.keys](../../deploy/openagent/chat.keys) 读取此项及可选的 OIDC 客户端密钥、作用域、退出提示、响应签发方校验、登录容量。若 `chat/.env` 也配置了其中某项，以专用文件为准。建议将 `OPENAGENT_CHAT_OIDC_CLIENT_SECRET` 放在专用文件中。即使写在共享文件中，Compose 也会在 Engine 和 Router 中清空该值。
3. 认证模式、公开 Issuer、客户端 ID、出站 TLS 开关和 `OPENAGENT_CHAT_OIDC_AUTO_LOGIN` 由共享配置直接传入，优先于专用文件。主 Compose 固定连接 `http://router:5001`，默认启用一次静默登录。预览从 `.env.preview` 读取同一组配置，公开地址按分配的端口生成，不加载主实例的 `chat/.env`。

独立开发保留 Chat 仓库的 `.env.local`。独立运行时使用 `OPENAGENT_CHAT_AUTH_MODE` 和 `OPENAGENT_CHAT_OIDC_ISSUER`，本地证书使用 `OPENAGENT_CHAT_TLS_CERT` 与 `OPENAGENT_CHAT_TLS_KEY`。

## 8. 必填与缺失影响总览

| 变量 | 适用场景 | 缺失 / 非法后果 |
|---|---|---|
| `Authentication__Authority` / `__Audience` | `Mode=JwtBearer`（可选启用） | Engine 与 Router **启动失败**；生产 json 两者为空，必须经 `.env` 或直接环境变量提供 |
| `Authentication__Mode=Basic` 且 `__BasicTenantId` 为空 | `Mode=Basic` | 启动失败（Basic 登录租户不能为空；内置双账号始终可用） |
| `RequireHttpsMetadata=false` 且（非 Development 或 Authority 非 localhost） | 本地 HTTP 联调外 | 启动失败 |
| `ConnectionStrings__OpenAgentDatabase` | Engine | 键完全缺失 → 启动异常；保留默认值 → 只连本机库（生产不可用） |
| `FileAssets__ObjectStorage__*` | `FileAssets__Enabled=true` | 桶名/区域为空或凭证不成对 → 启动失败（默认值已满足） |
| `OpenTelemetry__OtlpEndpoint` | 可选 | 不设 → 禁用 OTLP 导出（可运行）；设了但 URI 非法 → 启动异常 |
| `OpenCode__Executable` / `PATH` 中的 opencode | 聊天功能 | 启动正常，**首次聊天报错**（DependencyUnavailable） |
| `ConnectionStrings__Redis` | 可选 | Engine/Router 降级运行（无会话缓存、静态路由、内存缓存） |
| 应用各 `.env` | Compose 部署 | `check` 只校验配置结构；实际连接、凭据与认证选项由服务启动校验，不再经顶层变量转译校验 |

## 9. 相关文档

- [部署指南](deployment.md)：Compose 启动、TLS 证书、数据卷与镜像更新流程
- [Keycloak 本地认证集成](../integrations/keycloak.md)：Realm 导入、用户与租户创建、验证命令
- [认证模块文档](../modules/security.md)：认证方案行为矩阵与源码索引
- [文件资产](../integrations/file-assets.md)、[OpenCode 运行时](../integrations/opencode-runtime.md)、[可观测性](../overview/Observability.md)

## 委托访问

[实例配置和灰度步骤](../integrations/delegated-access.md)说明 AgentAccess 的可选键。环境变量使用双下划线，例如 `AgentAccess__Delegates__0__Actor`。未启用的实例无需配置任何业务地址。
