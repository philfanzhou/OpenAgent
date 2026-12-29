# 任务清单

仅保留未完成事项。领取时登记负责人、状态、依赖和 PR，未指定负责人表示待分派。合并且验收通过后移除此项，验证证据留在 PR，长期运行约束写入对应模块。分工与测试见[开发指南](../overview/DevelopmentGuide.md)。

- 每项独立 PR；写明拥有目录、共享文件、契约、验证和回退。公共 DTO、Host Program、项目/包引用、数据库模型/迁移及前端 app 由集成人协调。同一文件的迁移先合入共同基线。
- 后端范围以下以 `Backend/src/OpenAgent.*` 为根，前端以 [OpenAgent.Chat 的 src](https://github.com/philfanzhou/OpenAgent.Chat/tree/main/src) 为根。结构迁移保持协议和行为兼容；功能/schema 变化单独验收及制定回退方案。

## 稳定性验收

范围限 2026-11-24《OpenAgent平台开发任务支持》及附件，沿用详细版编号。以下项目待目标环境验证或决策。

| 编号 | 责任范围 | 剩余验收与依赖 |
|---|---|---|
| 2、3、11 | Application、Runtime、Router 与工具桥 | 在真实审计台验证聊天、续播、原生工具、外部 MCP 和平台工具。按轮次与调用 ID 核对并发、取消及失败记录的归属、去重、脱敏和父子追踪关系。 |
| 5 | Engine、Collector、运维 | 切换前确认队列容量、保留期、目录权限与告警。网关离线、Collector 重启后逐条核对补传与归属。 |
| 4 | 文件归档 | 部署后验证 S3 写入失败、超时与恢复。正文和 SSE 应正常完成，失败附件无下载链接，显式发布失败可重试，用户取消仍生效。 |
| 1 | [Pi 试点](../integrations/pi-runtime.md) | 上线依赖 2、3、4。用实际模型验收切换运行时后的文件交付、压缩续聊、历史工具不重复执行与审计归集。 |
| 6、7 | Router、Engine.Host | 核实生产直连范围和 ACL 一致性。验证撤权、快照过期及无快照返回 503，覆盖列表、显式选择、Auto、回退和公开分享。 |
| 8 | [意图路由](../modules/router.md#intern-decision-路由接口) | 核对实际服务地址和接口合同，验证超时、熔断恢复及授权回退。 |
| 9、12 | Router、部署 | 在降权容器下验证限流、上传、轮询、SSE 心跳、实例隔离与恢复。使用实际 IdP 声明核对 Router 与 Engine 角色解析。 |
| 10 | [文件容量与保留](../database/tables/FileAssets.md#容量与保留盘点) | 从对象存储核对实际占用。业务与运维确定保留期、引用和清理规则后，验证仅清理过期无引用资产，保护发布、有效分享及续聊素材。 |
| 13 | Redis、Keycloak | 安排维护窗口，核对客户端、备份恢复与网络范围，切换 Redis 认证并轮换现有管理员凭据，复验连接、权限和 Auto。 |

发布后按附件附 A 验证含工具调用的消息在审计库与审计台可见，再新建 Auto 会话验证路由。见[部署与回退](../operations/deployment.md)。

## 功能待验收

| 任务 | 负责人 | 待办 |
|---|---|---|
| RI01 [资源隔离](../integrations/opencode-runtime.md#资源隔离349) #349 | agent-5 | 在 Linux 委托环境运行 `OpenCodeCgroupLinuxTests`，验证实际 OOM 归因与双用户干扰。 |
| TA01 [工具审批](../modules/approvals.md) #334 | agent-3 | 联调真实 OpenCode、SMTP 和 Chat 审批卡片。原生权限请求与跨实例接管见 A08，RunGrant 见 A05。 |
| MCP01 [服务器名称](../integrations/mcp-server.md#名称规则) | zzyyu | 运行 Linux 容器 `runtime-tests`，确定存量非法名称的迁移与 Agent 重绑策略。 |
| CT01 [会话标题](../modules/conversation.md#会话标题) | zzyyu | Linux 镜像回归、真实短回答漏达率、EF `UpdateTitleAsync` 数据库测试及 Chat 的 `title_updated` 联调。截断策略和手动重命名另排。 |
| AO01 [Agent 资源归属](../modules/capabilities.md#资源归属mcp--skill) | zzyyu | 用升级前 PostgreSQL 数据复核旧绑定、默认模型和权限过滤。单独评估通用 RAG 的租户目录迁移及 `enabledServerIds`、`enabledSkills` 清理。 |

## 运行时跟进

- [ ] **ACP-R05 / N02 / P0**（Codex）。按[宿主隔离边界](../integrations/opencode-runtime.md#n02宿主继承缓解与受支持模式)验证 Windows 用户目录与 Skill 继承、部署身份和密钥卷。排查空闲进程其他外呼（LT01）。多租户 OS 隔离依赖 N16.2。
- [ ] **ACP-R07**（Codex）。在正式环境、共享存储和 Windows 卷权限下验证[压缩后续聊](../modules/conversation.md#上下文压缩)。回退须保留会话记录和状态卷。
- [ ] **N03 / LT04 / P1**（Codex）。按[并发准入](../integrations/opencode-runtime.md#n03并发准入排队与取消)标定生产、Windows 和外部服务商容量。16 GB 主机重点对照 #302 验证保活上限 4、8、16，记录失败阈值。
- [ ] **LT03 / LT05**：评估删除会话时立即释放原生状态，设计 Engine 崩溃后 Running 会话对账所需的跨租户写入权限。

## OpenCode 文件收发闭环

- [ ] **FX04**：按[文件收发验收](../integrations/file-assets.md#opencode-文件收发)在目标 Linux 环境验证 XLSX 与 PNG 交付、断线重试、取消及冷启动恢复。Windows 支持单独验证。覆盖 FX02 同轮重试与限额、FX03 失败或取消后已发布附件的下载。

## 架构提案与前置条件

[架构提案](architecture/new-architecture.html)待评审。A01 与 A02 可并行，A03 依赖 A02。批准后先做 A04、A05，再做 A06、A07，A08 依赖 A06，最后验收 A09。

### P0：验证与准备

- [ ] **A01 .NET 10 发布验证**：核对 CI 与 Engine.Host、Router 镜像构建及启动证据。
- [ ] **A02 ACP 端到端 spike**（待分派）。主责：新建临时 spike 项目，不改现有 Application/Engine；以 OpenCode 为首个 harness。
  验收：走通领任务、启动 harness、事件回传、经 MCP 调一个 C# 工具、取消；验证 ACP 协议库的会话恢复、反向权限、断线取消；实测单会话冷启动耗时与单机并发上限；记录 harness 自带沙箱的隔离反例（同名会话、越界路径、HOME 泄漏）。可从 `origin/codex/runtime-adapters-acp`（PR #229）逐块移植协议帧、失败分类与事件映射，不整体合并。
- [ ] **A03 提案评审与决策落地**（待分派，依赖 A02 结论）。主责：`docs/planning/architecture`（提案）、对应总览/模块文档（决策结论）。
  验收：明确前端兼容层退出条件，评审第 8 章决策并把批准的结论写入总览与模块文档。

### P1：新架构落地（依赖 A03）

- [ ] **A04 Runtime 契约与 Worker**（待分派）。主责：Contracts/Runtime、Runtime.Acp、Worker.Host。先验证协议契约，保持现有聊天入口兼容。
  验收：IRuntimeAdapter、RuntimeEvent、RunSpec、Worker 协议契约；假 harness 测试覆盖协议、断线、取消；Worker 租约失联后自停。
- [ ] **A05 MCP 网关与 RunGrant**（待分派）。主责：在现有 Capabilities 基础上新增 MCP 网关能力（首版不拆 Host 项目）；交界：Engine/Hosting、Engine.Host。
  验收：RunGrant 签发与验签、调用主体不依赖模型参数、跨租户凭证不复用、凭证可轮换与撤销、认证失败可审计；Capabilities 中的文件/RAG/工具业务及 Application 中的 Skill 适配，按新的授权边界接入 MCP 工具。
- [ ] **A06 Application 与事件持久化**（待分派）。主责：在现有 Application 上新增运行与事件用例；协调 Application/Conversation、Capabilities/Security 和 Framework 持久化实现。
  验收：准入与能力匹配、Run/Session 状态机、会话租约与 fencing、事件按粒度入库并可重放、异常带完整调用阶段与 Tenant/User/Conversation/Trace/Agent 关联、凭证脱敏。
- [ ] **A07 旧聊天接口兼容**（待分派）。主责：Engine.Host/Endpoints/ChatCompat。
  验收：RuntimeEvent 映射为现有前端 SSE；契约测试锁定当前事件形态；取消、刷新重建、会话列表行为不变。
- [ ] **A08 审批**（待分派）。主责：Application、Engine.Host/Endpoints/Approvals；交界：前端 chat。
  验收：ACP 权限请求映射为待审批状态；批准、拒绝、超时、取消、重启续接都有明确状态；批准前不执行风险操作。

### P2：切换与移除

- [ ] **A09 切流验收**（依赖 A04–A08）。Application/Execution、ModelProviders 验证全部请求走 harness，保留平台用例和契约，Architecture.Tests 覆盖新依赖规则。

## 保留的独立任务

- [ ] **F04 MCP/Skill/Agent 统一授权**（待分派）。主责：Contracts、Capabilities/Security；与 A05 共定主体、资源、动作及租户范围。
  验收：能力发现和实际调用均检查权限；覆盖越权、跨租户、权限撤销与默认策略；目录可见性与执行权限一致，审计可追溯。参考 [授权文档](../modules/security.md)。
- [ ] **F05 生产容灾备份**（待分派，生产上线前必须验收）。主责：数据库与部署运维；交界：Framework、对象存储、配置密钥。
  验收：确定 RPO/RTO、保留周期和恢复责任人；自动备份 PostgreSQL，并明确 S3 文件与 Data Protection 密钥的配套恢复；失败告警、恢复脚本和实际恢复演练记录。
- [ ] **F06 Workflow 多 Agent 编排**（暂缓，待 A03 后按新架构重新评估）。不得将现有 `workflow` 路由占位当成已部署服务。关联 [Issue #150](https://github.com/philfanzhou/OpenAgent/issues/150)。
- [ ] **F07 平台定时任务**（待分派，优先级待定）。由平台持久化计划和执行记录并负责调度，无需配置主机定时器。用户可在工作台创建、暂停、恢复和删除计划，按指定时区设置一次性或周期触发，查看每次执行的结果。
  范围覆盖工作台、Application、Framework 和执行节点。复用 Agent 执行链路，结合 A04 Worker、A05 RunGrant 和 A08 审批设计执行身份、授权与取消流程。
  验收覆盖多节点竞争同一次触发、停机恢复与漏跑处理、失败重试和结果通知。同一计划的同一触发时间只能被一个节点领取，外部操作结果未知时不得自动重放。跨租户访问和权限撤销后执行均须被拒绝。
