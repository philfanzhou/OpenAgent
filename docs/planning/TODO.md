# 任务清单

只列未完成事项。未署名的任务待分派。每项独立提交 PR，登记负责人、状态和依赖，合并并验收后移除。验收证据留在 PR，长期约束写入模块文档。分工、接口协调和验证见[开发指南](../overview/DevelopmentGuide.md)。

## 目标环境验收

沿用《OpenAgent平台开发任务支持》的编号。发布与回退步骤见[部署指南](../operations/deployment.md)。

| 编号 | 范围 | 剩余验收 |
|---|---|---|
| 2、3、11 | 审计 | 在审计库和审计台按轮次、调用 ID 核对聊天、续播、原生工具、外部 MCP 与平台工具。覆盖并发、取消、失败、去重、脱敏及父子追踪。 |
| 5 | Collector | 核对队列容量、保留期、目录权限与告警。断开网关并重启 Collector 后逐条核对补传和归属。 |
| 4、FX04 | [文件归档与交付](../integrations/file-assets.md#opencode-文件收发) | 在 Linux 和 Windows 验证 XLSX、PNG 交付、冷启动与断线重试。注入 S3 写入失败和超时，核对正文与 SSE 完成、失败附件无链接、发布重试、同轮限额及取消后已发布附件可下载。 |
| 1、ACP-R07 | [Pi 试点](../integrations/pi-runtime.md)与[压缩续聊](../modules/conversation.md#上下文压缩) | Pi 上线依赖 2、3、4。用真实模型切换运行时，验证文件交付、历史工具不重放及审计归集。Codex 验证生产共享卷、Windows 卷的压缩续聊与回退后状态保留。 |
| 6、7 | Router、Engine.Host | 核实生产直连范围与 ACL 一致性。验证撤权、快照过期和无快照时的 503，覆盖列表、显式选择、Auto、回退和公开分享。 |
| 8 | [意图路由](../modules/router.md#intern-decision-路由接口) | 核对真实服务地址和契约，验证新建 Auto 会话、超时、熔断恢复及授权回退。 |
| 9、12、A01 | 部署与认证 | 验证发布镜像中 Router、Engine 以非 root 身份启动，检查限流、上传、轮询、SSE 心跳、实例隔离和恢复。用实际 IdP 声明核对两端角色解析。 |
| 10 | [文件保留](../database/tables/FileAssets.md#容量与保留盘点) | 盘点对象存储，确定保留期和引用规则。验证只清理过期且无引用的资产，保护发布、有效分享和续聊素材。 |
| 13 | Redis、Keycloak | 维护窗口内切换 Redis 认证并轮换管理员凭据，核对客户端、备份恢复、网络范围、权限和 Auto。 |

## 功能与运行时

| 编号 | 负责人 | 剩余工作 |
|---|---|---|
| RI01 | agent-5 | 在委托了 cgroup 的 Linux 环境运行 `OpenCodeCgroupLinuxTests`，验证[资源隔离](../integrations/opencode-runtime.md#资源隔离349)、OOM 归因和双用户干扰。 |
| TA01 | agent-3 | 联调真实 OpenCode、SMTP 与 Chat [审批卡片](../modules/approvals.md)。 |
| AO01、MCP01 | zzyyu | 用升级前 PostgreSQL 数据复核[资源归属](../modules/capabilities.md#资源归属mcp--skill)、默认模型与权限过滤。按[名称规则](../integrations/mcp-server.md#名称规则)核对不合规配置及重绑结果。评估通用 RAG 租户目录迁移和旧字段 `enabledServerIds`、`enabledSkills` 清理。 |
| CT01 | zzyyu | 实测真实模型短回答的[标题漏达率](../modules/conversation.md#会话标题)，验证 Chat 的 `title_updated` 和 EF `UpdateTitleAsync` 数据库写入。手动重命名待评估。 |
| ACP-R05、N02、LT01 / P0 | Codex | 验证 Windows [宿主隔离](../integrations/opencode-runtime.md#n02宿主继承缓解与受支持模式)、Skill 继承、部署身份和密钥卷，排查空闲进程外呼。 |
| N03、LT04 / P1 | Codex | 按[并发准入](../integrations/opencode-runtime.md#n03并发准入排队与取消)标定生产、Windows 和外部服务商容量。在 16 GB 主机对照保活上限 4、8、16，记录失败阈值。 |
| LT03、LT05 | 待分派 | 评估会话删除时释放原生状态，明确 Engine 崩溃后对账 Running 会话所需的跨租户写入权限。 |

## 架构提案与前置条件

[架构提案](architecture/new-architecture.html)待评审。A04–A09 以 A03 的决策为准。

| 优先级 | 编号与范围 | 验收与依赖 |
|---|---|---|
| P0 | A02 Worker 原型 | 基于[现有 ACP SDK](../integrations/acp-dotnet-sdk/IMPLEMENTATION.md)验证领任务、启动 OpenCode、回传事件、MCP 调用、断线恢复与取消。记录冷启动、单机并发上限和沙箱越界用例。 |
| P0 | A03 架构决策 | 依据 A02 结果评审提案第 8 章，明确兼容层退出条件，把已批准的边界写回总览和模块文档。 |
| P1 | A04 Runtime 契约与 Worker | 定义运行协议，验证事件、断线、取消及租约失效后自停，保持现有聊天入口兼容。 |
| P1 | A05 MCP 网关与 RunGrant | 在 Capabilities 验证调用主体、租户隔离、凭证签发、轮换、撤销及失败审计。与 F04 统一授权边界。 |
| P1 | A06 执行与事件持久化 | 依赖 A04、A05。在 Application 与 Framework 验证准入、运行与会话状态、租约失效后的写入保护、事件回放、追踪和脱敏。 |
| P1 | A07 聊天兼容 | 依赖 A04、A05。在 Engine.Host 用契约测试核对 SSE、取消、刷新重建和会话列表。 |
| P1 | A08 审批 | 依赖 A06。验证原生权限请求挂起、跨实例恢复、批准、拒绝、超时及取消，批准前禁止风险操作。 |
| P2 | A09 切流 | 依赖 A04–A08。核对所有推理入口、平台契约回归和架构依赖门禁。 |

## 独立任务

- [ ] **F04 MCP、Skill 与 Agent 统一授权**。Contracts 和 Capabilities 与 A05 共定主体、资源、动作及租户范围。验证发现与调用权限一致，覆盖撤权、跨租户、默认策略及[审计](../modules/security.md)。
- [ ] **F05 生产容灾备份**（上线前）。数据库和运维团队确定 RPO、RTO、保留期与恢复责任，验证 PostgreSQL、S3、Data Protection 密钥的配套备份、失败告警和恢复演练。
- [ ] **F06 Workflow 多 Agent 编排**（暂缓）。A03 决策后重新评估。
- [ ] **F07 平台定时任务**（待分派，优先级待定）。工作台支持按时区创建、暂停、恢复和删除一次性或周期计划，查看执行结果。平台持久化计划和执行记录并负责调度，无需配置主机定时器。
  Application、Framework 和执行节点复用 Agent 执行链路，结合 A04、A05、A08 设计执行身份、授权与取消。验证同一计划的同一次触发只能由一个节点领取，覆盖漏跑恢复、失败重试、通知、跨租户拒绝与撤权。外部操作结果未知时禁止自动重放。
