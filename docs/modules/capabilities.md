# Capabilities — 能力集成

本域按功能组织，不等同于单个程序集：独立业务能力位于 `OpenAgent.Capabilities`；MCP 与 Skill 适配位于 `OpenAgent.Application`；共享定义和目录接口位于 `OpenAgent.Contracts/Capabilities`。修改入口与依赖边界见 [开发指南](../overview/DevelopmentGuide.md)。

## 工具调用（Tool Calling）

工具调用体系是模型与外部能力交互的统一机制。平台把已授权的能力转换为 `RuntimeTool` 交给运行时驱动，外部 MCP server 则连同定义透传给 harness 原生连接。运行时边界见 [OpenCode 运行时](../integrations/opencode-runtime.md)。

```text
RuntimePreparation
  ├─ CapabilityToolFactory: 授权过滤 → AITool（schema 校验/降级）
  ├─ IAgentFeatureFactory → McpFeatureFactory / SkillFeatureFactory: 能力定义与上下文
  └─ IsolatedToolFunction.Wrap(超时, 分级预算, 并发类别, 独占信号量, logger)
       │  导出为 RuntimeTool（Name / Description / ParametersJsonSchema / InvokeAsync）
         ├─ ToolResult(IsError) → 错误信封原样回传
         ├─ 成功内容 → 预算截断（头尾保留 + 收窄提示）
         ├─ Exclusive → 每轮共享信号量串行（排队计入超时）；ReadOnly → 并发执行
         ├─ 超时 → {"error","code":"tool_timeout","timedOut":true}（排队超时文案可区分）
         └─ 异常 → 脱敏信封（errorId 关联日志）
```

关键行为：

- **统一工具集合**：模型看到平台能力与 skill 工具，无需感知来源差异；外部 MCP 工具由 harness 原生发现。错误与预算截断语义见 [执行错误处理](execution.md)。
- **结构化结果契约**：`CapabilityDefinition.Invoke` 返回 `ToolResult`（Content/IsError/IsTruncated/TruncationHint/Metadata）；错误走统一信封 `{"error","code","hint"}` 而不是抛异常。
- **调用再授权**：每次调用前重新查授权，避免发现与调用之间权限变化仍沿用旧授权。
- **执行前人工审批**：声明 `Approval`（如 send_email）的工具在授权通过后、执行前挂起等待会话所有者决策；状态机、SSE 事件与决策端点见 [审批闭环](approvals.md)。
- **并发控制**：能力源显式声明 `ReadOnly` 的工具可并发；其余工具由每轮共享信号量串行化，排队等待计入单次调用超时。
- **Schema 硬化**：内置工具 schema 全部封闭（`additionalProperties:false`、参数带 type、required 引用校验）；非法 schema 生产降级 + Error 日志、Development 直接抛错；`BuiltInToolSchemaTests` 在 CI 兜底。
- **计划工具**：`update_plan`（对标 Claude Code TodoWrite / Codex update_plan）：全量重发步骤列表，≤1 个 in_progress；结果快照落进会话时间线，SSE 附加 `plan_updated` 事件。

工具路由：`search_knowledge_base`→RAG，`read_skill_file`→Skill 能力。历史消息中的 `load_skill` 和 `read_skill_resource` 仍可在 Chat 显示，当前平台不再注册这两个工具。代码执行不再由平台工具提供：独立 Runner 沙箱已移除，模型经宿主放行的 OpenCode 原生工具（如 `bash`，见 [OpenCode 运行时](../integrations/opencode-runtime.md)）执行代码。

工具描述按开发指南维护：写明何时用/何时不用/失败怎么办/与其他工具的配合（如 `write_file` 明确不能修改已有文件、`read_file` 明确二进制走 publish 路径）。

边界与取舍：

- ReadOnly 并行白名单当前为内置读取类工具；未显式声明并发类别的工具一律串行。
- 无工具调用结果缓存；预算按字符计（≈4 字符/token）。
- 按环境/代理关功能开关（FileAssets、Rag）收敛内置工具定义体量。
- 外部 MCP 工具不由平台计数与预算，其目录规模由 harness 侧决定。

## Skill

Skill 目录支持草稿（0）、待审核（1）、已发布（2）。新建默认草稿，已有记录缺少状态时按已发布读取。发布状态标记进度，运行时仍按 `Enabled`、归属及访问规则决定是否可用。草稿也可能被调用。每次成功保存状态、内容、重传或修改绑定，目录项的 `currentVersion` 递增一次，首次保存为 `"1"`。目录只保留当前包。包内 Markdown 的元数据、内容校验值 `Sha256` 和 Agent 配置版本相互独立。

- `PUT /api/v1/admin/skills/{skillId}/status` 接受 `{"status":1,"currentVersion":"3"}`。仅更新状态，不改包或权限。缺少字段或状态非法返回 400。版本过期返回 409。
- `GET /skills/{skillId}/source` 同时返回源码、发布状态、可见绑定和当前版本。`PUT /skills/{skillId}/source` 可一次提交内容、状态、绑定和当前版本。`PUT /skills/{skillId}/agents` 也支持传当前版本。
- 直接上传 ZIP 或 Markdown 不指定状态时，重传保留原状态和访问规则。只有能管理全部绑定的用户可以更改状态、编辑内容、覆盖或删除。旧安装接口响应最外层的 `currentVersion` 仍属于 Agent 配置，`skill.currentVersion` 属于 Skill。

OpenAgent 提供符合官方 Agent Skills 规范的 `SKILL.md` 包。Web 端支持上传 ZIP 或手动填写单文件 Markdown；两者都必须包含 `SKILL.md`。ZIP 在 OSS 中按目录文件对象保存，并由索引对象记录路径和哈希；执行时只 materialize 到请求级临时目录，不再重复解压 ZIP。

包布局以 `SKILL.md` 位于包根为准（OpenCode 原生发现按 `.opencode/skills/<name>/SKILL.md` 解析，`read_skill_file` 也以包根为基点）。上传时若 ZIP 里整包被一层顶层目录包裹（"压缩文件夹"的常见产物），该包裹目录会从所有相对路径中剥掉；包裹内外混有文件时拒绝上传。归一化之前入库的旧记录在物化、在线编辑与脚本清单读取时做同样的剥前缀处理，无需迁移。

```text
POST /skills/packages
        │
        ▼
PostgreSQL SkillDefinitions + MinIO/S3
        │  租户共享对象键 + SkillPackageStorageIndex
        ▼
AgentConfig.Skills → AgentSkillsProviderFactory（按归属过滤租户目录）
        │  租户范围对象文件 → request temp directory
        ▼
AgentSkillsRuntime（RuntimeSkill 目录 + 平台工具）
        │
        ▼
RuntimeInvocation.Skills → 驱动链接进本轮工作区供 harness 原生发现
```

- **目录与归属**：PostgreSQL 保存租户范围的 Skill 元数据（Redis `skill:published:index` 等仅作派生缓存，数据库可用时不用 Redis-only 数据恢复目录）；每个目录条目带 Agent 归属，`AgentSkillsProviderFactory` 取出租户全部条目后按[资源归属](#资源归属mcp--skill)过滤，再按 Skill 和用户 ACL 过滤；`RuntimePreparationScope` 释放 skill 资源并删除临时目录。
- **平台工具**：`read_skill_file` 读取包内文件，限制在物化包目录内。包内脚本没有平台执行路径：Skill 物化进工作区后由宿主放行的 OpenCode 原生工具（如 `bash`）直接运行，是否放行是宿主对 harness 进程的知情选择。
- **在线编辑**：`PUT /skills/{skillId}/source` 原地替换 `SKILL.md`，包内其余文件保持不变；frontmatter `name` 不允许改变（改名需重新上传），否则 400。

Skill 只允许本地持久化来源：数据库中的目录元数据和租户对象存储中的 ZIP/MD 展开文件。Skill 对象键使用 `files/tenants/{tenant-hash}/skill-packages/...`，不包含 `users/{user-hash}`；HTTP Endpoint Skill 已移除。

## MCP

平台维护 MCP server 的配置目录与授权边界；聊天中的连接与工具调用由 harness 经 ACP 透传完成。设置页可独立测试连接并查看工具 Schema，不执行工具，详见 [MCP 连接测试](../integrations/mcp-server.md#设置页连接测试)与 [OpenCode 运行时](../integrations/opencode-runtime.md)。

```text
MCP 配置页 → PostgreSQL openagent.mcp_configurations
        │
McpServerConfig.AgentIds（通用 / 指定 Agent）
        │
        ▼
McpFeatureFactory → RuntimeMcpServer[]（按归属过滤、去重、逐 server 授权）
        │ 随 ACP session/new 透传
        ▼
harness 原生连接外部 MCP server
```

- 配置目录：MCP Server 独立维护并持久化到 PostgreSQL 租户注册表（`openagent.mcp_configurations`），使用 Server 名称作为 ID。
- 名称：服务器名同时是 harness 拼工具名的前缀，保存时按 [MCP 名称规则](../integrations/mcp-server.md#名称规则) 校验。
- Agent 归属：归属保存在 server 定义上，运行时按[资源归属](#资源归属mcp--skill)过滤租户注册表的全部 server；内联 `Mcp.Servers` 仅作存量兼容。
- 权限：平台只对自有工具做逐调用授权；透传 server 的凭据与限流由 harness 持有。
- 故障隔离：解析失败或未授权的 server 被跳过，不影响其余 server 透传。
- 平台不代理聊天中的外部 MCP 连接，也不复制 MCP 协议或工具执行逻辑；设置页诊断使用官方 SDK 的独立短连接。

## 资源归属（MCP / Skill）

MCP server 与 Skill 目录条目都带 `AgentIds` 和 `IsClassified`（`McpServerConfig` / `SkillInstanceConfig`，随定义保存在各自的 JSON 列里，见[配置表](../database/tables/Configurations.md#runtime-与本机持久化补充)）。归属决定一个 Agent 能否使用该资源，规则在 `Backend/src/OpenAgent.Contracts/Configuration/AgentOwnership.cs`，运行时与管理端共用同一套判断：

| 取值 | 含义 | 运行时 |
|---|---|---|
| `AgentIds = []` | 通用 | 对租户内所有 Agent 可用 |
| `AgentIds = [a]` | 专属 | 仅 Agent a 可用 |
| `AgentIds = [a, b]` | 多个归属 | MCP 和 Skill 都仅对名单内的 a 和 b 可用，其他 Agent 不可见 |
| `AgentIds = null` 且 `IsClassified != true` | 存量记录 | 按租户内所有 Agent 的 `Mcp.EnabledServerIds` / `Skills.EnabledSkills` 汇总绑定。存在绑定时仅绑定方可用，否则通用 |
| `AgentIds = null` 且 `IsClassified = true` | 已解除绑定 | 恢复通用，不再读取旧绑定 |

- 解析入口：`McpFeatureFactory` 用 `IMcpConfigRepository.ListAsync` 取租户全部 server 再按规则过滤；`AgentSkillsProviderFactory.ResolveInstancesAsync` 对 `ISkillCatalogStore` 做同样处理。内联的 `Mcp.Servers` / `Skills.Instances` 保留为存量兼容：MCP 仅在没有注册表或 `EnabledServerIds` 为空时并入，受自身归属约束，不能通过同名内联定义绕过目录授权。Skill 按 Agent、类型与 ACL 过滤后并入，同名目录条目优先。
- 旧绑定列表（`EnabledServerIds` / `EnabledSkills`）保留不清理，未归类条目靠它继续生效。Agent 配置响应隐藏其他 Agent 的 MCP 及同名内联副本。整份保存 Agent 时保留库中的旧 MCP 配置，绑定通过独立目录修改。条目一旦被写入归属，`IsClassified` 即为 `true`，此后解除归属不会再回落到旧绑定。
- 管理端的归属读写、合并规则与端点见 [Agent 归属](../integrations/mcp-server.md#agent-归属)；按当前用户权限的可见性过滤见[权限评估](security.md#管理端按-agent-权限过滤)。
- Agent 的默认模型（`OpenCode.DefaultLlmProfileId`）不属于资源归属：它只决定聊天切到该 Agent 时默认使用哪条模型连接，解析顺序为请求里的 `llmProfileId` → Agent 默认 → 内联 `OpenCode.Model`，见 `Backend/src/OpenAgent.Application/Execution/AgentRuntimeResolver.cs`。

## RAG

### RAG 的可见与调用范围

`RagInstanceConfig.AgentIds` 随实例保存在原配置的 JSON 中。空数组表示通用，非空列表可指定多个 Agent。历史实例缺少该字段时只对原 Agent 可用。在资源明细中清空绑定并保存会显式写入空数组。保存 Agent 配置保留原有资源，不覆盖实例明细。

每轮开始时，`ConfigurationService` 按目标 Agent 从同租户实例构建可用列表。实例停用和用户 ACL 继续生效。新建实例请使用租户内唯一的 ID，历史同 ID 的实例优先使用目标 Agent 本地记录。

RAG 只有原有的启用开关，版本沿用存储实例的 Agent 配置。`GET /api/v1/admin/rag/instances` 返回可编辑实例的 `sourceVersion`。工作台在 Agent 内调整绑定时，用 `PUT /api/v1/admin/rag/{id}/agents?agentId=来源Agent` 提交 `agentIds` 和 `sourceVersion`。只能修改可管理来源和全部现有绑定的实例。该请求不回写凭据和访问规则，成功后返回新的来源版本，过期返回 409。旧实例从隐式归属转为显式绑定时会保留原有停用效果。

### 检索适配器

`RagService` 根据 `IRagRegistry` 中的实例配置与用户 ACL 过滤可见范围，按类型选择 `IRagAdapter`，通过 `IHttpClientFactory` 访问实例配置的地址。

| Adapter | Type | Index | Search |
|---------|------|-------|--------|
| QdrantAdapter | `qdrant` | 是（需嵌入模型） | 是 |
| RagFlowAdapter | `ragflow` | 否 | 是 |

```text
Agent → ToolCall("search_knowledge_base")
  → RagCapabilitySource
  → IRagService.SearchAsync/SearchDetailedAsync
  → IRagAdapter → RAG Backend
```

边界：Qdrant 索引请求中向量字段使用空数组占位，实际使用需调用嵌入模型；RagFlowAdapter 不支持索引；适配器响应解析使用同步 `.GetAwaiter().GetResult()`；无检索结果缓存。

## 代码执行

平台不再自带代码执行链路：独立 Runner（Bubblewrap 沙箱）、`execute_code` 工具、workspace 文件工具与 `run_skill_script` 已随 Runner 一并移除。代码执行交给 OpenCode 自身——模型使用宿主经 `OpenCode:AllowedNativeTools` 显式放行的原生工具（如 `bash`/`read`/`edit`/`write`）在轮次工作区内执行；放行即把对应主机读写/执行面直接交给 harness 进程（应用层授权，非 OS 沙箱），默认保持全拒绝，详见 [OpenCode 运行时](../integrations/opencode-runtime.md)。

## 代码入口

- 工具适配与隔离：`Backend/src/OpenAgent.Application/Tooling/Discovery/`（CapabilityToolFactory）、`Tooling/Invocation/`（隔离、预算与并发策略）、`Execution/RuntimePreparation.cs`。
- Skill：`Backend/src/OpenAgent.Contracts/Capabilities/ISkillCatalog.cs`、`OpenAgent.Engine/Config/SkillCatalogStore.cs`、`OpenAgent.Application/Capabilities/Skill/`（AgentSkillsProviderFactory；包解析在 `Contracts/Skills/AgentSkillPackageArchive.cs`）、`OpenAgent.Engine/Management/Skills/SkillPackageManagementService.cs`（经 `Contracts/Skills/ISkillPackageManagementService` 暴露，Host 只做 HTTP 映射）。
- MCP：`Backend/src/OpenAgent.Application/Capabilities/Mcp/McpFeatureFactory.cs`、`Contracts/Configuration/IMcpConfigRepository.cs`、`Framework/Configuration/McpConfigRepository.cs`。
- 资源归属：规则 `Backend/src/OpenAgent.Contracts/Configuration/AgentOwnership.cs`；管理端读写 `OpenAgent.Engine/Config/ResourceOwnership.cs`。
- RAG：`Backend/src/OpenAgent.Capabilities/Rag/`（RagCapabilitySource、RagService、Adapters/）、`Contracts/Models/IRagAdapter.cs`。
- 计划工具与内置能力源：`Backend/src/OpenAgent.Capabilities/Plan/` 以及 `Files/Tools/`、`UserProfile/`。
- 共享契约：`Backend/src/OpenAgent.Contracts/Capabilities/`（CapabilityDefinition、ICapabilitySource、ToolResult、ToolConcurrency）、`Contracts/Runtime/IAgentRuntimeDriver.cs`（RuntimeTool）。
- 测试：`Backend/tests/OpenAgent.Application.Tests/Tooling/`（Discovery、Invocation）、`Capabilities/Skill/`、`Backend/tests/OpenAgent.Capabilities.Tests/`（Rag、Security）、`Backend/tests/OpenAgent.Engine.Tests/Skills/`。
