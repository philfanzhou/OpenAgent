# Chat 工作台

OpenAgent.Chat 由 Vue 工作台和同源 ASP.NET Core 10 服务组成。

```text
Browser -> OpenAgent.Chat -> OpenAgent.Router -> Engine or third-party Agent Provider
```

## 功能

- 三栏工作区：会话列表、SSE 聊天、路由与身份上下文；
- `Auto` 意图路由和显式 Agent 选择；
- 附件上传、会话搜索、详情读取和删除；
- 失败响应下的“重试”：在当前会话重新发送上一条问题及附件，保留失败尝试和未发送草稿；连接中断但后端仍在运行时改为重连，不重复执行；
- 刷新、重新登录或再次打开运行中的会话时恢复 SSE；后端已完成时直接展示持久化结果；
- 服务诊断、LLM、Agent、MCP、Skill、RAG 设置；
- 独立登录页、登录态恢复、OIDC PKCE、登出、401/403 状态和受保护页面跳转；
- 深浅主题和响应式布局。
- 每条 assistant 响应展示模型与 input/output/total Token；右侧 Inspector 展示当前会话累计。

在「Agent 配置 → 资源选用」中，Skill、MCP 和 RAG 分组展示。新建 Agent 首次保存后即可添加资源。打开对应类别的选择弹窗，按关键词搜索、翻页并勾选，也可以移除已选项。保存前可逐项点「撤销」，或点「查看变更」核对增减项。

点击「移除」或「移除全部」会弹窗列出受影响的资源，确认后立即从当前表格隐藏。可以在「查看变更」中撤销，关闭编辑器放弃草稿时也会恢复原清单。只有点击「保存配置」才会一起提交基础信息与三类选用名单，成功后只增加一次 Agent 配置版本。

选用只影响当前 Agent。旧配置中自动选用的类别在首次手动修改后改用明确的名单。资源本身的可用范围在对应目录维护，详见[Agent 资源选用](capabilities.md#agent-资源选用)。Skill 目录另支持按发布状态筛选和变更状态，见 [Skill](capabilities.md#skill)。

执行时间线的工具与审批步骤在 SSE 的 `step` 及历史 `turns[].steps[]` 中可携带 `durationMilliseconds`。Engine 用单调时钟测量从首次观察到调用或审批请求，到收到对应结果之间的间隔。审批耗时包含人工等待时间，步骤可能重叠，不能相加作为轮次总时长。旧记录、计划快照、缺少配对事件或结果不明时不展示耗时。若首次收到的 ACP 工具事件已完成或失败，仍展示工具和结果，补发的调用信息不启动计时。

右栏分开展示当前上下文快照、已上报的消耗和缺失轮次的正文估算。实报按轮次追溯键去重，缺失时使用消息 ID。旧记录中无法区分的上下文占用不计入实报。窗口上限取同轮快照，切换模型不会重算旧轮。

当前登录工作区在内存中为每个会话和新对话保留独立草稿与附件，登出清空。历史详情使用 `metadata.llmProfileId` 和 `metadata.extensions.runtimeProfileId` 恢复选择，空字符串代表默认配置。当轮实际使用的模型连接另记在 `metadata.extensions.effectiveLlmProfileId`，不参与恢复用户选择。旧消息只有模型 ID 时，匹配到唯一连接才恢复。

浏览器使用同源相对路径。Chat 服务端向固定上游转发请求，Router 聚合可见 Agent 并支持自动意图路由。

## 设置页的并发编辑

新建 Agent、模型配置和运行时时，Chat 在 PUT 查询参数中传 `createOnly=true`。新建 Markdown Skill 时，在上传表单中传同名字段。同一租户内已有相同 ID 的记录时返回 409，保留原配置和编辑器中的草稿。直接上传 Skill 文件仍可重传同名包。删除 Skill 时，Chat 将列表中的 `currentVersion` 和包索引摘要 `sha256` 作为查询参数传回。版本变化或同名重建导致摘要变化时，需刷新目录后重新确认。

MCP 新建传 `expectedExists=false`，编辑传 `expectedExists=true`。RAG 新建传 `createOnly=true`，编辑传 `createOnly=false`，并沿用来源 Agent 的 `If-Match` 校验。编辑时在请求体中带回打开编辑器时的 `revision`。新建时同名资源已存在，或编辑时资源已删除、被替换或版本已变化，服务端返回 409。RAG 按存储 Agent 和实例 ID 定位。删除 MCP、删除 RAG 和设置 MCP 归属通过查询参数 `revision` 校验版本。工具试用带回发现工具时收到的 MCP 版本，防止误操作同名的新服务。

版本保存在现有配置 JSON 中，由服务端生成。无版本的历史记录读取时返回全零 GUID，首次保存时分配新版本。读取不会触发回写。旧客户端省略上述写入条件的 PUT 仍沿用原来的新增或更新行为，未传版本的删除和归属请求也保留原行为。建议先升级后端，再升级 Chat。

编辑 MCP、RAG 或 Skill 正文且未调整归属时，Chat 省略 `agentIds`，保留服务端当前归属。显式清空归属会提交空数组。遇到并发写入冲突时，刷新后核对最新配置再保存。RAG 地址不变时，编辑名称或轮换 API Key 会保留原密钥引用。已配置密钥的 RAG 更换地址时需重新提供密钥或新的密钥引用。

## Router 接口

下表列出工作台依赖的主要接口，路径均以 `/api/v1/agent` 开头。Router 要求登录，Engine 校验资源归属和操作权限。

| 功能 | 方法与相对路径 | 联调要点 |
| --- | --- | --- |
| 身份 | `GET /me` | Basic 登录校验 `isAuthenticated` 和 `userId`。工作台读取 `tenantId`、`canManageSettings`、`canManageAgentRoles` 和 `initialAdministrator`。 |
| 选择与诊断 | `GET /agents`、`GET /models`、`GET /runtimes`、`GET /health-report` | Router 聚合可见 Agent，保留 `hasEmbeddedModel` 和 `defaultLlmProfileId`。模型列表在 `models` 字段内，只提供连接 ID、名称、模型 ID 和上下文容量。 |
| 会话目录 | `GET /conversation-directory`、`POST /conversation-directory` | 查询保留关键词、筛选项和分页游标。批量操作在请求体中传 `conversationIds` 和变更字段。 |
| 详情与分支 | `GET /conversations/{id}`、`DELETE /conversations/{id}`、`POST /conversations/{id}/branches` | 分支请求携带 `messageId`、`operation` 和 `requestId`。 |
| 会话恢复 | `GET /conversations/{id}/stream`、`POST /conversations/{id}/cancel` | 重连会重放当前轮事件。当前轮已结束时返回 `204`，客户端再取详情。停止生成等待持久化结束。 |
| 任务 | `GET /tasks`、`POST /tasks/{turnId}/stop?conversationId={id}` | 列表按状态、会话和游标筛选，停止请求必须对应目标轮次。 |
| [会话审批](approvals.md) | `GET /conversations/{id}/approvals`、`GET /conversations/{id}/approvals/{approvalId}` | 批准或拒绝在详情路径后追加 `/approve` 或 `/deny` 并使用 `POST`。 |
| 文件 | `POST /files`、`GET /files/catalog`、`GET /files/catalog/{fileId}/content`、`POST /files/{fileId}/reference` | 文件预览传 `preview=true`，引用时传目标会话 ID 或 `null`。 |

Engine 仅返回当前租户中用户有调用权限的模型连接。`hasEmbeddedModel` 只表示已配置内嵌模型。聊天省略 `llmProfileId` 时，执行 Agent 优先使用默认模型连接，连接缺失时回落到内嵌模型。实际发送时会再次校验调用权限。目录读取失败应提示重试，与请求成功且目录为空分开处理。管理接口使用 `/api/v1/admin/{**path}`，生产环境同样要求认证，角色管理有独立路由。

实现入口：

- `Backend/src/OpenAgent.Router/Endpoints/GatewayProxyHandler.cs`；
- `Backend/src/OpenAgent.Router/Extensions/RouterEndpointExtensions.cs`。

Router 是浏览器流量的信任边界。转发前会清除客户端提交的 Agent、用户、租户、会话和 Trace 内部 Header，再根据认证上下文写入可信值。

## 会话恢复

`ConversationRunRegistry` 在 Engine 内以独立 DI scope 和取消令牌执行流式轮次。浏览器刷新、断网或退出登录只断开订阅，不取消已经开始产出的服务端生成；“停止”与删除会话显式取消执行，并在释放执行资源、持久化状态后返回。显式取消不是执行失败：仍在监听的客户端收到带 `status:"Cancelled"` 的 `done` 事件，不再收到超时错误帧。轮次尚未发布任何事件、且所有订阅者都离开时，从最近一次断开起留出 2 秒重连窗口，首个 SSE 帧写入失败也会触发这个窗口。超过窗口仍无人接入就取消轮次，把准入名额、会话锁和进程让给还在排队的请求；被取消的会话照常落为 Cancelled。读取、重连、停止和删除均校验租户与用户归属。

独立 scope 通过 `ICurrentUserContextInitializer` 初始化可信用户快照，使 PostgreSQL 会话存储继续按原用户／租户授权，不依赖已经结束的 `HttpContext`。普通 HTTP scope 仍从当前请求惰性解析身份。浏览器 API 层将后端数字 `ConversationStatus`（0–3）归一化为状态名后再进行重连与重试判断。

前端在首次提交时记住当前会话 ID；恢复页面或登录态后重新读取该会话，即使列表尚未包含它。运行中的详情包含当前输入，重连从完整事件重放重建本轮响应，避免重复拼接已显示的片段。后端结束与重连请求同时发生时，以持久化详情为准。

活动执行与重放缓冲只保留在原 Engine 进程中；正常结束后移除，最终消息继续由现有会话存储保存。此机制覆盖页面刷新和重新登录，不提供 Engine 重启后的执行续跑；Router 重连沿用会话路由亲和性。

## 联调与验证

按 [Chat 本地开发指南](https://github.com/philfanzhou/OpenAgent.Chat/blob/main/README.md#本地开发) 启动同源服务，登录后从诊断页检查 Router 健康状态、身份、Agent 目录和会话。生产登录、Cookie、代理及单实例限制见 [Chat 运行时配置](https://github.com/philfanzhou/OpenAgent.Chat/blob/main/README.md#sso-和运行时配置)。

Chat 根据 `GET /auth/session` 返回的模式展示登录页。Basic 显示账号密码表单，JwtBearer 在主 Compose 下先尝试静默登录，需要用户交互时回到 Chat 登录页，点击企业登录后再跳转。Router 和 Engine 验证请求凭据。

按本机 Router 地址调整 `.env.local` 的 `OPENAGENT_CHAT_ROUTER_URL`，将 `OPENAGENT_CHAT_AUTH_MODE` 设为后端的 `Authentication__Mode`。只有 JwtBearer 需要配置 `OPENAGENT_CHAT_OIDC_ISSUER` 和 `OPENAGENT_CHAT_OIDC_CLIENT_ID`。

回滚时将之前验收的镜像重新标记为本地 `ghcr.io/philfanzhou/openagent.chat:latest`，再运行 `scripts/deploy.sh app` 重建有变化的容器。

### 各仓独立回归

Chat 仓库运行 `pnpm check`。后端 CI 只使用本仓代码。以下命令覆盖工作台接口与会话恢复。

```sh
dotnet test Backend/tests/OpenAgent.Engine.Tests/OpenAgent.Engine.Tests.csproj --filter 'FullyQualifiedName~WorkspaceContractTests|FullyQualifiedName~ConversationRunRegistryTests|FullyQualifiedName~ConversationRecoveryEndpointTests|FullyQualifiedName~ConversationOwnershipEndpointTests|FullyQualifiedName~ConversationRouteTests|FullyQualifiedName~HostingTests.MapAgentEndpoints|FullyQualifiedName~AgentStreamWriterTests|FullyQualifiedName~SseToolStreamingTests|FullyQualifiedName~ExecutionUserContextTests|FullyQualifiedName~AgentUserContextMiddlewareTests'
dotnet test Backend/tests/OpenAgent.Router.Tests/OpenAgent.Router.Tests.csproj --filter 'FullyQualifiedName~ConversationRecoveryProxyTests|FullyQualifiedName~RouterHostIntegrationTests.WorkspaceRoutes'
```

`WorkspaceContractTests` 在本机启动 Router 和 Engine 端点，以模拟的角色、Agent 和模型数据核对 Basic 身份与 JSON 字段。`WorkspaceRoutes` 用测试下游校验 Router 的认证、HTTP 方法、查询参数和请求体转发。

### 前后端配对验证清单

在隔离环境记录 Chat、Router 和 Engine 的提交号或镜像摘要、认证模式和测试租户。通过 Chat 同源入口操作，使用专用测试账号、会话和文件。

- [ ] 普通用户和管理员分别登录，刷新后确认身份、租户和设置权限。切换账号后确认会话列表和任务计数随账号切换。
- [ ] 查看诊断和可用模型，分别用 Auto、带内嵌模型的 Agent 和指定模型连接完成一轮对话。
- [ ] 搜索含空格和 `&` 的会话标题，翻页、收藏后重载。创建分支并确认原会话内容保留。
- [ ] 生成中刷新，核对没有重复轮次。在任务列表停止指定轮次，确认原会话与任务状态一致。对两条测试审批分别执行批准和拒绝，刷新核对结果。
- [ ] 上传测试文件，在文件中心预览并引用到新草稿，确认附件可用。
- [ ] 混合版本升级时，分别检查缺失列表接口与单个资源不存在的情况。确认其它功能可继续使用，恢复配套服务后可重试。

### 既有会话恢复验证范围

本地已覆盖订阅断开不取消已开始的生成、未开始即无人订阅时延迟取消、重连窗口内重新订阅不取消、显式取消以带状态的 `done` 收尾、事件重放、显式停止与删除等待收尾、跨租户／用户拒绝访问，以及恢复读取与持久化并发。浏览器使用真实聊天组件及受控数据验证了重试保留草稿、刷新后重连、完成结果恢复和 375px 重试按钮布局；未进行真实模型推理或外部身份提供方登录的端到端验证。

在 Linux amd64 远端隔离 Docker 栈中，已用真实 OpenCode 1.19.3、PostgreSQL、Engine、Router 和 Chat 完成部署验收。浏览器覆盖失败重试且保留草稿、生成中刷新、退出后重新登录续接、退出期间已完成结果恢复与再次刷新；模型端计数证明重连场景各只触发一次模型请求，失败后手动重试共两次。API 另覆盖跨用户拒绝重连／取消、并发提交返回 409、完成后重连返回 204、显式停止先持久化 Cancelled 再返回。模型响应来自独立确定性端点，不使用外部付费模型，也未验收 OIDC 身份提供方。
