# Conversation — 会话记录与存储

本域覆盖会话持久化、LLM 交互日志、上下文压缩与会话锁。`IConversationStore` 是数据库无关契约，当前 `OpenAgent.Framework` 使用 EF Core + PostgreSQL 作为持久化实现，不支持其他数据库 Provider。

## 会话持久化

PostgreSQL 保存会话和消息。启用 `ConversationCache:Enabled` 并配置 Redis 连接后，Engine 将完整会话（含消息和压缩摘要）序列化为 JSON，写入 `openagent:conversation:{tenantId}:{conversationId}`。每次写入的有效期由 `ConversationCache:TimeToLiveMinutes` 控制，默认 30 分钟。开发环境默认关闭此缓存。

启用 Redis 热缓存时，追加消息和文件引用的事务提交后先清除旧副本。应用再次确认会话锁，写入终态成功后只回读一次完整会话并刷新缓存。单独追加或追加后丢锁时，下次读取详情再回填。标题和压缩记录是独立写入，各自在成功后刷新缓存。

刷新时，即使数据库回读失败、请求取消或 Redis 写入失败，已提交的写入仍按成功返回，同时尝试清除旧副本。业务读取和持久化本身的错误仍返回调用方。

会话详情命中缓存时仍向 PostgreSQL 查询一行会话头，核对身份、所属分区、类型、状态、版本、消息数、更新时间和有效标题。这样可以识别缓存清除失败或并发回填留下的旧副本，包括不递增版本的标题和压缩更新。校验失败后从数据库读取，数据库不可用时不会仅凭缓存返回历史。最近消息与分页查询按请求范围直读数据库，不加载整份热副本。

每次成功 assistant 响应把 Provider 终态 `TokenUsage` 与 `ModelId` 保存到对应消息；取消、失败或 Provider 未返回完整 usage 时保持 `TokenUsage=null`。会话累计值由持久化消息按 `MessageId` 派生，不保存可漂移的独立计数器，因此重载历史、切换会话和缓存回填不会重复累计。只要任一响应缺 usage，完整会话累计即不可精确计算。

### 会话访问边界

会话锁只负责同一租户、同一会话的并发协调，不授予访问权限。数据库、内存存储与 Redis 热副本读取均使用请求作用域的 `ICurrentUserContext`：必须已认证且用户、租户非空；请求租户、记录租户、所有者与会话 ID 精确匹配，不忽略大小写。创建会话也必须匹配当前身份，不能通过指定 `UserId` 或 `TenantId` 替他人创建记录。数据库与内存存储拒绝对软删除会话的读写。即使 Redis 删除失败，后续查询也无法通过持久层会话头校验。

`ConversationSessionStore` 在加载、保存及版本冲突重试时校验租户、用户、会话 ID、会话类型和删除状态。保存和冲突重试使用当前用户的 `GetHeaderAsync` 投影。续播、取消、删除、交互日志和 Provider 归属查询也使用此投影，仅接受未删除的 `User` 会话。`Running`、`Completed`、`Failed`、`Cancelled` 状态不改变上述授权规则。

## 会话标题

建会话时取首条用户消息前 `ConversationStore:TitleTruncateLength`（默认 50）个字符作为占位标题。运行时在后台生成标题后经 ACP `session_info_update` 推送，`AcpEventMapper` 把带非空标题的更新映射为 `TitleUpdated` 事件；`RuntimePreparationScope.Observe` 暂存标题，`PlatformChatHistory` 在本轮消息与状态提交成功后写入会话（成功、失败、取消路径一致），并经 SSE `title_updated` 下发同一份文本。平台不自行调用模型生成标题。

- 标题原样入库，只去除首尾空白；空白标题不更新。`Title` 列上限为 512 字符，超长标题写入失败并按写入失败的规则降级。
- 标题不属于模型历史：`IConversationStore.UpdateTitleAsync` 不校验也不递增 `Version`，`ConversationSessionStore` 在写入前复核会话锁，存储按当前用户归属过滤。版本不变使本轮产出的历史检查点继续有效，原生 session 得以续接。写穿透实现在持久化成功后回填热副本。
- 标题写入在提交之后执行，不响应请求取消；写入失败只记录告警，不改变已提交的轮次，会话保留原占位标题。
- OpenCode 的标题请求属于对端的辅助模型调用，其 usage 不进入平台 LLM 交互记录（见 [OpenCode 运行时](../integrations/opencode-runtime.md#兼容组件与后续范围)）。
- OpenCode 只向仍连接的 ACP 会话转发标题，而平台在 prompt 结束时关闭本轮句柄。锁定版本 2.4.3 在本地夹具下实测（Windows，主回答立即返回或延迟 5 秒）：标题事件均在正文之前到达。真实模型下若首回合回答先于标题生成完成，该事件不会被收到，会话停留在占位标题，直到后续轮次再次产生标题推送；实际漏达率 [待确认]。兼容版本 1.19.3 实测不推送标题，始终使用占位标题。
- 回归：`SessionTitle_PushedByHarness_IsMappedToTitleUpdated`（真实 OpenCode，环境门控）按 harness 版本断言 2.x 推送、1.x 不推送。

## 交互日志与轮次追溯

模型推理、工具循环与自动压缩均由 ACP 对端 OpenCode 执行。平台不创建 `IChatClient`，不通过 OpenAI/Anthropic SDK 直接调用模型。原 `LlmInteractionRecorder` 与摘要模型工厂已删除；交互日志表及查询接口继续支持读取历史记录，不能据此认为当前 ACP 执行会保存每次模型调用的原始请求和响应。

轮次请求使用 `X-Trace-Id` 关联平台消息与执行日志。ACP 对端的模型错误经 JSON-RPC 返回，由 `OpenCodeErrorClassifier` 分类；旧平台 `.NET OpenAIChatClient` 堆栈不属于当前 OpenCode 自动压缩路径。

查询 API：`GET /api/v1/agent/conversations/{id}/llm-interactions`（租户 + 属主校验，按 `(StartedAt, CallIndex)` 升序分页）。Router 已注册同路径转发。

## 上下文压缩

自动压缩由 OpenCode 原生负责。`RuntimePreparation` 只准备平台历史、附件与工具，随后通过 `RuntimeAgentExecutor` → `OpenCodeRuntime` → ACP `session/prompt` 执行，不在请求前或工具循环中另发平台摘要请求。

平台已删除自动/手动摘要策略、模型客户端工厂、DI 注册，以及 Engine/Router 的 `POST /api/v1/agent/conversations/{conversationId}/compact` 路由；前端不再提供“手动压缩”按钮。旧 `ContextPolicy` 配置不再控制运行时压缩阈值、摘要预算或摘要模型。

ACP `compaction_update` 和 `compaction_summary_chunk` 经 `AcpCompactionMapper`、`AcpEventMapper` 转为平台 `compaction` 事件，SSE 实时更新前端时间线，并在轮次完成、失败或取消的持锁保存路径中写入 `ContextSummary`。同一原生 session + compaction ID 对应稳定的平台 ID；分块追加、整体替换、显式 null/空数组清除均按协议处理。审计写入按 ID 原位更新，重放不新增重复记录；未收到终态的进行中记录在轮次结束时标为中断/取消。

仓库当前锁定的 OpenCode 2.4.3 使用标准 ACP 压缩事件。兼容的旧版 1.19.3 实测不发送上述标准事件，且会把摘要作为普通 assistant 文本输出。兼容适配在 prompt 更新队列读完后读取原生 `assistant.summary=true` 元数据，再补发压缩事件；不按回复文案或 token 下降猜测压缩，不新增模型调用。Engine 以只读连接直接查询进程数据目录里的原生会话数据库（SQLite，`message.data` 与其文本 `part.data`），按导出命令相同的 JSON 形状交给同一套解析逻辑，不再为读摘要多启动一个 OpenCode 进程；数据库读不到时（文件不存在、上游改了表结构、行损坏）回退到同一可执行文件的 `export <sessionId>`，只输出脱敏告警。已报告的原生摘要 ID 随检查点保存，冷启动不重复发出旧摘要。回退执行导出命令时，OpenCode 1.19.3 在 Linux stdout 管道下可能截断大导出，因此子进程 stdout 直接指向私有 TMPDIR 下的随机临时文件（Unix 0600），不能先接管道再复制。进程退出后解析文件，执行期间监测、解析前检查 32 MiB 上限；成功、非零退出、解析失败、取消和超限均在终止子进程后删除临时文件。stderr 丢弃；失败只输出脱敏告警。该版本的摘要审计在轮次结束后可见，实时正文仍遵循其原有 ACP 输出行为。

原生压缩审计的 `IsRuntimeEvent=true`，携带 `RuntimeSessionId`、`RuntimeCompactionId` 和轮次 `TraceId`；`SourceEndSequence` 仅是平台接收到事件时的时间线锚点，不代表原生上下文的覆盖边界。`CompactedMessages` 保持空，窗口/计费用量未知时前端不显示零值。可展示摘要不替代模型上下文；已有完整会话消息及旧有效压缩投影仍可读取。

原生会话状态通过 `OpenCode:SessionStateRoot` 保存（镜像为 `/home/app/openagent-sessions`，Compose 挂载 `engine-sessions`）。平台消息与审计提交成功后，才以临时文件 + 原子替换写入原生 session ID、归属/配置身份、工具 schema、历史检查点及已报告压缩 ID；下轮开始前使旧检查点失效，避免崩溃/失败轮次恢复到未提交状态。目录为服务账户私有，文件租约防止两个进程同时修改同一原生状态。进程空闲回收、池淘汰与 Engine 正常关闭只结束进程，保留已提交的原生数据库和工作区，进程运行期目录随进程回收。已提交状态自最后一次成功提交起保留 `OpenCode:SessionStateRetentionDays`（默认 14 天），超期且没有进程在用即被回收；此后的追问回放平台历史。

下次请求优先恢复同一身份且检查点匹配的原生 session，只发送本轮增量；原生会话保留其真实压缩上下文。状态丢失、配置/工具 schema/历史改变、对端不支持 resume/close 或 resume 被拒绝时，创建新 session 并回放平台历史，日志记录选择或降级原因。不把展示摘要拼成不完整的替代历史。默认状态为本机文件，不提供跨实例数据库复制；多实例需要会话黏性或正确挂载受控共享存储，缺少原生状态的实例将降级回放。

排查旧 `.NET OpenAIChatClient` 压缩异常时，需核对实际部署版本、日志时间和运行实例。Git 提交 `cd509de8` 移除了 `RuntimePreparation` 中的平台自动摘要调用；此前即使普通聊天通过 ACP，自动压缩仍可能通过平台 SDK 直调模型。[推断] 自动压缩期间出现该 SDK 堆栈，可能来自仍包含旧链路的部署或历史记录；仅凭最新源码无法确定正式环境的具体情况。

### 原生压缩与上下文窗口

复用 `contextWindow` 快照。它出现在 done 和对应 assistant 的 metadata 中，模型来自该消息的 modelId。占用不进入计费 usage。每轮驱动仅关联本次 prompt、原生会话和执行模型的有序 ACP 更新。开始前的相邻 usage_update 为前值，成功后首次相邻更新为后值，大小必须一致。摘要碎片不打断关联，内容、工具、另一压缩、模型选择和新轮次会打断。观测时间为服务端 UTC。OpenCode v1 的事后摘要导出、未报告 usage_update 的 Pi 或缺失窗口上限均无法还原完整变化。

以下为三个精简的 SSE 投影。相同 compressionId 后到的完整快照替换前一个，不能累加。历史 conversation.contextSummaries 存储相同对象。失败、取消和中断没有后值。

```text
event: compaction
data: {"compaction":{"compressionId":"a","traceId":"t","modelId":"m","status":"Succeeded","windowBefore":{"used":12000,"size":32000,"source":"acp.usage_update"},"windowAfter":{"used":4000,"size":32000,"source":"acp.usage_update"},"windowBeforeAt":"2026-12-01T00:00:00Z","windowAfterAt":"2026-12-01T00:00:01Z"}}

event: compaction
data: {"compaction":{"compressionId":"b","traceId":"t","modelId":"m","status":"InProgress","windowBefore":{"used":4000,"size":32000,"source":"acp.usage_update"}}}

event: compaction
data: {"compaction":{"compressionId":"c","status":"Succeeded","summary":"仅摘要"}}
```

历史字段节选

```json
{"contextSummaries":[
  {"compressionId":"a","traceId":"t","modelId":"m","status":"Succeeded","windowBefore":{"used":12000,"size":32000,"source":"acp.usage_update"},"windowAfter":{"used":4000,"size":32000,"source":"acp.usage_update"},"windowBeforeAt":"2026-12-01T00:00:00Z","windowAfterAt":"2026-12-01T00:00:01Z"},
  {"compressionId":"b","traceId":"t","modelId":"m","status":"InProgress","windowBefore":{"used":4000,"size":32000,"source":"acp.usage_update"}},
  {"compressionId":"c","status":"Succeeded","summary":"仅摘要"}
]}
```

沿用原 JSON 列与 compressionId，无数据库迁移。旧记录缺失字段视为未知，旧版读者可忽略新增字段。回滚程序即可，旧程序重写记录时可能丢失新增观测值。显示摘要永不作为运行时恢复投影。

## 会话锁

`IConversationLock` 是独立于存储的协调契约，按 `{tenantId}:{conversationId}` 串行化请求。配置 Redis 时，`RedisConversationLock` 使用 `SET NX` 获取带 TTL 的分布式锁，并在长推理期间以 Lua 校验所有者续租；锁获取失败时请求返回冲突，释放由 `IConversationLockHandle.DisposeAsync` 完成，保证同一会话在多个 Engine 实例间串行执行。未配置 Redis 时，`InMemoryConversationLock` 仅用于单个 Engine 进程的开发/测试降级。两种锁都不承担数据存储职责。

跨实例写入正确性同时由分布式锁和数据库乐观并发保障：当前 EF Core Provider 以 `expectedVersion` 与并发令牌执行检查，冲突时不覆盖已提交的会话消息。`IConversationLock` 不绑定 Redis；后续可以替换为数据库 advisory lock、Consul 等协调 Provider，而不改变会话存储或业务契约。Redis 仅保存锁令牌和可失效热副本，不是会话或文件资产的持久化存储。

`PlatformChatHistory` 只有在加锁、所有权校验和历史加载全部成功后才开放持久化。正常完成、失败、取消和资源释放均要求本请求仍持有锁；锁冲突、加载或授权失败只清理资源，不追加用户消息、不修改会话状态。`ConversationSessionStore` 接受本轮锁句柄，在每次追加（含冲突重试）和状态更新发起前复核租户、会话 ID 与 `IsHeld`，覆盖异步读取或前一次写入等待期间丢锁的情况；已发起的数据库操作仍由事务和乐观并发约束，不将本地持锁检查视为数据库 fencing。Redis 续租被拒绝、续租异常或本地租期到期后，`IsHeld` 返回 `false`，不会因句柄尚未释放而继续报告持锁。

## 验证

PR #314 评论修复验证：真实 OpenCode 1.19.3 配合确定性本地模型，首轮历史扩展至 256 KiB。在 Linux 容器中使用旧管道实现时压缩审计缺失，新文件重定向实现通过同一自动压缩/冷恢复断言；macOS 同用例也通过。额外验证普通文件 stdout、含空格/引号/元字符的路径，以及成功/JSON 解析失败/非零退出/取消/超限后的临时文件清理。 修复后构建通过，默认后端套件 1190 项通过、37 项门控跳过；真实 OpenCode 运行时套件 129 项通过、3 项平台门控跳过；部署脚本 12 项通过。

2026-11-13 清理与持久恢复验证：后端解决方案构建通过，默认套件 1166 项通过、37 项环境门控跳过；真实 OpenCode 1.19.3 + 确定性本地模型运行时套件 125 项通过、3 项平台门控跳过；前端 `pnpm check` 通过（185 项测试及类型/生产构建）。新增覆盖标准 ACP 补丁语义、压缩审计落库/失败路径/EF 重放去重、SSE/前端原位更新、真实自动压缩后跨进程恢复、状态缺失或恢复被拒绝后的平台历史回放，以及取消/提交失败时原生状态作废。架构门禁禁止 Application 引用模型 SDK 或 `IChatClient`；旧压缩入口返回 404。未部署正式环境；未验证真实外部模型、跨实例共享文件系统、Windows 持久卷 ACL 或 Docker 镜像构建。


回归测试覆盖跨用户、跨租户、大小写不同的身份、缺失身份、缓存命中／异常回退、软删除、锁冲突，以及在加载、保存读取、冲突重读和追加等待期间丢锁；并验证合法用户的正常完成、失败部分输出和取消持久化。失败绕过回归在修复前实测 6 项全部失败，拒绝请求仍使会话版本从 7 增至 9 或状态变为 `Failed`。

本地自动检查：`dotnet build Backend/OpenAgent.sln --no-restore` 通过；下列筛选测试 224 项通过、5 项因真实 OpenCode 进程门控跳过。该自动检查中的 EF 存储测试使用 InMemory Provider，Redis 使用测试替身；真实部署验收另见下文。

```sh
dotnet test Backend/OpenAgent.sln --no-build --no-restore \
  --filter 'FullyQualifiedName~Conversation|FullyQualifiedName~AcpExecutionTests|FullyQualifiedName~AgentExecutorUsageTests|FullyQualifiedName~AgentUserContextMiddlewareTests|FullyQualifiedName~LlmInteractionEndpointTests|FullyQualifiedName~ApplicationModuleDependencyTests'
```

### 远程部署验收（2026-11-12）

实际目标为 `alg@192.168.2.159`，沿用既有 Compose 项目 `openagent-mcp-preview-db3d84c` 与访问地址 `https://192.168.2.159:18081`。仅将 Engine 更新为 `openagent-mcp-preview-engine:session-owner-d4ce6a9292fe`；镜像来自 `8e595b3b` 基线加本次未提交的工作区修复，源码归档 SHA-256 为 `d4ce6a9292fe078afbf1b0f02e728371fa26f49be0e3ffec18077cbdb32ce5e4`，内嵌 OpenCode 1.19.3。

部署前备份现有 PostgreSQL 数据库与 Data Protection 密钥卷。原认证、连接配置、Chat、MCP 服务及持久卷均未改动；原有 7 个会话及消息的完整指纹在更新和验收后保持一致。Docker Engine 容器为 `healthy`，HTTPS 页面与 readiness 均返回 200；readiness 的 `Degraded` 与更新前一致（现有环境未部署 Redis，部分模型连接是故意返回错误的验证配置），不表示所有外部依赖均已健康。

- 通过真实 HTTPS、远程 PostgreSQL 与镜像内 OpenCode 验证：正常执行为 `Completed`，模型认证错误为 `Failed`，收到 `runtime` 事件、确认执行初始化后断开 SSE 为 `Cancelled`。仅收到初始 `conversation` 元事件就断开时，不保证创建会话，不能用来判定已初始化轮次的取消状态。
- 使用原有认证账号，以合成会话构造不同所有者、不同租户及仅大小写不同的所有者；四种状态共 12 组、84 次路由检查。详情、交互日志、删除、压缩、普通聊天、intent 和流式聊天均拒绝越权；数据库会话和消息快照不变，模型验证服务计数不增加。未新增账号或修改认证方式。
- 同一所有者的实际运行中请求拒绝并发调用（409），原持锁请求正常完成；所有者可继续失败和取消的会话，旧历史保留。
- 未认证查询返回 401，伪造租户 Header 返回 403，列表／搜索不包含合成的非所属记录。所有本次创建的测试会话均已清理，验收后仍只有原来的 7 个会话。

验收复用远程既有的内部确定性模型服务，不调用外部模型账户；不代表真实 Redis 分布式锁、Router 或附件验收。部署状态、回退所需的原 Compose 文件清单、数据库与密钥备份以及无凭据验收报告保存在远程 `~/openagent-session-owner-deploy/`（`deployment-before.json`、`deployment-after.json`、`verification.json`）；旧镜像 `openagent-mcp-preview-engine:f33b51e` 保留用于回退。回退后需重载现有 Chat 容器的 Nginx，使其重新解析 Engine 地址；不得删除原有数据卷。

此前误建的本机预览、独立 PostgreSQL 数据、测试工具和 `.preview/` 产物已按用户要求卸载；本机 5184、5240、55432 端口及相关进程均已清理，工作区代码改动保留。

## 代码入口

- 存储契约与实现：`Backend/src/OpenAgent.Contracts/`（IConversationStore、IConversationLock）、`Backend/src/OpenAgent.Framework/`（EF Core + PostgreSQL 实现）。
- 自动压缩执行：`Backend/src/OpenAgent.Runtime/OpenCode/OpenCodeRuntime.cs`（ACP 对端 OpenCode）。
- 历史交互查询：`Backend/src/OpenAgent.Engine.Host/Endpoints/Conversations/ConversationEndpoints.cs`。
- 测试：`Backend/tests/OpenAgent.Application.Tests/Conversation/`（History/、Lock/）。

## 中断轮次与平台工具回执

Engine 在用户轮次通过准入后持久化轮次标识、输入及开始时间，然后向客户端发送 started。平台工具通过授权检查并获得执行许可后，Engine 先保存操作标识，再调用工具，返回后保存展示用的结果。会话详情的 `turns` 字段按轮次返回这些记录。当前 Engine 活着且持有写入锁时，关闭浏览器后仍显示进行中。进程被终止后，操作系统释放锁，原会话显示已中断。没有回执的操作保留为待确认，读取详情只检查快照与锁。用户需到外部系统核对副作用。

快照位于 `OpenCode:SessionStateRoot/turn-receipts`，按租户、用户和会话分目录，使用拥有者权限保护。重新部署时须保留该会话卷，将其纳入与聊天内容相同的备份和数据清理流程。历史记录从启用本功能后开始收集。直接由 OpenCode 或 Pi 发起的外部 MCP 调用不经过平台工具桥，首版只记录这些轮次的整体状态。

## 账号偏好

已认证用户可向 `/api/v1/agent/me/memory` 发 PUT，正文为 JSON 字符串，例如 `"回复使用中文，先给结论"`，限 2000 字符且请求体须提供不超过 16 KiB 的 Content-Length。GET 返回 note，DELETE 清除。租户和账号取自认证身份，单条覆盖，由 Framework 写入[平台数据库](../database/README.md)。部署前应用 `AddAccountMemory` 迁移。多节点共享 PostgreSQL，原生会话目录可以独立。早期草稿的本地文件不自动导入，试用账号需要重新保存偏好。读取超时或数据库异常时，本轮不注入偏好，也不复用或提交原生检查点。

保存后该账号普通用户会话会把偏好作为用户输入提供给所选模型，偏好未变时允许复用原生会话。修改或清除后旧检查点失效，下轮从平台历史重建。不要保存凭据。删除仅影响后续注入，不撤回已发送的内容或清除历史回复。内部和渠道会话不加载偏好。
