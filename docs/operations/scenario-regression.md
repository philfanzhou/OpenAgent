# 场景回归测试

OpenAgent 的自动化场景回归：以**真实 OpenCode / Pi 运行时 + 本地脚本模型 + 真实 HTTP/SSE** 驱动平台完整链路，覆盖权限、模型、Skill、MCP、RAG、文件、会话与组合共 131 个逻辑场景。不读取任何模型凭据，不访问付费模型。

场景清单的唯一机器可读来源是 `scripts/scenario-summary.py` 里的 `MANIFEST`；本文的覆盖矩阵必须与它一致（`sh scripts/test-scenarios.sh manifest` 校验）。

## 测试分层

| 层 | 含义 | 运行位置 | 门禁 |
|---|---|---|---|
| runtime（新增） | 真实 Kestrel + 真实认证 + 真实 OpenCode/Pi 进程的端到端场景，位于 `OpenCodeSseTests` 的分部文件，带 `TestCategory`（分类）与 `Scenario`（编号）特征 | Docker `runtime-tests` 目标 | 必测：失败、未执行、零通过均使门禁失败 |
| unit（已有） | 既有的进程内用例（xUnit + 测试替身），按测试名映射到场景 | 默认套件（CI backend 作业） | 必测：映射的用例必须存在且通过 |
| gated（已有） | 既有的环境门控用例（需要 OpenCode、S3 等） | 随 runtime 目标或本地显式开启 | 只映射，不单独强制 |
| gap | 当前无法在自动化中覆盖，矩阵中写明原因 | — | — |

运行时宿主 `ScenarioHost`（`Backend/tests/OpenAgent.Engine.Tests/Hosting/Scenarios/`）与生产宿主共用 `EnginePipelineExtensions`，包括 Application、运行时、流式会话注册，以及认证、错误处理、访问边界、工具桥、用户上下文、准入和 Agent 端点。PostgreSQL/Redis/S3 换成进程内存储；配置读取、授权、能力发现与执行链路均为生产实现。

外部依赖均为进程内真实服务：

- **MCP**：官方 MCP SDK 启动的 Streamable HTTP server（订单系统），按平台下发的 `X-API-Key` 租户凭据分区。
- **RAG**：可控的向量库服务（Qdrant `points/search` 与 RAGFlow `retrieval` 接口），严格按请求里的租户过滤条件返回。
- **模型**：本地脚本模型（`ModelFixture` / `ScenarioModel`），按请求内容决定下一步，并记录到达的请求、凭据与工具表。
- **Skill**：zip 包经平台真实上传服务发布，附带 Python 脚本在运行时里真实执行。

## 运行

```bash
# 真实运行时全量（原有 OpenCodeSseTests 用例 + 全部新增场景）
export OPENAGENT_TEST_OPENCODE=/absolute/path/to/opencode     # 版本见 Backend/opencode.version
export OPENAGENT_TEST_PI_ACP=/absolute/path/to/pi-acp         # Pi 切换用例需要
sh scripts/test-scenarios.sh all --require

# 只跑一类
sh scripts/test-scenarios.sh permission --require
sh scripts/test-scenarios.sh combined --require

# 进程内层（默认套件，不需要 OpenCode）
sh scripts/test-scenarios.sh unit --require

# 校验本文档与场景清单一致
sh scripts/test-scenarios.sh manifest

# 必测模式：缺少前置条件不再跳过而是失败，必测场景零通过即失败
OPENAGENT_REQUIRE_SCENARIOS=1 sh scripts/test-scenarios.sh all --require
```

TRX 与 `summary.md` 输出到 `Backend/tests/OpenAgent.Engine.Tests/bin/scenario-results`（`--results DIR` 可改）。必测模式下由 `scripts/scenario-summary.py --require` 判定：带场景编号的用例必须全部通过，每个映射的类或方法都必须有结果且全部通过。运行时的参数化用例还须满足 `RUNTIME_CASES` 中的最少行数。TRX 不包含场景编号，按类名和方法名核对。

未配置 OpenCode 时，直接执行 `dotnet test Backend/OpenAgent.sln` 仍会跳过运行时用例。分类脚本在运行时层零通过时始终返回非零。建议使用 `--require` 同时检查缺失和部分跳过。

## CI

- **backend 作业**（`ci.yml`）：`sh scripts/test-scenarios.sh unit --no-build --require`，Release 构建后逐测试项目运行默认套件，上传各项目 TRX 与 `summary.md`，并以 `--require` 核对 unit 层场景。
- **OpenCode 回归门禁**在 `opencode.yml` 中用 Buildx 构建 `runtime-test-runner`，再启动容器执行 `scripts/test-runtime.sh`，依次运行 `Runtime.Tests` 和 `sh scripts/test-scenarios.sh all --require`。任一套件失败都会使门禁失败，容器停止后仍收集两份 TRX 和场景汇总。本地 `docker build --target runtime-tests` 在构建时调用同一脚本。PR、dev/main 推送与发布共用同一门禁。
- CI 不调用付费模型。

## 真实模型 Smoke（可选）

`LiveModelSmokeTests` 是显式开启的付费模型冒烟：同时设置 `OPENAGENT_RUN_LIVE_MODEL=1`、`OPENAGENT_TEST_OPENCODE` 与模型 Key 环境变量 `OPENAGENT_TEST_GLM_KEY` 后，通过 `dotnet test Backend/tests/OpenAgent.Engine.Tests --filter FullyQualifiedName~LiveModelSmokeTests` 单独运行。分类运行器 `scripts/test-scenarios.sh` 会在子进程中清除付费开关和密钥。缺少开关或 OpenCode 时跳过，显式开启后缺少密钥会失败。CI 不设置付费开关或模型密钥。它只验证真实模型经 OpenCode 返回并持久化一句话，不属于编号场景，结果不进入覆盖汇总。

## 覆盖矩阵

“覆盖”列：**新增** = 本次新增的真实运行时用例；**已有** = 既有用例（进程内 / 环境门控）；**缺口** = 暂无自动化覆盖及原因。

### 权限（20）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| PERM-01 | scope/scp/permissions 声明授予 Agent、模型与工具 | 新增 | `Scenario_Permission_ScopeClaimGrantsAgentModelAndTools` |
| PERM-02 | 授权门对未授权请求抛 PermissionDenied | 已有 | `AgentAuthorizationExtensionsTests.EnsureAgentAuthorizedAsync_Deny_ThrowsAgentException` |
| PERM-03 | Bearer API Key 建立可信身份与声明 | 已有 | `ApiKeyAuthenticationHandlerTests` |
| PERM-04 | Admin 角色无需 scope | 新增 | `Scenario_Permission_AdminRoleNeedsNoScopes` |
| PERM-05 | 缺少 scope / 仅有普通角色被拒绝且无副作用 | 新增 | `Scenario_Permission_MissingScopeIsDeniedWithoutSideEffects` |
| PERM-06 | agent.admin scope 等价于管理员 | 新增 | `Scenario_Permission_AdminScopeGrantsEverything` |
| PERM-07 | 匿名与未知 Key 返回 401 | 新增 | `Scenario_Permission_AnonymousOrUnknownKeyIsUnauthorized` |
| PERM-08 | Key 被撤销后立即失效 | 新增 | `Scenario_Permission_RevokedKeyStopsFurtherRequests` |
| PERM-09 | 两轮之间收回 scope：下一轮被拒且历史不变 | 新增 | `Scenario_Permission_ScopeRevokedBetweenTurns_DeniesNextTurnAndKeepsHistory` |
| PERM-10 | 缺少 tool.use：工具不下发但对话可用 | 新增 | `Scenario_Permission_WithoutToolUseScope_ToolsAreHiddenButChatWorks` |
| PERM-11 | 缺少 invoke：工具可见但调用被拒且不泄露数据 | 新增 | `Scenario_Permission_WithoutInvokeScope_ToolIsListedButInvocationDenied` |
| PERM-12 | 会话按租户与用户隔离（详情/取消/列表） | 新增 | `Scenario_Permission_ConversationsAreIsolatedPerTenantAndUser` |
| PERM-13 | X-Tenant-Id 与令牌租户冲突被拒绝 | 新增 | `Scenario_Permission_TenantHeaderConflictingWithTokenIsRejected` |
| PERM-14 | 两租户使用同一会话 ID 不共享记录与运行时上下文 | 新增 | `Scenario_Permission_SameConversationIdInTwoTenants_NeverSharesRecordOrRuntimeContext` |
| PERM-15 | 缺少 mcp.use：外部 MCP server 不下发给运行时 | 新增 | `Scenario_Permission_WithoutMcpUseScope_ExternalServersAreNotPassedToTheRuntime` |
| PERM-16 | 缺少 skill.use：Skill 与其读取工具不可用 | 新增 | `Scenario_Permission_WithoutSkillUseScope_SkillsAndTheirReaderToolAreUnavailable` |
| PERM-17 | 直连请求伪造内部契约头被拒绝且无副作用 | 新增 | `Scenario_Permission_DirectRequestCannotForgeInternalContract` |
| PERM-18 | 角色策略限制的 Agent 在加载配置前被拒 | 已有 | `AgentRuntimeResolverTests` |
| PERM-19 | 管理端点缺少管理员角色返回 403 | 已有 | `RoleAccessEndpointsTests` |
| PERM-20 | 非管理员不能读取或修改系统配置 | 已有 | `ConfigurationEndpointTests.Settings_NonAdminCannotReadOrWriteConfiguration` |

### 模型（16）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| MODEL-01 | 请求未指定时使用 Agent 默认模型连接 | 新增 | `Scenario_Model_AgentDefaultProfileIsUsedWhenRequestSelectsNothing` |
| MODEL-02 | 默认连接悬空回落内嵌模型；都没有则报缺少配置 | 新增 | `Scenario_Model_FallsBackToInlineModelOrReportsMissingDefault` |
| MODEL-03 | 请求显式选择 Profile 覆盖默认连接 | 新增 | `Scenario_Model_SelectedProfileOverridesAgentDefault` |
| MODEL-04 | 不存在或他租户的 Profile 在触达模型前失败 | 新增 | `Scenario_Model_UnknownOrForeignProfileFailsBeforeAnyModelCall` |
| MODEL-07 | 会话中途切换 Profile 并保留历史 | 新增 | `Scenario_Model_SwitchingProfileMidConversationKeepsHistory` |
| MODEL-08 | 缺少 model.invoke 在触达模型前被拒 | 新增 | `Scenario_Model_WithoutModelInvokeScope_IsDeniedBeforeContactingProvider` |
| MODEL-09 | provider 401/429/500 的分类、脱敏与重试心跳 | 新增 | `Scenario_Model_ProviderErrorsAreClassifiedWithoutLeakingRemoteBodies` |
| MODEL-10 | 上下文超限分类与持久化原因 | 已有 | `ContextOverflowStreamingTests`、`OpenCodeErrorClassifierTests` |
| MODEL-11 | 连接/TLS/模型不存在等错误分类且不泄露原文 | 已有 | `OpenCodeErrorClassifierTests` |
| MODEL-12 | 轮次超时停止运行时并在下一轮恢复 | 新增 | `Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers` |
| MODEL-13 | 用户取消：持久化 Cancelled 且无 error 帧 | 新增 | `Scenario_Model_UserCancelStopsTheRunAndPersistsCancelledState` |
| MODEL-14 | provider 在 SSE 帧完成前断流：重试且被放弃的半截输出不进入持久化历史 | 新增 | `Scenario_Model_BrokenProviderStreamNeverPersistsPartialOutputAsAFinalAnswer` |
| MODEL-15 | 真实请求携带所选模型、连接密钥与授权工具表 | 新增 | `Scenario_Model_RealRequestCarriesSelectedModelKeyAndOnlyAuthorizedTools` |
| MODEL-16 | 并发会话互不影响；同一会话并发被拒 | 新增 | `Scenario_Model_ConcurrentConversationsRunIndependentlyAndSameConversationIsExclusive` |
| MODEL-17 | 模型目录只列出本租户且调用方有权使用的连接 | 新增 | `Scenario_Model_CatalogListsOnlyOwnTenantProfilesAuthorizedForTheCaller` |
| MODEL-18 | 已收到正文再断流，标记失败且允许显式续聊 | 新增 | `Scenario_Model_DisconnectAfterDeliveredContent` |

### Skill（15）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| SKILL-01 | 包物化进工作区，附属文件可读，包内路径逃逸被拒 | 新增 | `Scenario_Skill_PackageIsMaterializedAndAttachedFilesAreReadable` |
| SKILL-02 | 多包各自独立目录且内容不串包 | 新增 | `Scenario_Skill_MultiplePackagesKeepSeparateDirectoriesAndFiles` |
| SKILL-03 | 可用 Skill 集合按归属与旧绑定解析 | 已有 | `AgentSkillsProviderFactoryTests` |
| SKILL-04 | 发布新版本后下一轮使用新内容 | 新增 | `Scenario_Skill_NewPackageVersionIsUsedOnTheNextTurn` |
| SKILL-05 | 包被复制进运行时工作区供原生工具真实执行 | 新增 | `Scenario_Skill_PackageIsCopiedIntoTheRuntimeWorkspaceForNativeTools` |
| SKILL-06 | 包按进程缓存，后续轮次与其他用户零下载复用 | 新增 | `Scenario_Skill_PackageIsCachedPerProcessAndReusedByLaterTurnsAndOtherUsers` |
| SKILL-07 | 他租户对象键被拒绝，同内容包按租户独立物化 | 新增 | `Scenario_Skill_AnotherTenantsPackageStorageKeyIsRejectedAndNeverShared` |
| SKILL-08 | 撤销目录项后后续轮次不再下发 | 新增 | `Scenario_Skill_RevokingACatalogEntryRemovesItFromLaterTurns` |
| SKILL-09 | 包文件被篡改时校验失败且不进入运行时 | 新增 | `Scenario_Skill_TamperedPackageFileFailsIntegrityCheckBeforeReachingTheRuntime` |
| SKILL-10 | 上传归一化与发布目录 | 已有 | `SkillPackageManagementServiceTests` |
| SKILL-11 | 包校验：frontmatter、不安全路径、大小与数量上限 | 已有 | `AgentSkillPackageArchiveTests` |
| SKILL-12 | 内容寻址缓存、并发提交与淘汰 | 已有 | `SkillPackageCacheTests` |
| SKILL-13 | 安装包写入对象存储并更新 Agent 绑定 | 已有 | `SkillPackageManagementServiceTests` |
| SKILL-14 | Skill 内容变化重建工作区且不污染缓存 | 已有（门控） | `OpenCodeKeepAliveTests`、`OpenCodeSkillsTests` |
| SKILL-15 | 工作区物化：链接拒绝、名称校验、取消与指纹 | 已有（门控） | `OpenCodeSkillsTests` |

### MCP（20）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| MCP-01 | 外部工具返回业务数据并携带租户凭据 | 新增 | `Scenario_Mcp_ExternalToolReturnsBusinessDataWithTenantCredential` |
| MCP-02 | 租户凭据与 server 目录按租户隔离 | 新增 | `Scenario_Mcp_TenantCredentialAndServerCatalogAreIsolatedPerTenant` |
| MCP-03 | 参数往返、业务错误与中文特殊字符 | 新增 | `Scenario_Mcp_ToolArgumentsRoundTripAndBusinessErrorReachesModel` |
| MCP-04 | 工具级错误与 server 异常上报且不泄露内部信息 | 新增 | `Scenario_Mcp_ToolFailureIsReportedToModelWithoutLeakingServerInternals` |
| MCP-05 | 外部工具按 harness 命名规则暴露 | 已有（门控） | `OpenCodeTests` |
| MCP-06 | 停用工具只隐藏自身，同 server 其他工具可用 | 新增 | `Scenario_Mcp_DisabledToolsAreHiddenWhileSiblingToolsStayAvailable` |
| MCP-07 | 同名 server 冲突时各自可调用自己的工具 | 已有（门控） | `OpenCodeTests` |
| MCP-08 | 保留名 server 不能顶替平台工具 | 已有（门控） | `OpenCodeTests` |
| MCP-09 | 取消整轮会打断进行中的外部工具调用 | 新增 | `Scenario_Mcp_CancellingTheTurnCutsOffTheExternalToolCall` |
| MCP-10 | 工具桥按轮注册独立 bearer，轮次结束即吊销 | 新增 | `Scenario_Mcp_ToolBridgeIsPerTurnAndRevokedWithTheTurn` |
| MCP-11 | 停用 server 隐藏并在恢复后还原 | 已有（门控） | `OpenCodeTests` |
| MCP-12 | 工具桥要求本轮 bearer 且取消后拒绝 | 已有（门控） | `RuntimeBoundaryTests` |
| MCP-13 | 一个桥端点服务并发轮次且工具集隔离 | 已有（门控） | `RuntimeBoundaryTests` |
| MCP-14 | 桥挂载主站端口且无额外监听 | 已有（门控） | `RuntimeBoundaryTests` |
| MCP-15 | MCP 定义解析：归属、内联与凭据仅在运行时解析 | 已有 | `McpFeatureFactoryTests` |
| MCP-16 | 连接诊断不返回部分目录或远端错误 | 已有 | `ConfigurationEndpointTests.Mcp` |
| MCP-17 | 工具策略拒绝归一化冲突并剥离密钥 | 已有 | `ConfigurationEndpointTests.Mcp` |
| MCP-18 | 保留名不透传给 harness | 已有 | `OpenCodeSkillsTests` |
| MCP-19 | 未授权的 server 不暴露 | 已有 | `McpFeatureFactoryTests` |
| MCP-20 | 旧 SSE 传输的外部 server 端到端 | 缺口 | 运行时不支持旧 SSE，测试 server 仅提供 Streamable HTTP |

### RAG（15）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| RAG-01 | 检索按调用方租户过滤 | 新增 | `Scenario_Rag_SearchIsFilteredByTheCallersTenant` |
| RAG-02 | 知识库工具的参数、空结果与错误信封 | 已有 | `RagCapabilitySourceTests` |
| RAG-03 | limit 控制返回条数（默认 3） | 新增 | `Scenario_Rag_LimitControlsTheNumberOfExcerpts` |
| RAG-04 | 无文档与 ACL 不允许时给出明确的空结果 | 新增 | `Scenario_Rag_NoAccessibleDocumentsYieldsAnExplicitEmptyAnswer` |
| RAG-05 | 检索失败降级为零结果并留告警 | 新增 | `Scenario_Rag_RetrievalFailureDegradesToEmptyResultWithAWarning` |
| RAG-06 | 写入带租户元数据并可被检回 | 新增 | `Scenario_Rag_IndexedDocumentsBecomeSearchableWithinTheirTenant` |
| RAG-07 | 未开启知识库的 Agent 不暴露检索工具 | 新增 | `Scenario_Rag_DisabledAgentDoesNotExposeTheKnowledgeBaseTool` |
| RAG-08 | 缺少 query 返回可行动的错误信封 | 新增 | `Scenario_Rag_MissingQueryIsRejectedWithAnActionableErrorEnvelope` |
| RAG-09 | RAGFlow 适配器按知识库隔离租户 | 新增 | `Scenario_Rag_RagFlowAdapterIsolatesTenantsByKnowledgeBase` |
| RAG-10 | 实例作用域与撤销移除发现和查询 | 已有 | `RagScopeTests` |
| RAG-11 | 注册表实例的密钥引用在检索前解析 | 新增 | `Scenario_Rag_RegistryInstanceResolvesItsSecretReferenceBeforeSearching` |
| RAG-12 | 实例列表只含可访问 Agent | 已有 | `ConfigurationEndpointTests.Ownership` |
| RAG-13 | 管理响应脱敏内嵌 RAG 密钥 | 已有 | `ManagementEndpointExtensionsTests` |
| RAG-14 | 真实 Qdrant/RAGFlow 服务端到端 | 缺口 | 需要外部向量库，本套件以可控服务替代 |
| RAG-15 | 向量检索相关性 | 缺口 | Qdrant 适配器当前不发送查询向量，无法验证语义排序 |

### 文件（10）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| FILE-01 | 上传文件可被工具读取并作为工作区文件交给模型 | 新增 | `Scenario_File_UploadIsReadableByToolsAndSentToTheModelAsAWorkspaceFile` |
| FILE-02 | 工具写入的文件可发布下载，对其他用户/租户不可见 | 新增 | `Scenario_File_WrittenFileIsPublishedDownloadableAndInvisibleToOtherUsers` |
| FILE-03 | 仅 outputs/ 下的成品可导出，中间产物不入库 | 新增 | `Scenario_File_OnlyFinishedOutputsAreExported_AndOnlyWhileTheTurnIsAlive` |
| FILE-04 | 上传、读取、大小与租户隔离 | 已有 | `FileAssetServiceTests` |
| FILE-05 | 分享链接的受众、有效期与下载上限 | 已有 | `FileShareServiceTests` |
| FILE-06 | S3 对象存储下的上传/原生处理/导出/下载与冷启动恢复 | 已有（门控） | `OpenCodeFileExchangeTests` |
| FILE-07 | 工作区导出拒绝 outputs/ 之外、空与超大文件和链接 | 已有 | `OpenCodeWorkspaceFilesTests` |
| FILE-08 | 上传仅接受包含一个文件的有效表单 | 新增 | `Scenario_File_UploadRequiresExactlyOneFile` |
| FILE-09 | download_file 从公网地址拉取文件 | 缺口 | CI 无出网，且下载器拒绝回环地址 |
| FILE-10 | 文件工具的错误信封与参数校验 | 已有 | `FileAssetCapabilitySourceTests` |

### 会话（15）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| CONV-01 | 多轮续聊保留历史并写入运行时标题 | 新增 | `Scenario_Conversation_MultiTurnChatKeepsHistoryAndRuntimeTitle` |
| CONV-02 | 重建 HTTP 宿主，复用会话存储与磁盘状态后可续聊 | 新增 | `Scenario_Conversation_HistorySurvivesAnEngineRestart` |
| CONV-03 | 详情/列表/搜索与重连端点读取已持久化会话 | 新增 | `Scenario_Conversation_DetailAndReconnectEndpointsServeThePersistedConversation` |
| CONV-04 | 订阅者取消不影响生产者与其他订阅者 | 已有 | `ConversationRunRegistryTests` |
| CONV-05 | 客户端停止生成：无 error 帧与错误日志，会话 Cancelled | 已有 | `SseToolStreamingTests` |
| CONV-06 | 断线后的详情与回放保留输入与原始 TraceId | 已有 | `ConversationRecoveryEndpointTests` |
| CONV-07 | 关闭保活每轮回收进程；保活时追问复用进程 | 新增 | `Scenario_Conversation_ProcessIsRecycledAfterTheTurnUnlessKeptAlive` |
| CONV-08 | 切换到 Pi：平台工具经桥执行、历史保留、非白名单租户与未知运行时被拒 | 新增 | `Scenario_Conversation_PiRuntimeRunsPlatformToolsThroughTheBridgeAndKeepsHistory` |
| CONV-09 | 引擎与进程重启后恢复原生会话历史 | 已有（门控） | `OpenCodeKeepAliveTests` |
| CONV-10 | 冷启动后的自动压缩保留原生压缩上下文 | 已有（门控） | `OpenCodeKeepAliveTests` |
| CONV-11 | 删除会话：仅所有者可删，软删除后不可见 | 新增 | `Scenario_Conversation_DeleteRemovesTheConversationForItsOwnerOnly` |
| CONV-12 | 会话路由在所有执行状态下强制所有权 | 已有 | `ConversationOwnershipEndpointTests` |
| CONV-13 | 重连回放进行中的轮次且不再启动一轮 | 新增 | `Scenario_Conversation_ReconnectReplaysTheActiveRunWithoutStartingAnother` |
| CONV-14 | 会话存储的追加、版本冲突与压缩记录 | 已有 | `ConversationSessionStoreTests` |
| CONV-15 | 平台侧手动/自动摘要压缩接口 | 缺口 | 平台已移除该路径，压缩由 OpenCode 原生负责（见 CONV-10） |

### 组合（20）

| 编号 | 场景 | 覆盖 | 用例 |
|---|---|---|---|
| COMBO-01 | 综合闭环：订单 → 政策 → 报表 Skill 真实计算 → 导出下载 300/480 → 跨租户不可见 | 新增 | `Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant` |
| COMBO-02 | MCP + RAG：同一轮内外取数并按租户过滤 | 新增 | 同上 |
| COMBO-03 | Skill + MCP：Skill 说明驱动外部工具调用 | 新增 | `Scenario_Combined_SkillInstructionsDriveExternalToolCalls` |
| COMBO-04 | Skill + 文件：脚本产物经平台导出下载 | 新增 | 同 COMBO-01 |
| COMBO-05 | 文件 + 模型切换：换模型后文件仍可读 | 新增 | `Scenario_Combined_UploadedFileStaysReadableAfterSwitchingTheModel` |
| COMBO-06 | 权限变更：收回 scope 只移除受影响的能力 | 新增 | `Scenario_Combined_RevokingScopesMidWayRemovesOnlyTheAffectedCapabilities` |
| COMBO-07 | 异常：依赖故障不产出报表，下一轮恢复 | 新增 | `Scenario_Combined_DependencyFailureProducesNoReportAndTheNextTurnRecovers` |
| COMBO-08 | 从会话读取已上传的原文入库，7% 佣金合计 420，缺少比例不产出报表 | 新增 | `Scenario_Combined_UploadedPolicyFeedsTheKnowledgeBaseAndThenTheReport` |
| COMBO-09 | 并发：两租户同时得到各自的订单、政策与报表 | 新增 | `Scenario_Combined_ConcurrentTenantsGetTheirOwnOrdersPoliciesAndReports` |
| COMBO-10 | 工具失败隔离 | 已有 | `ToolFailureIsolationTests` |
| COMBO-11 | 工具并发规则 | 已有 | `ToolConcurrencyTests` |
| COMBO-12 | 附件与审计标签 | 已有 | `AuditAttachmentTests` |
| COMBO-13 | 多能力组合与重复工具名 | 已有 | `AgentFeatureCompositionTests` |
| COMBO-14 | 取消 + 外部工具：取消传播到进行中的外部调用 | 新增 | `Scenario_Mcp_CancellingTheTurnCutsOffTheExternalToolCall` |
| COMBO-15 | 超时 + 恢复：超时后运行时可继续服务 | 新增 | `Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers` |
| COMBO-16 | 审批 + 工具执行 | 已有 | `ToolApprovalExecutionTests`、`ApprovalEndpointsTests` |
| COMBO-17 | 审计导出：工具桥与回放标签 | 已有 | `TurnAuditExportTests` |
| COMBO-18 | 共享进程下并行会话的工具与文件作用域隔离 | 已有（门控） | `OpenCodeSharedSessionsTests` |
| COMBO-19 | Router 真实转发到 Engine 的部署级联调 | 缺口 | 需要 Router + Engine 同时运行的网络环境 |
| COMBO-20 | 审计网关（OTLP/Langfuse）端到端 | 缺口 | 需要外部采集网关 |

## 业务闭环说明

`Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant` 是端到端的完整业务闭环，测试不模拟任何最终结果：

1. 模型调用外部 MCP 订单系统，取回 Alice / Bob / Carol 的订单。tenant-a 分别为 1000 / 2000 / 3000，tenant-b 分别为 2000 / 3000 / 1000。
2. 模型调用平台知识库工具，取回本租户的佣金政策：tenant-a 为 5%，tenant-b 为 8%（同一集合、同一批文档，仅靠平台下发的租户过滤隔离）。
3. 模型把两段工具输出**原样**交给报表 Skill 附带的 Python 脚本；脚本在运行时工作区里真实执行，逐笔计算佣金并写出 `outputs/commission_report.csv`。
4. 模型调用 `publish_files`；测试通过 `GET /api/v1/agent/files/{fileId}/download` 下载文件并按 CSV 解析：tenant-a 佣金 50 / 100 / 150、合计 **300.00**；tenant-b 为 160 / 240 / 80、合计 **480.00**。
5. 跨租户不可见：对方租户下载同一文件返回 404，文件元数据同样 404。

## 验证备注

以下为编写场景时在真实运行时上观察到并已由用例固定的行为：

- OpenCode 2.x 对 429 与 5xx 的模型响应会按退避重试（约 80 秒）后才定性，等待期间平台持续下发 SSE 心跳；401 不重试。
- `MODEL-14` 在首个 SSE 帧尚未完整送达时断开，允许 OpenCode 自动重试并保存完整回答。
- `MODEL-18` 等待 HTTP 客户端实际读到正文再断开。此时 SSE 无法撤回正文，若 OpenCode 发出 `provider.transport` 重试通知，当前轮以 `LlmConnectionFailed` 失败，保留已发送片段且不拼接新回答。用户可显式续聊。
- 未识别形态的 provider 错误（500）沿用通用执行失败码：SSE `type` 带分类，持久化消息记 `Failed` 状态但 `Error.Code` 为空。
- Pi 的每次模型步骤各落一条 assistant 消息（工具调用步骤正文为空）；Pi 把工具按需暴露，模型需先调用 `tool_search`。
- OpenCode 2.x 把宿主放行的 `bash` 以 `shell` 名称提供给模型，并在连接 MCP server 时先探测非标准的 `server/discover`。
- `FILE-08` 覆盖空 multipart、没有文件、多个文件、非表单及缺少 boundary。均返回 400 且不创建文件。
