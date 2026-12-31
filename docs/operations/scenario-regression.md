# 场景回归测试

OpenAgent 的自动化场景回归：以**真实 OpenCode / Pi 运行时 + 本地脚本模型 + 真实 HTTP/SSE** 驱动平台完整链路，覆盖权限、模型、Skill、MCP、RAG、文件、会话与组合共 132 个逻辑场景。不读取任何模型凭据，不访问付费模型。

下方覆盖矩阵同时供本地脚本和 CI 读取。新增场景时，在测试方法标注 `TestCategory` 和 `Scenario`，并在对应分类登记一行。分类编号范围由 `scripts/scenario-summary.py` 校验。

## 测试分层

| 层 | 含义 | 运行位置 | 门禁 |
|---|---|---|---|
| runtime（新增） | 真实 Kestrel + 真实认证 + 真实 OpenCode/Pi 进程的端到端场景，位于 `OpenCodeSseTests` 的分部文件，带 `TestCategory`（分类）与 `Scenario`（编号）特征 | Docker `runtime-tests` 目标 | 必测：失败、未执行、零通过均使门禁失败 |
| unit（已有） | 既有的进程内用例（xUnit + 测试替身），按测试名映射到场景 | 默认套件（CI backend 作业） | 必测：映射的用例必须存在且通过 |
| gated（已有） | 既有的环境门控用例（需要 OpenCode、S3 等） | 随 runtime 目标或本地显式开启 | 只映射，不单独强制 |
| gap | 当前无法在自动化中覆盖，矩阵中写明原因 | — | — |

运行时宿主 `ScenarioHost`（`Backend/tests/OpenAgent.Engine.Tests/Hosting/Scenarios/`）与生产宿主共用 `EnginePipelineExtensions`，包括 Application、运行时、流式会话注册，以及认证、错误处理、访问边界、工具桥、用户上下文、准入和 Agent 端点。PostgreSQL/Redis/S3 换成进程内存储；配置读取、授权、能力发现与执行链路均为生产实现。

测试中的外部依赖按以下方式运行。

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

# 全部 SSE 场景按方法名拆成 7 个并行分片运行（1–7；默认串行）
sh scripts/test-scenarios.sh all --shards 7 --require

# 只跑一类
sh scripts/test-scenarios.sh permission --require
sh scripts/test-scenarios.sh combined --require

# 进程内层（默认套件，不需要 OpenCode）
sh scripts/test-scenarios.sh unit --require

# 校验矩阵编号、分层和用例映射格式
sh scripts/test-scenarios.sh manifest
```

TRX 与 `summary.md` 输出到 `Backend/tests/OpenAgent.Engine.Tests/bin/scenario-results`（`--results DIR` 可改）。必测模式下由 `scripts/scenario-summary.py --require` 判定：带场景编号的用例必须全部通过，每个映射的类或方法都必须有结果且全部通过。每个测试的不同参数按矩阵中的最少用例数核对。TRX 不包含场景编号，按类名和方法名核对。

默认构建 Debug，设置 `CONFIGURATION=Release` 切换到 Release。已有对应构建时可加 `--no-build`。设置 `OPENAGENT_REQUIRE_SCENARIOS=1` 等同于传入 `--require`。

未配置 OpenCode 时，直接执行 `dotnet test Backend/OpenAgent.sln` 仍会跳过运行时用例。分类脚本在运行时层零通过时始终返回非零。建议使用 `--require` 同时检查缺失和部分跳过。

## CI

- **backend 作业**（`ci.yml`）：`sh scripts/test-scenarios.sh unit --no-build --require`，Release 构建后并行运行各测试项目的默认套件（独立 `dotnet test` 进程与 TRX），上传各项目 TRX 与 `summary.md`，并以 `--require` 核对 unit 层场景。
- **OpenCode 回归门禁**（`opencode.yml`）用两个并行作业分别构建 `runtime-results` 与 `sse-results` 目标（共享只准备运行时依赖与发布产物的 `test-base` 阶段；runtime 作业编译 Runtime.Tests，sse 作业基于 `test-base` 直接编译 Engine.Tests，不再重复编译 Runtime.Tests），在独立 runner 上分别运行 `scripts/test-runtime.sh runtime` 与 `scripts/test-runtime.sh sse`，消除两个套件争用同一 runner 的 CPU。Runtime.Tests 按方法与测试类拆成四个耗时接近的分片并行执行（前三片显式列出选择器，第四片用排除式过滤兜底，确保已有与新增用例恰好落入一片），各自写 `runtime*.trx`；每个分片报告都会校验非空，汇总校验同时核对 runtime 需 4 份、sse 需 7 份 TRX，任一片失败、退出码缺失、报告缺失或为空都会使门禁失败。MODEL-09 的 401/429/500 是三个独立场景用例，SSE 场景按方法名拆成 7 个分片并行运行（`--shards 7`）：429、500 与 45 秒超时的 MODEL-12 各自独占一片（先启动以错开冷启动峰值），其余拆成模型与 `HttpSse_*`/文件/组合依赖失败、权限/MCP/RAG 禁用知识库工具、RAG/会话、Skill/组合四个耗时接近的 CPU 分片；等待型分片启动后延迟 2 秒再启动 CPU 分片，避免并发的 OpenCode/MCP 冷启动超过 2 秒启动宽限。RAG-09 若首轮模型请求因该瞬态未携带平台工具，会在同一会话重试一轮，仍缺工具时断言失败；各分片 TRX 汇总到同一 `summary.md`，`--require` 仍核对全部映射用例。CI 禁用两个测试阶段的缓存，两个目标仅导出各自报告和退出码；测试程序集编译与执行统一使用 Release 配置，复用 build 阶段已编译的 Release 发布依赖并提升测试执行速度。仅 main 分支 push 由 runtime 作业写入专用 `buildcache-main` registry 缓存（zstd 压缩、导出失败不阻断门禁），PR、dev 与发布 tag 只读或不写，避免其他分支覆盖主分支缓存。任一套件失败、退出码缺失、TRX 或汇总缺失都会使门禁失败，已有报告仍会上传。本地 `docker build --target runtime-tests` 先运行 Runtime.Tests 再运行分片后的 SSE 场景，`runtime-test-results` 目标继续合并导出两份报告。
- 仅修改 `docs/`、`deploy/`、根目录 `README.md` 或 `AGENTS.md`，或仅修改与 `Engine.Tests`/`Runtime.Tests` 无引用与源码链接的单元测试项目（`Framework.Tests`、`Contracts.Tests`、`Architecture.Tests`、`Runtime.Acp.Tests`、`Router.Tests`）的 PR，仍运行后端和部署检查并跳过真实运行时回归（`opencode` 作业快速成功收尾）。覆盖矩阵 `docs/operations/scenario-regression.md` 有变更、其他测试目录或共享源码/脚本有变更、无法确认改动范围、推送到 dev/main 或发布时均运行完整门禁。
- CI 不调用付费模型。

## 真实模型 Smoke（可选）

`LiveModelSmokeTests` 是显式开启的付费模型冒烟：同时设置 `OPENAGENT_RUN_LIVE_MODEL=1`、`OPENAGENT_TEST_OPENCODE` 与模型 Key 环境变量 `OPENAGENT_TEST_GLM_KEY` 后，通过 `dotnet test Backend/tests/OpenAgent.Engine.Tests --filter FullyQualifiedName~LiveModelSmokeTests` 单独运行。分类运行器 `scripts/test-scenarios.sh` 会在子进程中清除付费开关和密钥。缺少开关或 OpenCode 时跳过，显式开启后缺少密钥会失败。CI 不设置付费开关或模型密钥。它只验证真实模型经 OpenCode 返回并持久化一句话，不属于编号场景，结果不进入覆盖汇总。

## 覆盖矩阵

每行登记一个场景。多个测试用半角逗号分隔，每个测试都要达到该行的最少用例数。缺口在场景列说明原因。

### 权限（20）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| PERM-01 | scope/scp/permissions 声明授予 Agent、模型与工具 | runtime | 3 | `Scenario_Permission_ScopeClaimGrantsAgentModelAndTools` |
| PERM-02 | 授权门对未授权请求抛 PermissionDenied | unit | 1 | `AgentAuthorizationExtensionsTests.EnsureAgentAuthorizedAsync_Deny_ThrowsAgentException` |
| PERM-03 | Bearer API Key 建立可信身份与声明 | unit | 1 | `ApiKeyAuthenticationHandlerTests.AuthenticateAsync_ValidApiKey_EstablishesTrustedIdentity` |
| PERM-04 | Admin 角色无需 scope | runtime | 1 | `Scenario_Permission_AdminRoleNeedsNoScopes` |
| PERM-05 | 缺少 scope / 仅有普通角色被拒绝且无副作用 | runtime | 3 | `Scenario_Permission_MissingScopeIsDeniedWithoutSideEffects` |
| PERM-06 | agent.admin scope 等价于管理员 | runtime | 2 | `Scenario_Permission_AdminScopeGrantsEverything` |
| PERM-07 | 匿名与未知 Key 返回 401 | runtime | 2 | `Scenario_Permission_AnonymousOrUnknownKeyIsUnauthorized` |
| PERM-08 | Key 被撤销后立即失效 | runtime | 1 | `Scenario_Permission_RevokedKeyStopsFurtherRequests` |
| PERM-09 | 两轮之间收回 scope：下一轮被拒且历史不变 | runtime | 1 | `Scenario_Permission_ScopeRevokedBetweenTurns_DeniesNextTurnAndKeepsHistory` |
| PERM-10 | 缺少 tool.use：工具不下发但对话可用 | runtime | 1 | `Scenario_Permission_WithoutToolUseScope_ToolsAreHiddenButChatWorks` |
| PERM-11 | 缺少 invoke：工具可见但调用被拒且不泄露数据 | runtime | 1 | `Scenario_Permission_WithoutInvokeScope_ToolIsListedButInvocationDenied` |
| PERM-12 | 会话按租户与用户隔离（详情/取消/列表） | runtime | 1 | `Scenario_Permission_ConversationsAreIsolatedPerTenantAndUser` |
| PERM-13 | X-Tenant-Id 与令牌租户冲突被拒绝 | runtime | 2 | `Scenario_Permission_TenantHeaderConflictingWithTokenIsRejected` |
| PERM-14 | 两租户使用同一会话 ID 不共享记录与运行时上下文 | runtime | 1 | `Scenario_Permission_SameConversationIdInTwoTenants_NeverSharesRecordOrRuntimeContext` |
| PERM-15 | 缺少 mcp.use：外部 MCP server 不下发给运行时 | runtime | 1 | `Scenario_Permission_WithoutMcpUseScope_ExternalServersAreNotPassedToTheRuntime` |
| PERM-16 | 缺少 skill.use：Skill 与其读取工具不可用 | runtime | 1 | `Scenario_Permission_WithoutSkillUseScope_SkillsAndTheirReaderToolAreUnavailable` |
| PERM-17 | 直连请求伪造内部契约头被拒绝且无副作用 | runtime | 1 | `Scenario_Permission_DirectRequestCannotForgeInternalContract` |
| PERM-18 | 角色策略限制的 Agent 在加载配置前被拒 | unit | 1 | `AgentRuntimeResolverTests.ResolveAsync_RestrictedAgent_ThrowsBeforeLoadingConfiguration` |
| PERM-19 | 管理端点缺少管理员角色返回 403 | unit | 1 | `RoleAccessEndpointsTests.Routes_WithoutAdministratorRole_Return403AndKeepTheStoreUntouched` |
| PERM-20 | 非管理员不能读取或修改系统配置 | unit | 1 | `ConfigurationEndpointTests.Settings_NonAdminCannotReadOrWriteConfiguration` |

### 模型（16）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| MODEL-01 | 请求未指定时使用 Agent 默认模型连接 | runtime | 1 | `Scenario_Model_AgentDefaultProfileIsUsedWhenRequestSelectsNothing` |
| MODEL-02 | 默认连接悬空回落内嵌模型；都没有则报缺少配置 | runtime | 2 | `Scenario_Model_FallsBackToInlineModelOrReportsMissingDefault` |
| MODEL-03 | 请求显式选择 Profile 覆盖默认连接 | runtime | 1 | `Scenario_Model_SelectedProfileOverridesAgentDefault` |
| MODEL-04 | 不存在或他租户的 Profile 在触达模型前失败 | runtime | 2 | `Scenario_Model_UnknownOrForeignProfileFailsBeforeAnyModelCall` |
| MODEL-07 | 会话中途切换 Profile 并保留历史 | runtime | 1 | `Scenario_Model_SwitchingProfileMidConversationKeepsHistory` |
| MODEL-08 | 缺少 model.invoke 在触达模型前被拒 | runtime | 1 | `Scenario_Model_WithoutModelInvokeScope_IsDeniedBeforeContactingProvider` |
| MODEL-09 | provider 401/429/500 的分类、脱敏与重试心跳 | runtime | 1 | `Scenario_Model_ProviderAuthFailureIsClassifiedWithoutLeakingRemoteBodies`, `Scenario_Model_ProviderRateLimitIsClassifiedWithoutLeakingRemoteBodies`, `Scenario_Model_ProviderServerErrorIsClassifiedWithoutLeakingRemoteBodies` |
| MODEL-10 | 上下文超限分类与持久化原因 | unit | 1 | `ContextOverflowStreamingTests` |
| MODEL-11 | 连接/TLS/模型不存在等 provider 错误分类且不泄露原文 | unit | 1 | `OpenCodeErrorClassifierTests.Classify_NeverLeaksRawProviderBodyAndKeepsNoInnerException` |
| MODEL-12 | 轮次超时停止运行时并在下一轮恢复 | runtime | 1 | `Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers` |
| MODEL-13 | 用户取消：持久化 Cancelled 且无 error 帧 | runtime | 1 | `Scenario_Model_UserCancelStopsTheRunAndPersistsCancelledState` |
| MODEL-14 | provider 在 SSE 帧完成前断流：重试并只保存完整回答 | runtime | 1 | `Scenario_Model_BrokenProviderStreamNeverPersistsPartialOutputAsAFinalAnswer` |
| MODEL-15 | 真实请求携带所选模型、连接密钥与授权工具表 | runtime | 1 | `Scenario_Model_RealRequestCarriesSelectedModelKeyAndOnlyAuthorizedTools` |
| MODEL-16 | 并发会话互不影响；同一会话并发被拒 | runtime | 1 | `Scenario_Model_ConcurrentConversationsRunIndependentlyAndSameConversationIsExclusive` |
| MODEL-17 | 模型目录只列出本租户且调用方有权使用的连接 | runtime | 1 | `Scenario_Model_CatalogListsOnlyOwnTenantProfilesAuthorizedForTheCaller` |
| MODEL-18 | 客户端收到正文后断流，标记失败且允许显式续聊 | runtime | 1 | `Scenario_Model_DisconnectAfterDeliveredContent` |

### Skill（15）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| SKILL-01 | 包物化进工作区，附属文件可读，包内路径逃逸被拒 | runtime | 1 | `Scenario_Skill_PackageIsMaterializedAndAttachedFilesAreReadable` |
| SKILL-02 | 多包各自独立目录且内容不串包 | runtime | 1 | `Scenario_Skill_MultiplePackagesKeepSeparateDirectoriesAndFiles` |
| SKILL-03 | 可用 Skill 集合按归属与旧绑定解析 | unit | 1 | `AgentSkillsProviderFactoryTests` |
| SKILL-04 | 发布新版本后下一轮使用新内容 | runtime | 1 | `Scenario_Skill_NewPackageVersionIsUsedOnTheNextTurn` |
| SKILL-05 | 包被复制进运行时工作区供原生工具真实执行 | runtime | 1 | `Scenario_Skill_PackageIsCopiedIntoTheRuntimeWorkspaceForNativeTools` |
| SKILL-06 | 包按进程缓存，后续轮次与其他用户零下载复用 | runtime | 1 | `Scenario_Skill_PackageIsCachedPerProcessAndReusedByLaterTurnsAndOtherUsers` |
| SKILL-07 | 他租户对象键被拒绝，同内容包按租户独立物化 | runtime | 1 | `Scenario_Skill_AnotherTenantsPackageStorageKeyIsRejectedAndNeverShared` |
| SKILL-08 | 撤销目录项后后续轮次不再下发 | runtime | 1 | `Scenario_Skill_RevokingACatalogEntryRemovesItFromLaterTurns` |
| SKILL-09 | 包文件被篡改时校验失败且不进入运行时 | runtime | 1 | `Scenario_Skill_TamperedPackageFileFailsIntegrityCheckBeforeReachingTheRuntime` |
| SKILL-10 | 上传归一化与发布目录 | unit | 1 | `SkillPackageManagementServiceTests.UploadAsync_StripsWrapperDirectoryFromStoredLayout` |
| SKILL-11 | 包校验：frontmatter、不安全路径、大小与数量上限 | unit | 1 | `AgentSkillPackageArchiveTests` |
| SKILL-12 | 内容寻址缓存、并发提交与淘汰 | unit | 1 | `SkillPackageCacheTests` |
| SKILL-13 | 安装包写入对象存储并更新 Agent 绑定 | unit | 1 | `SkillPackageManagementServiceTests.InstallAsync_WritesPackageToObjectStorageAndUpdatesAgent` |
| SKILL-14 | Skill 内容变化重建工作区且不污染缓存 | gated | 1 | `OpenCodeKeepAliveTests.ChangedSkillContent_RebuildsWorkspace`, `OpenCodeSkillsTests.Materialize_WorkspaceMutationDoesNotModifyCachedPackage` |
| SKILL-15 | 工作区物化：链接拒绝、名称校验、取消与指纹 | gated | 1 | `OpenCodeSkillsTests.Materialize_`, `OpenCodeSkillsTests.Fingerprint_` |

### MCP（20）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| MCP-01 | 外部工具返回业务数据并携带租户凭据 | runtime | 1 | `Scenario_Mcp_ExternalToolReturnsBusinessDataWithTenantCredential` |
| MCP-02 | 租户凭据与 server 目录按租户隔离 | runtime | 2 | `Scenario_Mcp_TenantCredentialAndServerCatalogAreIsolatedPerTenant` |
| MCP-03 | 参数往返、业务错误与中文特殊字符 | runtime | 1 | `Scenario_Mcp_ToolArgumentsRoundTripAndBusinessErrorReachesModel` |
| MCP-04 | 工具级错误与 server 异常上报且不泄露内部信息 | runtime | 2 | `Scenario_Mcp_ToolFailureIsReportedToModelWithoutLeakingServerInternals` |
| MCP-05 | 外部工具按 harness 命名规则暴露 | gated | 1 | `OpenCodeTests.ExternalMcp_ToolsAreExposedUnderTheHarnessToolName` |
| MCP-06 | 停用工具只隐藏自身，同 server 其他工具可用 | runtime | 1 | `Scenario_Mcp_DisabledToolsAreHiddenWhileSiblingToolsStayAvailable` |
| MCP-07 | 同名 server 冲突时各自可调用自己的工具 | gated | 1 | `OpenCodeTests.ExternalMcpWithCollidingNames_BothServersCanCallTheirOwnTools` |
| MCP-08 | 保留名 server 不能顶替平台工具 | gated | 1 | `OpenCodeTests.ExternalMcpWithReservedName_DoesNotShadowPlatformTools` |
| MCP-09 | 取消整轮会打断进行中的外部工具调用 | runtime | 1 | `Scenario_Mcp_CancellingTheTurnCutsOffTheExternalToolCall` |
| MCP-10 | 工具桥按轮注册独立 bearer，轮次结束即吊销 | runtime | 1 | `Scenario_Mcp_ToolBridgeIsPerTurnAndRevokedWithTheTurn` |
| MCP-11 | 停用 server 隐藏并在恢复后还原 | gated | 1 | `OpenCodeTests.ToolPolicy_OnlyHidesDisabledServerAndRestoresOnRestart` |
| MCP-12 | 工具桥要求本轮 bearer 且取消后拒绝 | gated | 1 | `RuntimeBoundaryTests.Bridge_RequiresItsOwnBearerTokenAndRevokesAccessOnCancellation` |
| MCP-13 | 一个桥端点服务并发轮次且工具集隔离 | gated | 1 | `RuntimeBoundaryTests.Bridge_ServesConcurrentTurnsFromOneEndpointWithIsolatedToolsets` |
| MCP-14 | 桥挂载主站端口且无额外监听 | gated | 1 | `RuntimeBoundaryTests.Bridge_MountedOnHostServesToolsWithoutExtraListener` |
| MCP-15 | MCP 定义解析：归属、内联与凭据仅在运行时解析 | unit | 1 | `McpFeatureFactoryTests.CreateAsync_ResolvesTenantTokenOnlyForRuntime` |
| MCP-16 | 连接诊断不返回部分目录或远端错误 | unit | 1 | `ConfigurationEndpointTests.McpTest_ListFailureKeepsHandshakeMetadataButNeverReturnsPartialCatalogOrRemoteErrors` |
| MCP-17 | 工具策略拒绝归一化冲突并剥离密钥 | unit | 1 | `ConfigurationEndpointTests.ToolPolicy_RejectsNormalizationCollisionsAndStripsSecrets` |
| MCP-18 | 保留名不透传给 harness | unit | 1 | `AcpSessionMcpTests.Map_ReservedName_IsNotPassedToHarness` |
| MCP-19 | 未授权的 server 不暴露 | unit | 1 | `McpFeatureFactoryTests.CreateAsync_UnauthorizedServer_IsNotExposed` |
| MCP-20 | 旧 SSE 传输的外部 server 端到端：运行时不支持旧 SSE，测试 server 仅提供 Streamable HTTP | gap | 0 | — |

### RAG（15）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| RAG-01 | 检索按调用方租户过滤 | runtime | 2 | `Scenario_Rag_SearchIsFilteredByTheCallersTenant` |
| RAG-02 | 知识库工具的参数、空结果与错误信封 | unit | 1 | `RagCapabilitySourceTests` |
| RAG-03 | limit 控制返回条数（默认 3） | runtime | 2 | `Scenario_Rag_LimitControlsTheNumberOfExcerpts` |
| RAG-04 | 无文档与 ACL 不允许时给出明确的空结果 | runtime | 2 | `Scenario_Rag_NoAccessibleDocumentsYieldsAnExplicitEmptyAnswer` |
| RAG-05 | 检索失败降级为零结果并留告警 | runtime | 1 | `Scenario_Rag_RetrievalFailureDegradesToEmptyResultWithAWarning` |
| RAG-06 | 写入带租户元数据并可被检回 | runtime | 1 | `Scenario_Rag_IndexedDocumentsBecomeSearchableWithinTheirTenant` |
| RAG-07 | 未开启知识库的 Agent 不暴露检索工具 | runtime | 1 | `Scenario_Rag_DisabledAgentDoesNotExposeTheKnowledgeBaseTool` |
| RAG-08 | 缺少 query 返回可行动的错误信封 | runtime | 1 | `Scenario_Rag_MissingQueryIsRejectedWithAnActionableErrorEnvelope` |
| RAG-09 | RAGFlow 适配器按知识库隔离租户 | runtime | 2 | `Scenario_Rag_RagFlowAdapterIsolatesTenantsByKnowledgeBase` |
| RAG-10 | 实例作用域与撤销移除发现和查询 | unit | 1 | `RagScopeTests` |
| RAG-11 | 注册表实例的密钥引用在检索前解析 | runtime | 1 | `Scenario_Rag_RegistryInstanceResolvesItsSecretReferenceBeforeSearching` |
| RAG-12 | 实例列表只含可访问 Agent | unit | 1 | `ConfigurationEndpointTests.RagRoutes_ListInstancesOnlyForAccessibleAgents` |
| RAG-13 | 管理响应脱敏内嵌 RAG 密钥 | unit | 1 | `ManagementEndpointExtensionsTests.Redact_RemovesEmbeddedRagSecret` |
| RAG-14 | 真实 Qdrant/RAGFlow 服务端到端：需要外部向量库，本套件以可控服务替代 | gap | 0 | — |
| RAG-15 | 向量检索相关性：Qdrant 适配器当前不发送查询向量，无法验证语义排序 | gap | 0 | — |

### 文件（10）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| FILE-01 | 上传文件可被工具读取并作为工作区文件交给模型 | runtime | 1 | `Scenario_File_UploadIsReadableByToolsAndSentToTheModelAsAWorkspaceFile` |
| FILE-02 | 工具写入的文件可发布下载，对其他用户/租户不可见 | runtime | 1 | `Scenario_File_WrittenFileIsPublishedDownloadableAndInvisibleToOtherUsers` |
| FILE-03 | 仅 outputs/ 下的成品可导出，中间产物不入库 | runtime | 1 | `Scenario_File_OnlyFinishedOutputsAreExported_AndOnlyWhileTheTurnIsAlive` |
| FILE-04 | 上传、读取、大小与租户隔离 | unit | 1 | `FileAssetServiceTests` |
| FILE-05 | 分享链接的受众、有效期与下载上限 | unit | 1 | `FileShareServiceTests` |
| FILE-06 | S3 对象存储下的上传/原生处理/导出/下载与冷启动恢复 | gated | 1 | `OpenCodeFileExchangeTests.HttpUpload_NativePython_ExportPublishAndDownload` |
| FILE-07 | 工作区导出拒绝 outputs/ 之外、空与超大文件和链接 | unit | 1 | `WorkspaceFilesTests.SnapshotAsync_RejectsPathsOutsideOutputs`, `WorkspaceFilesTests.SnapshotAsync_RejectsLinksAndSpecialFilesWithoutBlocking` |
| FILE-08 | 上传仅接受包含一个文件的有效表单 | runtime | 5 | `Scenario_File_UploadRequiresExactlyOneFile` |
| FILE-09 | download_file 从公网地址拉取文件：CI 无出网，且下载器拒绝回环地址 | gap | 0 | — |
| FILE-10 | 文件工具的错误信封与参数校验 | unit | 1 | `FileAssetCapabilitySourceTests` |

### 会话（15）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| CONV-01 | 多轮续聊保留历史并写入运行时标题 | runtime | 1 | `Scenario_Conversation_MultiTurnChatKeepsHistoryAndRuntimeTitle` |
| CONV-02 | 重建 HTTP 宿主，复用会话存储与磁盘状态后可续聊 | runtime | 1 | `Scenario_Conversation_HistorySurvivesAnEngineRestart` |
| CONV-03 | 详情/列表/搜索与重连端点读取已持久化会话 | runtime | 1 | `Scenario_Conversation_DetailAndReconnectEndpointsServeThePersistedConversation` |
| CONV-04 | 订阅者取消不影响生产者与其他订阅者 | unit | 1 | `ConversationRunRegistryTests.SubscriberCancellation_DoesNotCancelProducerOrOtherSubscribers` |
| CONV-05 | 客户端停止生成：无 error 帧与错误日志，会话 Cancelled | unit | 1 | `SseToolStreamingTests.Stream_ClientStopsGeneration_NoErrorFrameNoErrorLog_ConversationCancelled` |
| CONV-06 | 断线后的详情与回放保留输入与原始 TraceId | unit | 1 | `ConversationRecoveryEndpointTests.DisconnectedPost_ActiveOnlyDetailAndReplay_PreserveInputAndOriginalTrace` |
| CONV-07 | 关闭保活每轮回收进程；保活时追问复用进程 | runtime | 2 | `Scenario_Conversation_ProcessIsRecycledAfterTheTurnUnlessKeptAlive` |
| CONV-08 | 切换到 Pi：平台工具经桥执行、历史保留、非白名单租户与未知运行时被拒 | runtime | 1 | `Scenario_Conversation_PiRuntimeRunsPlatformToolsThroughTheBridgeAndKeepsHistory` |
| CONV-09 | 引擎与进程重启后恢复原生会话历史 | gated | 1 | `OpenCodeKeepAliveTests.CommittedSession_AfterEngineAndProcessRestart_RestoresNativeHistory` |
| CONV-10 | 冷启动后的自动压缩保留原生压缩上下文 | gated | 1 | `OpenCodeKeepAliveTests.AutoCompaction_AfterColdRestart_RetainsNativeCompressedContext` |
| CONV-11 | 删除会话：仅所有者可删，软删除后不可见 | runtime | 1 | `Scenario_Conversation_DeleteRemovesTheConversationForItsOwnerOnly` |
| CONV-12 | 会话路由在所有执行状态下强制所有权 | unit | 1 | `ConversationOwnershipEndpointTests.ConversationRoutes_AllExecutionStatuses_EnforceOwnership` |
| CONV-13 | 重连回放进行中的轮次且不再启动一轮 | runtime | 1 | `Scenario_Conversation_ReconnectReplaysTheActiveRunWithoutStartingAnother` |
| CONV-14 | 会话存储的追加、版本冲突与压缩记录 | unit | 1 | `ConversationSessionStoreTests` |
| CONV-15 | 平台侧手动/自动摘要压缩接口：平台已移除该路径，压缩由 OpenCode 原生负责（见 CONV-10） | gap | 0 | — |
| CONV-16 | 清除账号偏好后，后续模型请求保留会话历史并排除旧偏好 | runtime | 2 | `Scenario_Conversation_AccountMemoryClearsOldPreferences` |

### 组合（20）

| 编号 | 场景 | 层 | 最少用例数 | 测试类或方法 |
|---|---|---|---|---|
| COMBO-01 | 综合闭环：订单 → 政策 → 报表 Skill 真实计算 → 导出下载 300/480 → 跨租户不可见 | runtime | 1 | `Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant` |
| COMBO-02 | MCP + RAG：同一轮内外取数并按租户过滤 | runtime | 1 | `Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant` |
| COMBO-03 | Skill + MCP：Skill 说明驱动外部工具调用 | runtime | 1 | `Scenario_Combined_SkillInstructionsDriveExternalToolCalls` |
| COMBO-04 | Skill + 文件：脚本产物经平台导出下载 | runtime | 1 | `Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant` |
| COMBO-05 | 文件 + 模型切换：换模型后文件仍可读 | runtime | 1 | `Scenario_Combined_UploadedFileStaysReadableAfterSwitchingTheModel` |
| COMBO-06 | 权限变更：收回 scope 只移除受影响的能力 | runtime | 1 | `Scenario_Combined_RevokingScopesMidWayRemovesOnlyTheAffectedCapabilities` |
| COMBO-07 | 异常：依赖故障不产出报表，下一轮恢复 | runtime | 1 | `Scenario_Combined_DependencyFailureProducesNoReportAndTheNextTurnRecovers` |
| COMBO-08 | 从会话读取已上传的原文入库，7% 佣金合计 420，缺少比例不产出报表 | runtime | 2 | `Scenario_Combined_UploadedPolicyFeedsTheKnowledgeBaseAndThenTheReport` |
| COMBO-09 | 并发：两租户同时得到各自的订单、政策与报表 | runtime | 1 | `Scenario_Combined_ConcurrentTenantsGetTheirOwnOrdersPoliciesAndReports` |
| COMBO-10 | 工具失败隔离 | unit | 1 | `ToolFailureIsolationTests` |
| COMBO-11 | 工具并发规则 | unit | 1 | `ToolConcurrencyTests` |
| COMBO-12 | 附件与审计标签 | unit | 1 | `AuditAttachmentTests` |
| COMBO-13 | 多能力组合与重复工具名 | unit | 1 | `AgentFeatureCompositionTests` |
| COMBO-14 | 取消 + 外部工具：取消传播到进行中的外部调用 | runtime | 1 | `Scenario_Mcp_CancellingTheTurnCutsOffTheExternalToolCall` |
| COMBO-15 | 超时 + 恢复：超时后运行时可继续服务 | runtime | 1 | `Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers` |
| COMBO-16 | 审批 + 工具执行 | unit | 1 | `ToolApprovalExecutionTests`, `ApprovalEndpointsTests` |
| COMBO-17 | 审计导出：工具桥与回放标签 | unit | 1 | `TurnAuditExportTests` |
| COMBO-18 | 共享进程下并行会话的工具与文件作用域隔离 | gated | 1 | `OpenCodeSharedSessionsTests.ParallelConversations_ShareProcessAndKeepToolAndFileScopesSeparate` |
| COMBO-19 | Router 真实转发到 Engine 的部署级联调：需要 Router + Engine 同时运行的网络环境 | gap | 0 | — |
| COMBO-20 | 审计网关（OTLP/Langfuse）端到端：需要外部采集网关 | gap | 0 | — |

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
