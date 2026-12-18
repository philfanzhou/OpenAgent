# 任务清单

从[稳定性计划](#openagent-稳定性修复计划2026-11-25)、[运行时跟进](#运行时跟进)或[独立任务](#保留的独立任务)进入。模块分工见[开发指南](../overview/DevelopmentGuide.md)。

历史记录按后端 `dev@5a4e0610`、前端 `main@b1f5006` 的提交历史核对。各项验证只覆盖注明的环境，未重新核对全部远端 PR、CI 或部署状态。

## 状态与分派规则

- `[x]` 表示已合并并有验收记录；`[ ]` 表示仍有工作。下列未完成任务默认状态为**待开发**、负责人为**未分配**，不能用已有 PR 代替分派或验收。
- 领取任务时在该项补充“负责人 / 状态（待开发、开发中、待评审、待验证、阻塞） / 实现 PR / 验收证据”；有阻塞需记录原因与依赖 ID。
- 每项独立 PR；写明拥有目录、共享文件、契约、验证和回退。公共 DTO、Host Program、项目/包引用、数据库模型/迁移及前端 app 由集成人协调。同一文件的迁移先合入共同基线。
- 后端范围以下以 `Backend/src/OpenAgent.*` 为根，前端以 [OpenAgent.Chat 的 src](https://github.com/philfanzhou/OpenAgent.Chat/tree/main/src) 为根。结构迁移保持协议和行为兼容；功能/schema 变化单独验收及制定回退方案。

## OpenAgent 稳定性修复计划（2026-11-25）

**实施范围仅限 11 月 24 日邮件《OpenAgent平台开发任务支持》及其两份 Markdown 附件明确提出的修复和验收项。** 条目编号采用详细版，首批顺序采用简要版的建议。每处改动对应到附件条目及其验收条件。关联 GitHub Issue 和 PR 用于核对当前状态、已合入内容及重叠范围。GitHub `dev` 核对基线为 `87319d1e`。当前修复在本地 worktree，等待推送确认。 [dev 基线](https://github.com/philfanzhou/OpenAgent/commit/87319d1e)

### 实施顺序

1. **首批先做第 2 项**。用本地 HTTP 和 OTLP 接收端建立审计回归测试，再补告警。第 3 项可先核对事件来源并确认去重规则。第 5 项可先做导出监测，本地补传演练通过后再安排测试环境切换。
2. **第二批补齐已知缺口**。优先复核第 4 项的 S3 故障路径和第 6、7 项与 PR #308 的分工。第 8、9、11、12、13 项按各自前置条件拆分交付。第 10 项先量化容量和恢复成本，清理策略另行确认。
3. **第 1 项先做适配器验证**。验证 Pi 的 ACP 与平台工具能力后再做产品接入。上线验收依赖第 2、3 项及第 4 项的归档故障隔离。

### 首批审计修复

| 附件项 | 状态与主责范围 | 实施与验收 |
|---|---|---|
| **2 · 轮次审计身份防回归** | 建议首做，待确认。Application/Observability、Application/Execution、Engine.Host 的续播端点及 Engine.Tests。`f22d7ec5` 已修复生产者 span 的导出，仍缺失败告警和真实导出验证。 [修复提交](https://github.com/philfanzhou/OpenAgent/commit/f22d7ec5) · [相关 Issue #267](https://github.com/philfanzhou/OpenAgent/issues/267) | 执行步骤见下文。复用生产宿主的 OTLP 注册与现有 HTTP 测试夹具。 |
| **3 · 原生工具和外部 MCP 审计** | 待确认平台工具去重规则。Application/Observability 与 Runtime 工具事件。现有 `OpenAgent` 工具源和 Engine 的订阅不匹配，待结束记录跨轮次共享。 [相关 Issue #278](https://github.com/philfanzhou/OpenAgent/issues/278) | 通过宿主已订阅的源导出，按轮次及调用 ID 配对和收尾。单测仅监听宿主实际订阅的源，并验证审计源均在宿主订阅列表内。实测原生、外部 MCP、平台工具、同 ID 并发轮次、取消和异常。校验孤立结果不生成记录，平台工具每次调用只显示一条，属性名与脱敏规则兼容审计网关。 |
| **5 · 审计导出告警与补传** | 待开发。Engine/Hosting、Collector 和部署配置。现有 PR #313 面向 `main`，涉及 OTLP 信号、认证和关联。 [相关 PR #313](https://github.com/philfanzhou/OpenAgent/pull/313) | 先验证 trace 导出失败的限频告警与计数，再配置持久队列、重试、容量与队列监控。使用 traces 专用端点，保留网关协议和认证契约。测试环境模拟网关离线、产生会话和工具记录、重启 Collector、恢复网关，逐条核对补传与归属。上线前确认数据目录访问权限、容量和保留期。同步清理无效环境变量和无来源订阅。回退时让 Engine 和 Router 重新直连原网关。 |

### 第 2 项实施与验收

1. 复用 `Backend/tests/OpenAgent.Engine.Tests/Hosting/OtlpLogExportIntegrationTests.cs` 的接收端和现有 SSE 测试夹具，用真实聊天 HTTP 路由、生产宿主的 tracing 注册和 fake runtime。解析收到的 OTLP traces，断言 `OpenAgent.ConversationRun` 来自 `OpenAgent.Engine`，携带会话和用户标签，与聊天 HTTP span 同属一个 TraceId，且该 HTTP span 是其直接父级。
2. 在测试工作区临时将生产者换回事故时的裸 `new Activity()`，确认上一步因为收不到有效的生产者 span 失败。撤回实验性改动后重新跑通。
3. 让 `Backend/src/OpenAgent.Application/Observability/AuditActivityEnrichment.cs` 的 `Publish` 报告身份写入结果。`RuntimeAgentExecutor` 仅在宿主配置了 traces 导出且写入失败时，记录有固定 EventId 的限频 Warning。验证健康轮次、未配置导出、无 Activity、裸 Activity 及连续失败，确认失败告警不影响聊天响应。实际导出由接收端测试判定。
4. 发真实工具桥请求，验证 `/runtime-tools` 的 HTTP span 有会话 ID 与工具名。为已通过归属校验的续播请求补会话标签，验证 `GET /api/v1/agent/conversations/{conversationId}/stream` 实际导出该标签。跨服务父子关系由第 11 项验收。
5. 运行 Application、Engine 的相关测试及架构门禁，记录命令、结果和反例。回退以本项 PR 为单位。涉及生产的审计与 Auto 检查在部署后单独记录。

### 其余任务与前置条件

| 附件项 | 状态与主责范围 | 实施与验收 |
|---|---|---|
| 1 · Pi 运行时 | 待调研。Runtime、Engine 的运行时配置和 Chat 选择入口。上线前完成第 2、3 项及第 4 项归档故障验收。 | 固定 Pi 和适配器版本，先验证握手、取消、续聊与工具桥。允许用户选择运行时，默认仍为 OpenCode。用同一套 Agent 验证两种运行时的聊天、工具、文件和审计，再验已有会话切换后保留会话 ID、历史及附件，且不重放历史工具。 |
| 4 · 自动归档故障隔离 | 部分合入。Capabilities/Files、Runtime 和 Engine.Tests。#320 已隔离部分保存和恢复失败，`FileExchangeContext.SaveOutputsAsync` 仍需验证对象存储写入故障与独立时间预算。 [PR #320](https://github.com/philfanzhou/OpenAgent/pull/320) | 用真实 S3 兼容存储注入写入失败、超时及恢复，验证 SSE 正常结束、正文持久化、失败附件无下载链接、显式发布明确失败且恢复后可重试。另验用户取消语义。 |
| 6 · ACL 数据不可用 | 待开发。Router/Security、Agent 列表和选择入口。PR #308 未涉及 Router 文件。 [Issue #265](https://github.com/philfanzhou/OpenAgent/issues/265) · [PR #308](https://github.com/philfanzhou/OpenAgent/pull/308) | 区分无 ACL、拒绝和读取故障。故障时使用有效快照，缺快照时明确返回 503。验证冷缓存、短暂故障、快照过期和撤权，核对列表、显式选择、Auto 候选与 fallback 的权限一致性。 |
| 7 · Engine 直连授权 | 待核对。部署入口、Router 与 Engine.Host。先复核 PR #308 的执行授权覆盖，以及生产允许直连的端点。 [Issue #265](https://github.com/philfanzhou/OpenAgent/issues/265) · [PR #308](https://github.com/philfanzhou/OpenAgent/pull/308) | 明确 Agent 授权规则由谁执行。用同一身份验证 Router 和获准的直连入口，允许与拒绝结果一致，文件分享和服务间接口继续可用。 |
| 8 · `intern-decision` 稳定与安全 | 待开发。Router/Providers、Agent 选择及部署配置。调整默认地址前先设置并验证目标环境的显式配置。 | 复用受控 HTTP handler，收敛超时，添加有界熔断，保护日志与授权候选。用本地假服务验证重定向、故障、恢复、超时与取消，验证 Auto 正常选路及故障时的授权回退。 |
| 9 · Router 容器降权 | 待开发。Router 镜像、生产与预览 Compose。第 13 项的 Router 子项归此交付。 | 验证非 root、能力移除、提权限制和只读根文件系统。按需配置可写路径，实测健康、转发、Auto 与 SSE。 |
| 10 · 文件容量与保留 | 先度量，待业务和运维确认保留及删除策略。Capabilities/Files、Framework 与对象存储。 [历史 Issue #185](https://github.com/philfanzhou/OpenAgent/issues/185) | 先量化新增量、占用量、恢复耗时和查询上限。规则确认后验证过期无引用文件可清理，已发布文件、有效分享及续聊素材仍可访问。 |
| 11 · 跨组件追踪关联 | 待验证。Router 转发、Engine.Host、Runtime 工具桥。先确认审计网关的归集规则，第 2 项负责续播会话标签。 [相关 Issue #267](https://github.com/philfanzhou/OpenAgent/issues/267) | 用 OTLP 记录实际父子关系再补上下文传播和追踪 ID 校验。真实链路验证 Router、Engine 和桥属于同一 trace，并发及连续轮次归属正确，现有审计标签兼容。 |
| 12 · Router 运行问题 | 待拆分。Router 限流、SSE 转发、实例隔离、Router 与 Engine 的角色解析。 | 分别验证各入口限流不影响正常轮询及上传，有心跳的 SSE 可完成，单次故障不误摘除实例，持续故障可隔离并恢复。角色规则先对照实际 IdP 声明，再验证两端对同一令牌的结果。 |
| 13 · Redis 与 Keycloak 配置 | 待安排维护窗口。基础设施 Compose。Router 降权归第 9 项，无效 OTLP 环境变量归第 5 项。 | 明确所有 Redis 客户端和备份恢复步骤，再统一切换认证、收紧网络暴露与注册表地址范围。Keycloak 管理员凭据由部署配置提供。切换后验证内部连接、路由、权限及 Auto。 |

### 验收记录

下表记录当前交付状态。上面的计划表保留邮件核对时的起点。

| 邮件条目 | 本地验证 | 待验收或待决定 |
|---|---|---|
| 1 · Pi | 真实适配器 0.1.8 通过建会、关闭、平台历史重放、图片输入、HTTP MCP 调用、流式正文和取消。真实 OpenCode 和 Pi 连接同一个回环模型，已验证在同一个 Engine 会话切换后保留历史及 Agent，旧工具调用未重复执行。试点镜像已本地构建并核对版本。 | 试点环境待验收实际模型、文件交付、压缩后续聊及审计结果。 |
| 2、3、5、11 · 审计 | 本地 OTLP 检查 Router 到 Engine 和对话轮次的父子关系、聊天、续播、原生工具、外部 MCP、工具桥和导出失败告警及计数。Collector 在网关离线时接收两条测试记录，重建后补传成功。 | 在真实审计台核对平台工具去重、脱敏和会话归集。Collector 切换前由运维确定队列容量与保留期。 |
| 4 · 自动归档 | 隔离 SeaweedFS 的真实 S3 拒绝写入时，SSE 正常结束且正文持久化，文件保持未关联。恢复写权限后存储对象读取成功。独立时限和调用者取消均有回归。 | 部署后随业务链路验收。 |
| 6、7、8、9、12、13 · Router 与部署 | ACL 快照和熔断由本地测试验证。Nginx、Router 和 Redis 容器用同一身份验证两个公开入口均执行 Agent ACL，分享仍可访问；另实测 Auto 和 SSE 转发。Router 实际转发测试覆盖空闲连接释放、心跳保活、31 MiB 上传、会话轮询及分类限流。容器 UID 非 0、有效 capabilities 为 0、禁止提权且根目录只读。Redis 拒绝未认证请求、接受认证 PING 且无宿主端口。 | 生产入口授权、实际 IdP 声明、决策服务合同、Redis 切换及 Keycloak 现有账号轮换，需要对应环境和维护窗口。 |
| 10 · 文件保留 | 25 个历史成品仅查询 8 个候选并读取 2 个对象。记录上传数量、字节数和恢复耗时。容量盘点查询已在 PostgreSQL 验证消息、有效分享、续聊、无引用成品和其他资产。 [容量与保留盘点](../database/tables/FileAssets.md#容量与保留盘点) | 实际存量占用由对象存储观测。删除对象需先确定保留期限、引用标准和清理规则。 |

每个 PR 记录负责人、基线、改动范围、本地验证命令、结果和回退方式。涉及 Engine、Runtime 或 Router 的发布在获准的环境执行附件附 A 的回归。发送一条含工具调用的消息，确认审计库收到新会话与工具记录并在审计台可见，再新建 Auto 会话验证实际路由。生产验收结果在发布后单独登记。 [部署与回退](../operations/deployment.md)

## 单任务资源隔离（#349）

- [ ] **RI01 CPU/内存限额与压力准入**（dev 已含 c105330d，待验收）。负责人：agent-5；基线 `dev@0aa57cd5`，分支 `feat/349-task-resource-isolation`。范围：错误码 `RuntimeMemoryLimitExceeded`(8204)/`RuntimeCpuTimeLimitExceeded`(8205) + `ExecutionFailureDescriptor` 文案与持久化链路；`IMemoryLoadSource`（Contracts）+ `SystemMemoryLoadSource`（cgroup 优先、/proc/meminfo 兜底、TTL 缓存）+ `TurnAdmission` 压力排队与放行清扫；`OpenCodeCgroupController`（Runtime，cpu.max/memory.max/memory.events，1s OOM 监控、终止并归因）；`AcpProcess.Kill/Id`；`MemoryLimitMegabytes>0` 禁用共享池；Engine Dockerfile `runtime-cgroup-tests` 目标。设计取舍：CPU 时限复用既有轮次 deadline（新 8205 文案对齐 Issue 原文，8203 保留为 Host 准入时限）；共享池 OOM 连坐以"会话级隔离失败"表达。行为、配置与部署要求见 [OpenCode 运行时](../integrations/opencode-runtime.md#资源隔离349) 与 [部署指南](../operations/deployment.md#单任务-cpu内存资源隔离349)。
  验收证据：本机全量测试除 4 项已知环境失败（RuntimeBoundary/ContextOverflow/TurnAuditExport×2）外全绿；新增单测覆盖控制器（假文件系统）、采样/准入、错误码文案、共享池互斥与选项校验；架构门禁通过。
  待验收：Linux 委托环境真实 cgroup 用例（`OpenCodeCgroupLinuxTests`，本机 Windows 不可写自动 Skip）、真实 OOM 归因端到端与双用户干扰压测基线。

## 工具审批闭环（#334）

- [ ] **TA01 平台工具审批最小闭环**（dev 已含 da93dab4，待验收）。负责人：agent-3；基线 `dev@c6f8c730`，分支 `feat/334-tool-approvals`。承接 #282/#283：`send_email` 打通通用工具审批，A08 的最小子集。
  范围：`openagent.tool_approvals` 状态机（Pending→Approved/Denied/Timeout/Cancelled 单次迁移）与 EF 持久化（Contracts 接口 + Framework 落库 + 迁移 `20261201070618_AddToolApprovals`）；拦截点在 `RuntimePreparation` 工具回调（授权后、执行前），挂起等待经进程内 TCS + `AgentExecution:ToolApprovalTimeoutSeconds`（默认 300 秒，超时按拒绝）；`approval_requested`/`approval_resolved` SSE 事件经 `TurnEventMerge` 与驱动事件合并；决策端点 `POST /api/v1/agent/conversations/{conversationId}/approvals/{approvalId}/approve|deny`（+列表/详情，仅会话所有者）；启动清扫把残留 Pending 标 Timeout（#283 重启查证：状态与执行结果可查，进程内等待不续接）；`send_email`（Capabilities/Email，SMTP 未配置不可发现）与测试用第二示例工具验证复用。文档见 [审批模块](../modules/approvals.md) 与 [ToolApprovals 表](../database/tables/ToolApprovals.md)。
  验收证据：Application.Tests 13 项（状态机转移/并发决策/超时/取消/清扫 + 端到端未批准不执行、批准执行一次、重复决策零二次执行、参数变化需新审批）；Engine.Tests 端点矩阵 3 项 + 路由契约更新；Capabilities.Tests Email 6 项；架构门禁通过。
  待验收：真实 OpenCode 进程 + SMTP 环境联调、前端审批卡片（OpenAgent.Chat 独立仓另行处理）、ACP `session/request_permission` 原生工具路径（A08 完整形态）、跨实例审批接管与 RunGrant（不在本闭环）。

## MCP 透传服务器名

- [ ] **MCP01 名称规则与运行时归一**（本地实现，待验收）。负责人：zzyyu；基线 `dev@cbb39360`，分支 `fix/mcp-server-runtime-name`。起因：harness 用服务器名拼工具名并把 `[A-Za-z0-9_-]` 以外的字符换成 `_`，OpenCode 的 `permission` 放行通配却用原始名称，这类 server 连接成功但工具被默认 deny 静默过滤。
  范围：Contracts `McpServerName` 定义校验和归一规则；Runtime `AcpSessionMcp` 跳过保留名，为 OpenCode 中归一后同名的服务器分配唯一后缀，并在 ACP 注册和权限通配中保留名称大小写。管理 API 对不合规名称返回 400，前端新建时校验并提示。规则与存量名称查询见 [MCP 集成](../integrations/mcp-server.md#名称规则)。
  验收证据：名称校验、权限和入口测试通过。真实 OpenCode 用例覆盖大写名称、归一冲突及保留名，Pi ACP 平台工具桥与取消测试通过。存量查询通过隔离 PostgreSQL 验证。前端 `pnpm check` 通过。
  待验收：Linux 容器的 `runtime-tests`、存量不合规名称的处置（名称是主键，改名等于新建 server 并重新绑定 Agent）。

## 会话标题

- [ ] **CT01 接住运行时生成的会话标题**（本地实现，待验收）。负责人：zzyyu；基线 `dev@7a0d353f`，分支 `feat/session-title-from-runtime`。起因：标题此前只是首条用户消息前 50 字符的硬截断且永不更新，而 OpenCode 2.x 已在后台用模型生成标题并经 ACP `session_info_update` 推送，平台收到后丢弃。
  范围：Contracts 新增 `AgentStreamEventType.TitleUpdated` / `AgentStreamEvent.Title` 与 `IConversationStore.UpdateTitleAsync`；Runtime `AcpEventMapper` 映射带标题的 `InfoUpdate`；Application `RuntimePreparationScope` 暂存、`PlatformChatHistory` 在轮次提交成功后写入（不推进 Version）；Framework 三个存储实现（EF Core 写入后回填热副本）；Engine.Host SSE `title_updated`。无数据库迁移。行为与已知限制见[会话标题](../modules/conversation.md#会话标题)。
  验收证据：`dotnet build Backend/OpenAgent.sln` 非增量构建 0 错误、0 警告（与 `dev` 基线相同）；默认套件 1543 项通过、84 项门控跳过，架构门禁通过。真实 OpenCode 2.4.3（Windows + 本地确定性模型）全量套件：Engine.Tests 401 通过，Runtime.Tests 214 通过，失败的 25 项与未改动 `dev@7a0d353f` 的失败名单逐名一致（24 项为夹具清理时 `opencode.db-shm` / `.bun-*` 文件仍被占用的 `UnauthorizedAccessException`，1 项为 `ProviderTlsError_ClassifiesAsConnectionFailure` 轮次超时）。`SessionTitle_PushedByHarness_IsMappedToTitleUpdated` 在 2.4.3 与 1.19.3 上通过（1.19.3 断言不推送）。
  待验收：Linux 镜像 `runtime-tests` 回归；真实模型下首回合短回答的标题漏达率；EF Core `UpdateTitleAsync` 无数据库级自动测试；前端配套改动（收到 `title_updated` 后就地更新标题）已在本地工作区实现并通过 `pnpm check`（285 项测试及类型/生产构建），尚未提交；与草稿 PR #389 在 `AgentStreamEvent.cs` 等 9 个文件有重叠改动，`git merge-tree` 试合并无文本冲突，后合并的一方仍需复跑相关测试；兜底截断规则优化与手动重命名另行排期。

## Agent 默认模型与资源归属

- [ ] **AO01 Agent 默认模型、MCP/Skill 按 Agent 归属与权限过滤**（已提交到分支，待评审与验收）。负责人：zzyyu；后端基于 `origin/dev@d4dd10b8`、前端基于 OpenAgent.Chat 的 `origin/main@86f4768`，分支均为 `feat/agent-ownership-default-model`。起因：聊天切 Agent 不跟随模型；MCP/Skill 平铺全部条目，条目多后难以配置；无权限 Agent 的资源仍出现在设置页。
  范围：Contracts 的 `OpenCodeConfig.DefaultLlmProfileId`、`AgentSummary.DefaultLlmProfileId`、`McpServerConfig`/`SkillInstanceConfig` 的 `AgentIds`/`IsClassified` 与规则 `AgentOwnership`；Application `AgentRuntimeResolver` 的模型解析顺序（请求 → Agent 默认 → 内嵌模型）、`McpFeatureFactory` 与 `AgentSkillsProviderFactory` 改为租户目录加归属过滤；Engine `ResourceOwnership`（取代并删除 `McpProfileManagementService`）；Host 的 Agent/MCP/Skill/RAG 管理端点按权限过滤，新增 `PUT /mcp/{id}/agents`、`PUT /skills/{skillId}/agents`、`GET /rag/instances`；与 PC13（#394）合并，MCP 工具管理的受影响 Agent 与试用资格改按归属规则判定并做同样的权限过滤。无数据库迁移。行为见[资源归属](../modules/capabilities.md#资源归属mcp--skill)、[Agent 归属](../integrations/mcp-server.md#agent-归属)、[MCP 工具管理](../integrations/mcp-server.md#mcp-工具管理)与[管理端按 Agent 权限过滤](../modules/security.md#管理端按-agent-权限过滤)。
  验收证据：在 `origin/dev` 基线上 `dotnet build Backend/OpenAgent.sln` 0 警告 0 错误；全量测试 1630 通过 / 0 失败 / 88 项既有环境依赖跳过，架构门禁 23 项通过且未改白名单。新增测试：`ResourceOwnershipTests` 19 项、`ConfigurationEndpointTests.Ownership.cs` 5 项、`ConfigurationEndpointTests.Mcp.cs` 中工具管理与归属的集成 2 项、`McpFeatureFactoryTests` 与 `AgentSkillsProviderFactoryTests` 的归属用例、`AgentRuntimeResolverTests` 默认模型 3 项。前端在 `origin/main` 基线上 `pnpm check` 通过（360 项测试、类型检查与生产构建）。
  本地复验已覆盖默认模型保存与刷新、MCP 和 Skill 行内绑定与恢复通用、Agent 编辑器批量添加及同名 Skill 重传。后端测试 1664 项通过，81 项跳过。前端 370 项测试、类型检查和构建通过。旧绑定换算由自动化测试覆盖，待用升级前的 PostgreSQL 数据复核。
  未做：通用 RAG（RAG 仍内嵌在各 Agent 配置里，本次只做按 Agent 筛选和权限过滤，通用化需要租户级目录与存量迁移）；`enabledServerIds`/`enabledSkills` 旧字段的清理。

## 运行时跟进

OpenCode 聊天入口由 Codex 在 [#234](https://github.com/philfanzhou/OpenAgent/pull/234) 合入 dev。ACP-R01 至 R03 保留原验收范围，逐项证据见[运行时文档](../integrations/opencode-runtime.md)。

- [ ] **ACP-R01 平台契约与默认执行入口**：Contracts/Runtime + Application/Execution；平台保留授权、历史和持久化，不引用 ACP 公共类型。
- [ ] **ACP-R02 OpenCode 驱动与工具桥**：Runtime 类库（不打包）；固定版本 ACP 进程、隔离环境、每轮 loopback MCP bearer、工具预算及事件合并。
- [ ] **ACP-R03 验证与交付**：真实进程/本地模型/平台 C# 工具、取消、历史续聊、HTTP/SSE；补齐配置、镜像与文档；已移除 MAF 回归快照，补充免 Docker 本机组合、前端默认模型选择、真实 Skill/MCP 原生调用与真实 Anthropic 兼容模型验收。
- [ ] **ACP-R04 运行时延迟优化**（工作区与原生 session 复用已本地验证，待 [PR #297](https://github.com/philfanzhou/OpenAgent/pull/297) 评审）。固定工作区复用、检查点失效、每轮凭证轮换与延迟实测见 [OpenCode 运行时](../integrations/opencode-runtime.md)。
- [ ] **ACP-R05 OpenCode 进程环境隔离跟进**（N02 已合入 dev；最终多租户隔离待 N16.2 部署验收）：实测 Windows + OpenCode 1.19.3 下子进程无视平台设置的 HOME/USERPROFILE，扫描并加载宿主用户 `.claude/skills`、`.agents/skills`（26 个技能进入上下文）。需上游确认 homedir 解析机制或平台侧进一步收紧；同项跟进空闲进程持续外呼与 CPU 空转（当前按时限与数量上限保活）。证据为 PR #243 的实测结论。
- [ ] **ACP-R06 镜像版本与发布**（ZCode）。[#247](https://github.com/philfanzhou/OpenAgent/pull/247) 已合入 dev，WSL 脚本和 1.19.3 镜像验证通过。按[发布流程](../operations/releases.md)核验远端标签构建、真实进程门禁、镜像标签及 Compose 制品。版本以 `Backend/opencode.version` 为准。

- [ ] **ACP-R07 压缩审计与原生会话持久恢复**（本地实现，未合并/部署）：基线 `dev@8a8172df`，分支 `codex/remove-platform-model-compaction`，负责人 Codex。范围：Contracts 压缩事件、Application 持锁审计、Runtime/OpenCode 标准事件与 v1 原生导出适配、Engine SSE/状态卷、Chat 时间线。平台摘要客户端/策略/手动接口已删除；展示摘要不充当恢复快照。验收与降级规则见 [会话文档](../modules/conversation.md#上下文压缩)。真实 1.19.3 + 本地确定性模型已验证自动压缩后跨进程恢复、缺失/拒绝恢复时回放及取消作废；正式环境、共享存储与 Windows 卷权限待验收。回退必须保留数据库会话记录及状态卷。

### 隔离与容量

- **N02 / P0**（Codex，[#294](https://github.com/philfanzhou/OpenAgent/pull/294) 已合入 dev）。[宿主继承缓解](../integrations/opencode-runtime.md#n02宿主继承缓解与受支持模式)仅覆盖受支持模式。待验收 Windows、[部署身份与密钥卷](../operations/deployment.md#证书数据卷与迁移)和多租户隔离，不能据此关闭 A02/A04。
- **N03 / P1**（Codex，[#300](https://github.com/philfanzhou/OpenAgent/pull/300)、[Chat #1](https://github.com/philfanzhou/OpenAgent.Chat/pull/1) 已进入对应分支）。[准入、取消、验证与回退](../integrations/opencode-runtime.md#n03并发准入排队与取消)基于 N02 干净服务身份。生产容量、Windows 和外部服务商仍需验证。保活上限见 LT04。

## OpenCode 文件收发闭环

方案见 [OpenCode 文件收发](opencode-file-exchange.md)。

- [x] **FX01 原文件输入与历史导入**。已合入 `dev`，见 [#304](https://github.com/philfanzhou/OpenAgent/pull/304)。
- [ ] **FX02 本地产物导出登记**。待合入 `dev`，含输出快照、同轮重试和限额。
- [ ] **FX03 消息发布与下载恢复**。待合入 `dev`，含成功、失败、取消的已发布附件。
- [ ] **FX04 端到端验收与启用文档**。待合入 `dev`，含断线重试、XLSX/PNG 交付和冷启动恢复测试。

## 压测问题修复（LT）

来源：2026-11-26 基于 `dev@9099f7f3` 的隔离压测，工具见 [#321](https://github.com/philfanzhou/OpenAgent/pull/321) 与 [压测工具](../operations/load-testing.md)。负责人：zzyyu；每个工作包一个 PR，自 LT02 起依次堆叠。对比数据来自同一台 WSL2 主机（20 vCPU / 15.5 GB）上的固定评分卡，只适用于该主机。

以下实现均已进入 dev。数据来自原压测记录，复测前先确认运行环境。

| 任务与实现 | 验收摘要 | 剩余边界 |
|---|---|---|
| LT01 后台依赖安装 [#323](https://github.com/philfanzhou/OpenAgent/pull/323) | 空闲 CPU 1148% → 15.3%，每会话 244 → 7 MB | 其他外呼未排除，关联 ACP-R05 |
| LT02 原生数据库读取压缩摘要 [#325](https://github.com/philfanzhou/OpenAgent/pull/325) | 追问 p50 2255 → 1402 ms，4 并发吞吐 1.43 → 2.61 轮/秒，Linux 真实进程通过 | 导出命令仅作回退。压缩后才上报占用，不能按占用比例决定导出。与 [#324](https://github.com/philfanzhou/OpenAgent/pull/324) 互斥 |
| LT03 状态回收 [#326](https://github.com/philfanzhou/OpenAgent/pull/326) | 进程回收后每会话 6380 → 852 KB，201 个过期目录清除，202 个保留 | 删除会话时立即清理原生状态未覆盖 |
| LT04 有界排队 [#300](https://github.com/philfanzhou/OpenAgent/pull/300)、[Chat #1](https://github.com/philfanzhou/OpenAgent.Chat/pull/1) | 40 个请求中 24 个完成、16 个返回 429 | 16 GB 主机默认保活 16 个仍失败，4 或 8 个稳定。需对照 #302 标定 |
| LT05 取消 [#327](https://github.com/philfanzhou/OpenAgent/pull/327) | 8 次取消均以 Cancelled 结束，断开后执行轮次 8 → 1 | 崩溃后 Running 对账需跨租户系统写入路径 |
| LT06 SSE 错误与负载指标 [#328](https://github.com/philfanzhou/OpenAgent/pull/328) | 并发上限 2、请求 12 时负载 100，在跑 2、排队 10 | Router 转发失败帧仅单测覆盖，停机实测先返回 503 |

## 架构提案与前置条件

[架构提案](architecture/new-architecture.html)尚未整体批准。Application 已移除 MAF 推理循环，外部 MCP 经 ACP 透传。Worker、分布式 RunGrant、事件重放和完整审批仍需独立验收。

### 建议执行顺序

1. A01 与 A02 并行；A03 在 A02 结论后评审。
2. A04、A05 纯新增先行，再做 A06、A07；A08 随 A06 之后。
3. A09 最后，F04、F05 与上述并行推进；前端与 Host 拆分按拥有目录独立进行。

### P0：验证与准备

- [ ] **A01 .NET 10 升级**（待验证：`dev` 本地构建与全部测试已通过，待 CI 与镜像构建验证；须在 2026-11-10 前完成）。主责：`global.json`、`Directory.Build.props`、`Directory.Packages.props`；与功能改动分开提交。
  验收：全解决方案构建与测试通过（本地已通过）；MCP SDK、EF Core、Microsoft.Agents.AI 在 .NET 10 下确认可用（构建与测试已覆盖）；GitHub Actions CI 通过；Engine.Host、Router 两个镜像在 Docker 下构建并启动。C# 14 的 span 重载变化已在 `RedisConversationCache`、`AgentFactory` 处修正。Serilog.AspNetCore 暂留 8.0.0，Swashbuckle 暂留 6.6.2。
- [ ] **A02 ACP 端到端 spike**（待分派）。主责：新建临时 spike 项目，不改现有 Application/Engine；以 OpenCode 为首个 harness。
  验收：走通领任务、启动 harness、事件回传、经 MCP 调一个 C# 工具、取消；验证 ACP 协议库的会话恢复、反向权限、断线取消；实测单会话冷启动耗时与单机并发上限；记录 harness 自带沙箱的隔离反例（同名会话、越界路径、HOME 泄漏）。可从 `origin/codex/runtime-adapters-acp`（PR #229）逐块移植协议帧、失败分类与事件映射，不整体合并。
- [ ] **A03 提案评审与决策落地**（待分派，依赖 A02 结论）。主责：`docs/planning/architecture`（提案）、对应总览/模块文档（决策结论）。
  验收：提案补齐 MAF 移除顺序与前端兼容层退出条件后批准；第 8 章决策结论并入对应总览文档（不再新增 ADR 类型，历史 ADR 已删除，决策以现行文档为准）；批准后按新执行行为更新 overview 与模块文档；R01 已授权的目录与边界同步不受此限制。

### P1：新架构落地（依赖 A03）

- [ ] **A04 Runtime 契约与 Worker**（待分派）。主责：Contracts/Runtime、新建 Runtime.Acp、Worker.Host；契约与协议实现先行，不改变现有 Application 的 MAF 执行路径。
  验收：IRuntimeAdapter、RuntimeEvent、RunSpec、Worker 协议契约；假 harness 测试覆盖协议、断线、取消；Worker 租约失联后自停。
- [ ] **A05 MCP 网关与 RunGrant**（待分派，吸收原 F03）。主责：在现有 Capabilities 基础上新增 MCP 网关能力（首版不拆 Host 项目）；交界：Engine/Hosting、Engine.Host。
  验收：RunGrant 签发与验签、调用主体不依赖模型参数、跨租户凭证不复用、凭证可轮换与撤销、认证失败可审计；Capabilities 中的文件/RAG/工具业务及 Application 中的 Skill 适配，按新的授权边界接入 MCP 工具；现有模块抽取不等于网关已经实现。
- [ ] **A06 Application 与事件持久化**（待分派，吸收原 F01 的记录与重放目标）。主责：在现有 Application 上新增运行与事件用例；协调 Application/Conversation、Capabilities/Security 和 Framework 持久化实现。
  验收：准入与能力匹配、Run/Session 状态机、会话租约与 fencing、事件按粒度入库并可重放、异常带完整调用阶段与 Tenant/User/Conversation/Trace/Agent 关联、凭证脱敏。
- [ ] **A07 旧聊天接口兼容**（待分派）。主责：Engine.Host/Endpoints/ChatCompat。
  验收：RuntimeEvent 映射为现有前端 SSE；契约测试锁定当前事件形态；取消、刷新重建、会话列表行为不变。
- [ ] **A08 审批**（待分派，取代原 F07）。主责：Application、Engine.Host/Endpoints/Approvals；交界：前端 chat。
  验收：ACP 权限请求映射为待审批状态；批准、拒绝、超时、取消、重启续接都有明确状态；批准前不执行风险操作。

### P2：切换与移除

- [ ] **A09 切流并移除 MAF 路径**（部分完成：Application 的 MAF 推理栈与 Microsoft.Agents.AI 包引用已随 #234 移除；切流验收与依赖项 A04–A08 仍待完成）。主责：Application/Execution、ModelProviders。
  验收：全部请求走 harness 路径且回归通过；移除 Application 中被新执行链替代的 MAF 代码与包，保留平台用例与契约；Architecture.Tests 增加新依赖规则；（历史验收口径；Runner 已于 2026-10-28 移除。）

## 保留的独立任务

- [ ] **F04 MCP/Skill/Agent 统一授权**（待分派）。主责：Contracts、Capabilities/Security；与 A05 共定主体、资源、动作及租户范围。
  验收：能力发现和实际调用均检查权限；覆盖越权、跨租户、权限撤销与默认策略；目录可见性与执行权限一致，审计可追溯。参考 [授权文档](../modules/security.md)。
- [ ] **F05 生产容灾备份**（待分派，生产上线前必须验收）。主责：数据库与部署运维；交界：Framework、对象存储、配置密钥。
  验收：确定 RPO/RTO、保留周期和恢复责任人；自动备份 PostgreSQL，并明确 S3 文件与 Data Protection 密钥的配套恢复；失败告警、恢复脚本和实际恢复演练记录。
- [ ] **F06 Workflow 多 Agent 编排**（暂缓，待 A03 后按新架构重新评估）。不得将现有 `workflow` 路由占位当成已部署服务。关联 [Issue #150](https://github.com/philfanzhou/OpenAgent/issues/150)。

## 已合入与历史依赖

| 范围 | 证据与限制 |
|---|---|
| B01、B02 前后端模块边界 | [#158](https://github.com/philfanzhou/OpenAgent/pull/158)，涵盖 DI、工具扩展、前端 API 归域和依赖门禁 |
| R01 目录重组 | Core → Application，Infrastructure → Framework，Hosting 并入 Engine，能力迁入 Capabilities。dev 本地构建与测试通过，未据此确认 main 或部署 |
| ACP-00 至 ACP-07 单包 SDK | Codex，[#233](https://github.com/philfanzhou/OpenAgent/pull/233)。见[八阶段实现与验证](../integrations/acp-dotnet-sdk/IMPLEMENTATION.md)。不含 #231/#232 的合并、互通/AOT/CI 脚手架、真实模型或稳定版发布验收 |
| S02 / T11、S03 / T12 | zzyyu，[#301](https://github.com/philfanzhou/OpenAgent/pull/301) 端点与 SSE 契约回归通过，后续 [#303](https://github.com/philfanzhou/OpenAgent/pull/303) 将 Skill 管理迁入 Engine，管理与归档测试 19 项通过 |
| S04 / T13、S05 / T14 | zzyyu，[#299](https://github.com/philfanzhou/OpenAgent/pull/299) 对象存储迁入 Framework，真实 MinIO 往返待验。[#298](https://github.com/philfanzhou/OpenAgent/pull/298) EF 映射拆分后快照无差异，无迁移 |

### 前端结构跟进

前端 main 历史包含以下变更。保留验收条件供复核，主仓 Issue 是否关闭需另查。

| 任务 | 主仓与前端 | 复核重点 |
|---|---|---|
| S06 / T15 共享契约 | [主仓 #289](https://github.com/philfanzhou/OpenAgent/issues/289) · [Chat #4](https://github.com/philfanzhou/OpenAgent.Chat/pull/4) | 先查实际主干，旧方案的 #121 不代表 codegen 已落地；保留 JSON 与兼容导出；若需生成，验收生成一致性与 CI 漂移检查 |
| S07 / T16 Agent 编辑 | [主仓 #290](https://github.com/philfanzhou/OpenAgent/issues/290) · [Chat #5](https://github.com/philfanzhou/OpenAgent.Chat/pull/5) | 保留 CRUD、草稿、Agent 选择与切页状态；与 S06 协调类型 |
| S08 / T17 聊天与会话 | [主仓 #291](https://github.com/philfanzhou/OpenAgent/issues/291) · [Chat #7](https://github.com/philfanzhou/OpenAgent.Chat/pull/7) | app 注入会话选择；验证串流、取消、刷新重建与列表状态 |
| S09 / T17 身份、文件与诊断 | [主仓 #292](https://github.com/philfanzhou/OpenAgent/issues/292) · [Chat #6](https://github.com/philfanzhou/OpenAgent.Chat/pull/6) | shared 不反向依赖 auth；Markdown 注入文件解析器；验证登录、上传授权、健康检查与追溯 |
| S10 / T17 共享渲染 | [主仓 #293](https://github.com/philfanzhou/OpenAgent/issues/293) · [Chat #8](https://github.com/philfanzhou/OpenAgent.Chat/pull/8) | 与 S08/S09 协调同文件迁移；shared 无 feature 业务状态，app 只组合工作台 |

### 已取代任务

- F01 → A06，F03 → A05，F07 → A08。F02 压缩交给 harness。
- S01、S12 并入 A09。S11 随 Runner 移除，原生工具由宿主显式放行，迁移为 `20261028091823_RemoveCodeExecutionConfiguration`。
- I01–I06（#144、#146、#152–#156）原 MAF 路径不再合并。I07（#157）原 RAG Provider 方案由 A05 接替。旧 PR 处置待确认。
