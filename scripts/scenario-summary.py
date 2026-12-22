#!/usr/bin/env python3
"""场景回归汇总：读取 dotnet test 的 TRX，按场景清单核对覆盖与结果。

用法:
  scripts/scenario-summary.py --layer unit|runtime [--require] [--markdown FILE]
      [--check-doc docs/operations/scenario-regression.md] TRX_FILE_OR_DIR ...

清单（MANIFEST）是 131 个逻辑场景的唯一机器可读来源，每项为：
  (编号, 层, 标题, 用例名列表)
  runtime  新增的真实运行时用例（OpenCodeSseTests），必须在 runtime 层 TRX 中全部通过；
  unit     已有的进程内用例，必须在 unit 层 TRX 中全部通过；
  gated    已有的环境门控用例（需要 OpenCode、S3 等），只映射不强制；
  gap      当前无法在自动化中覆盖的场景，写明原因。
TRX 不包含自定义特征。运行时按方法名、进程内测试按类名或类名加方法名核对。
退出码非零表示：本层必测场景失败、未执行或零通过，或 TRX 里出现了清单之外的场景用例。
"""

import argparse
import glob
import os
import re
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
RUNTIME_PREFIX = "OpenCodeSseTests.Scenario_"

MANIFEST = {
    "permission": [
        ("PERM-01", "runtime", "scope/scp/permissions 声明授予 Agent、模型与工具", ["Scenario_Permission_ScopeClaimGrantsAgentModelAndTools"]),
        ("PERM-02", "unit", "授权门对未授权请求抛 PermissionDenied", ["AgentAuthorizationExtensionsTests.EnsureAgentAuthorizedAsync_Deny_ThrowsAgentException"]),
        ("PERM-03", "unit", "Bearer API Key 建立可信身份与声明", ["ApiKeyAuthenticationHandlerTests.AuthenticateAsync_ValidApiKey_EstablishesTrustedIdentity"]),
        ("PERM-04", "runtime", "Admin 角色无需 scope", ["Scenario_Permission_AdminRoleNeedsNoScopes"]),
        ("PERM-05", "runtime", "缺少 scope / 仅有普通角色被拒绝且无副作用", ["Scenario_Permission_MissingScopeIsDeniedWithoutSideEffects"]),
        ("PERM-06", "runtime", "agent.admin scope 等价于管理员", ["Scenario_Permission_AdminScopeGrantsEverything"]),
        ("PERM-07", "runtime", "匿名与未知 Key 返回 401", ["Scenario_Permission_AnonymousOrUnknownKeyIsUnauthorized"]),
        ("PERM-08", "runtime", "Key 被撤销后立即失效", ["Scenario_Permission_RevokedKeyStopsFurtherRequests"]),
        ("PERM-09", "runtime", "两轮之间收回 scope：下一轮被拒且历史不变", ["Scenario_Permission_ScopeRevokedBetweenTurns_DeniesNextTurnAndKeepsHistory"]),
        ("PERM-10", "runtime", "缺少 tool.use：工具不下发但对话可用", ["Scenario_Permission_WithoutToolUseScope_ToolsAreHiddenButChatWorks"]),
        ("PERM-11", "runtime", "缺少 invoke：工具可见但调用被拒且不泄露数据", ["Scenario_Permission_WithoutInvokeScope_ToolIsListedButInvocationDenied"]),
        ("PERM-12", "runtime", "会话按租户与用户隔离（详情/取消/列表）", ["Scenario_Permission_ConversationsAreIsolatedPerTenantAndUser"]),
        ("PERM-13", "runtime", "X-Tenant-Id 与令牌租户冲突被拒绝", ["Scenario_Permission_TenantHeaderConflictingWithTokenIsRejected"]),
        ("PERM-14", "runtime", "两租户使用同一会话 ID 不共享记录与运行时上下文", ["Scenario_Permission_SameConversationIdInTwoTenants_NeverSharesRecordOrRuntimeContext"]),
        ("PERM-15", "runtime", "缺少 mcp.use：外部 MCP server 不下发给运行时", ["Scenario_Permission_WithoutMcpUseScope_ExternalServersAreNotPassedToTheRuntime"]),
        ("PERM-16", "runtime", "缺少 skill.use：Skill 与其读取工具不可用", ["Scenario_Permission_WithoutSkillUseScope_SkillsAndTheirReaderToolAreUnavailable"]),
        ("PERM-17", "runtime", "直连请求伪造内部契约头被拒绝且无副作用", ["Scenario_Permission_DirectRequestCannotForgeInternalContract"]),
        ("PERM-18", "unit", "角色策略限制的 Agent 在加载配置前被拒", ["AgentRuntimeResolverTests.ResolveAsync_RestrictedAgent_ThrowsBeforeLoadingConfiguration"]),
        ("PERM-19", "unit", "管理端点缺少管理员角色返回 403", ["RoleAccessEndpointsTests.Routes_WithoutAdministratorRole_Return403AndKeepTheStoreUntouched"]),
        ("PERM-20", "unit", "非管理员不能读取或修改系统配置", ["ConfigurationEndpointTests.Settings_NonAdminCannotReadOrWriteConfiguration"]),
    ],
    "model": [
        ("MODEL-01", "runtime", "请求未指定时使用 Agent 默认模型连接", ["Scenario_Model_AgentDefaultProfileIsUsedWhenRequestSelectsNothing"]),
        ("MODEL-02", "runtime", "默认连接悬空回落内嵌模型；都没有则报缺少配置", ["Scenario_Model_FallsBackToInlineModelOrReportsMissingDefault"]),
        ("MODEL-03", "runtime", "请求显式选择 Profile 覆盖默认连接", ["Scenario_Model_SelectedProfileOverridesAgentDefault"]),
        ("MODEL-04", "runtime", "不存在或他租户的 Profile 在触达模型前失败", ["Scenario_Model_UnknownOrForeignProfileFailsBeforeAnyModelCall"]),
        ("MODEL-07", "runtime", "会话中途切换 Profile 并保留历史", ["Scenario_Model_SwitchingProfileMidConversationKeepsHistory"]),
        ("MODEL-08", "runtime", "缺少 model.invoke 在触达模型前被拒", ["Scenario_Model_WithoutModelInvokeScope_IsDeniedBeforeContactingProvider"]),
        ("MODEL-09", "runtime", "provider 401/429/500 的分类、脱敏与重试心跳", ["Scenario_Model_ProviderErrorsAreClassifiedWithoutLeakingRemoteBodies"]),
        ("MODEL-10", "unit", "上下文超限分类与持久化原因", ["ContextOverflowStreamingTests"]),
        ("MODEL-11", "unit", "连接/TLS/模型不存在等 provider 错误分类且不泄露原文", ["OpenCodeErrorClassifierTests.Classify_NeverLeaksRawProviderBodyAndKeepsNoInnerException"]),
        ("MODEL-12", "runtime", "轮次超时停止运行时并在下一轮恢复", ["Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers"]),
        ("MODEL-13", "runtime", "用户取消：持久化 Cancelled 且无 error 帧", ["Scenario_Model_UserCancelStopsTheRunAndPersistsCancelledState"]),
        ("MODEL-14", "runtime", "provider 在 SSE 帧完成前断流：重试并只保存完整回答", ["Scenario_Model_BrokenProviderStreamNeverPersistsPartialOutputAsAFinalAnswer"]),
        ("MODEL-15", "runtime", "真实请求携带所选模型、连接密钥与授权工具表", ["Scenario_Model_RealRequestCarriesSelectedModelKeyAndOnlyAuthorizedTools"]),
        ("MODEL-16", "runtime", "并发会话互不影响；同一会话并发被拒", ["Scenario_Model_ConcurrentConversationsRunIndependentlyAndSameConversationIsExclusive"]),
        ("MODEL-17", "runtime", "模型目录只列出本租户且调用方有权使用的连接", ["Scenario_Model_CatalogListsOnlyOwnTenantProfilesAuthorizedForTheCaller"]),
        ("MODEL-18", "runtime", "客户端收到正文后断流，标记失败且允许显式续聊", ["Scenario_Model_DisconnectAfterDeliveredContent"]),
    ],
    "skill": [
        ("SKILL-01", "runtime", "包物化进工作区，附属文件可读，包内路径逃逸被拒", ["Scenario_Skill_PackageIsMaterializedAndAttachedFilesAreReadable"]),
        ("SKILL-02", "runtime", "多包各自独立目录且内容不串包", ["Scenario_Skill_MultiplePackagesKeepSeparateDirectoriesAndFiles"]),
        ("SKILL-03", "unit", "可用 Skill 集合按归属与旧绑定解析", ["AgentSkillsProviderFactoryTests"]),
        ("SKILL-04", "runtime", "发布新版本后下一轮使用新内容", ["Scenario_Skill_NewPackageVersionIsUsedOnTheNextTurn"]),
        ("SKILL-05", "runtime", "包被复制进运行时工作区供原生工具真实执行", ["Scenario_Skill_PackageIsCopiedIntoTheRuntimeWorkspaceForNativeTools"]),
        ("SKILL-06", "runtime", "包按进程缓存，后续轮次与其他用户零下载复用", ["Scenario_Skill_PackageIsCachedPerProcessAndReusedByLaterTurnsAndOtherUsers"]),
        ("SKILL-07", "runtime", "他租户对象键被拒绝，同内容包按租户独立物化", ["Scenario_Skill_AnotherTenantsPackageStorageKeyIsRejectedAndNeverShared"]),
        ("SKILL-08", "runtime", "撤销目录项后后续轮次不再下发", ["Scenario_Skill_RevokingACatalogEntryRemovesItFromLaterTurns"]),
        ("SKILL-09", "runtime", "包文件被篡改时校验失败且不进入运行时", ["Scenario_Skill_TamperedPackageFileFailsIntegrityCheckBeforeReachingTheRuntime"]),
        ("SKILL-10", "unit", "上传归一化与发布目录", ["SkillPackageManagementServiceTests.UploadAsync_StripsWrapperDirectoryFromStoredLayout"]),
        ("SKILL-11", "unit", "包校验：frontmatter、不安全路径、大小与数量上限", ["AgentSkillPackageArchiveTests"]),
        ("SKILL-12", "unit", "内容寻址缓存、并发提交与淘汰", ["SkillPackageCacheTests"]),
        ("SKILL-13", "unit", "安装包写入对象存储并更新 Agent 绑定", ["SkillPackageManagementServiceTests.InstallAsync_WritesPackageToObjectStorageAndUpdatesAgent"]),
        ("SKILL-14", "gated", "Skill 内容变化重建工作区且不污染缓存", ["OpenCodeKeepAliveTests.ChangedSkillContent_RebuildsWorkspace", "OpenCodeSkillsTests.Materialize_WorkspaceMutationDoesNotModifyCachedPackage"]),
        ("SKILL-15", "gated", "工作区物化：链接拒绝、名称校验、取消与指纹", ["OpenCodeSkillsTests.Materialize_", "OpenCodeSkillsTests.Fingerprint_"]),
    ],
    "mcp": [
        ("MCP-01", "runtime", "外部工具返回业务数据并携带租户凭据", ["Scenario_Mcp_ExternalToolReturnsBusinessDataWithTenantCredential"]),
        ("MCP-02", "runtime", "租户凭据与 server 目录按租户隔离", ["Scenario_Mcp_TenantCredentialAndServerCatalogAreIsolatedPerTenant"]),
        ("MCP-03", "runtime", "参数往返、业务错误与中文特殊字符", ["Scenario_Mcp_ToolArgumentsRoundTripAndBusinessErrorReachesModel"]),
        ("MCP-04", "runtime", "工具级错误与 server 异常上报且不泄露内部信息", ["Scenario_Mcp_ToolFailureIsReportedToModelWithoutLeakingServerInternals"]),
        ("MCP-05", "gated", "外部工具按 harness 命名规则暴露", ["OpenCodeTests.ExternalMcp_ToolsAreExposedUnderTheHarnessToolName"]),
        ("MCP-06", "runtime", "停用工具只隐藏自身，同 server 其他工具可用", ["Scenario_Mcp_DisabledToolsAreHiddenWhileSiblingToolsStayAvailable"]),
        ("MCP-07", "gated", "同名 server 冲突时各自可调用自己的工具", ["OpenCodeTests.ExternalMcpWithCollidingNames_BothServersCanCallTheirOwnTools"]),
        ("MCP-08", "gated", "保留名 server 不能顶替平台工具", ["OpenCodeTests.ExternalMcpWithReservedName_DoesNotShadowPlatformTools"]),
        ("MCP-09", "runtime", "取消整轮会打断进行中的外部工具调用", ["Scenario_Mcp_CancellingTheTurnCutsOffTheExternalToolCall"]),
        ("MCP-10", "runtime", "工具桥按轮注册独立 bearer，轮次结束即吊销", ["Scenario_Mcp_ToolBridgeIsPerTurnAndRevokedWithTheTurn"]),
        ("MCP-11", "gated", "停用 server 隐藏并在恢复后还原", ["OpenCodeTests.ToolPolicy_OnlyHidesDisabledServerAndRestoresOnRestart"]),
        ("MCP-12", "gated", "工具桥要求本轮 bearer 且取消后拒绝", ["RuntimeBoundaryTests.Bridge_RequiresItsOwnBearerTokenAndRevokesAccessOnCancellation"]),
        ("MCP-13", "gated", "一个桥端点服务并发轮次且工具集隔离", ["RuntimeBoundaryTests.Bridge_ServesConcurrentTurnsFromOneEndpointWithIsolatedToolsets"]),
        ("MCP-14", "gated", "桥挂载主站端口且无额外监听", ["RuntimeBoundaryTests.Bridge_MountedOnHostServesToolsWithoutExtraListener"]),
        ("MCP-15", "unit", "MCP 定义解析：归属、内联与凭据仅在运行时解析", ["McpFeatureFactoryTests.CreateAsync_ResolvesTenantTokenOnlyForRuntime"]),
        ("MCP-16", "unit", "连接诊断不返回部分目录或远端错误", ["ConfigurationEndpointTests.McpTest_ListFailureKeepsHandshakeMetadataButNeverReturnsPartialCatalogOrRemoteErrors"]),
        ("MCP-17", "unit", "工具策略拒绝归一化冲突并剥离密钥", ["ConfigurationEndpointTests.ToolPolicy_RejectsNormalizationCollisionsAndStripsSecrets"]),
        ("MCP-18", "unit", "保留名不透传给 harness", ["AcpSessionMcpTests.Map_ReservedName_IsNotPassedToHarness"]),
        ("MCP-19", "unit", "未授权的 server 不暴露", ["McpFeatureFactoryTests.CreateAsync_UnauthorizedServer_IsNotExposed"]),
        ("MCP-20", "gap", "旧 SSE 传输的外部 server 端到端：运行时不支持旧 SSE，测试 server 仅提供 Streamable HTTP", []),
    ],
    "rag": [
        ("RAG-01", "runtime", "检索按调用方租户过滤", ["Scenario_Rag_SearchIsFilteredByTheCallersTenant"]),
        ("RAG-02", "unit", "知识库工具的参数、空结果与错误信封", ["RagCapabilitySourceTests"]),
        ("RAG-03", "runtime", "limit 控制返回条数（默认 3）", ["Scenario_Rag_LimitControlsTheNumberOfExcerpts"]),
        ("RAG-04", "runtime", "无文档与 ACL 不允许时给出明确的空结果", ["Scenario_Rag_NoAccessibleDocumentsYieldsAnExplicitEmptyAnswer"]),
        ("RAG-05", "runtime", "检索失败降级为零结果并留告警", ["Scenario_Rag_RetrievalFailureDegradesToEmptyResultWithAWarning"]),
        ("RAG-06", "runtime", "写入带租户元数据并可被检回", ["Scenario_Rag_IndexedDocumentsBecomeSearchableWithinTheirTenant"]),
        ("RAG-07", "runtime", "未开启知识库的 Agent 不暴露检索工具", ["Scenario_Rag_DisabledAgentDoesNotExposeTheKnowledgeBaseTool"]),
        ("RAG-08", "runtime", "缺少 query 返回可行动的错误信封", ["Scenario_Rag_MissingQueryIsRejectedWithAnActionableErrorEnvelope"]),
        ("RAG-09", "runtime", "RAGFlow 适配器按知识库隔离租户", ["Scenario_Rag_RagFlowAdapterIsolatesTenantsByKnowledgeBase"]),
        ("RAG-10", "unit", "实例作用域与撤销移除发现和查询", ["RagScopeTests"]),
        ("RAG-11", "runtime", "注册表实例的密钥引用在检索前解析", ["Scenario_Rag_RegistryInstanceResolvesItsSecretReferenceBeforeSearching"]),
        ("RAG-12", "unit", "实例列表只含可访问 Agent", ["ConfigurationEndpointTests.RagRoutes_ListInstancesOnlyForAccessibleAgents"]),
        ("RAG-13", "unit", "管理响应脱敏内嵌 RAG 密钥", ["ManagementEndpointExtensionsTests.Redact_RemovesEmbeddedRagSecret"]),
        ("RAG-14", "gap", "真实 Qdrant/RAGFlow 服务端到端：需要外部向量库，本套件以可控服务替代", []),
        ("RAG-15", "gap", "向量检索相关性：Qdrant 适配器当前不发送查询向量，无法验证语义排序", []),
    ],
    "file": [
        ("FILE-01", "runtime", "上传文件可被工具读取并作为工作区文件交给模型", ["Scenario_File_UploadIsReadableByToolsAndSentToTheModelAsAWorkspaceFile"]),
        ("FILE-02", "runtime", "工具写入的文件可发布下载，对其他用户/租户不可见", ["Scenario_File_WrittenFileIsPublishedDownloadableAndInvisibleToOtherUsers"]),
        ("FILE-03", "runtime", "仅 outputs/ 下的成品可导出，中间产物不入库", ["Scenario_File_OnlyFinishedOutputsAreExported_AndOnlyWhileTheTurnIsAlive"]),
        ("FILE-04", "unit", "上传、读取、大小与租户隔离", ["FileAssetServiceTests"]),
        ("FILE-05", "unit", "分享链接的受众、有效期与下载上限", ["FileShareServiceTests"]),
        ("FILE-06", "gated", "S3 对象存储下的上传/原生处理/导出/下载与冷启动恢复", ["OpenCodeFileExchangeTests.HttpUpload_NativePython_ExportPublishAndDownload"]),
        ("FILE-07", "unit", "工作区导出拒绝 outputs/ 之外、空与超大文件和链接", ["OpenCodeWorkspaceFilesTests.SnapshotAsync_RejectsPathsOutsideOutputs", "OpenCodeWorkspaceFilesTests.SnapshotAsync_RejectsLinksAndSpecialFilesWithoutBlocking"]),
        ("FILE-08", "runtime", "上传仅接受包含一个文件的有效表单", ["Scenario_File_UploadRequiresExactlyOneFile"]),
        ("FILE-09", "gap", "download_file 从公网地址拉取文件：CI 无出网，且下载器拒绝回环地址", []),
        ("FILE-10", "unit", "文件工具的错误信封与参数校验", ["FileAssetCapabilitySourceTests"]),
    ],
    "session": [
        ("CONV-01", "runtime", "多轮续聊保留历史并写入运行时标题", ["Scenario_Conversation_MultiTurnChatKeepsHistoryAndRuntimeTitle"]),
        ("CONV-02", "runtime", "重建 HTTP 宿主，复用会话存储与磁盘状态后可续聊", ["Scenario_Conversation_HistorySurvivesAnEngineRestart"]),
        ("CONV-03", "runtime", "详情/列表/搜索与重连端点读取已持久化会话", ["Scenario_Conversation_DetailAndReconnectEndpointsServeThePersistedConversation"]),
        ("CONV-04", "unit", "订阅者取消不影响生产者与其他订阅者", ["ConversationRunRegistryTests.SubscriberCancellation_DoesNotCancelProducerOrOtherSubscribers"]),
        ("CONV-05", "unit", "客户端停止生成：无 error 帧与错误日志，会话 Cancelled", ["SseToolStreamingTests.Stream_ClientStopsGeneration_NoErrorFrameNoErrorLog_ConversationCancelled"]),
        ("CONV-06", "unit", "断线后的详情与回放保留输入与原始 TraceId", ["ConversationRecoveryEndpointTests.DisconnectedPost_ActiveOnlyDetailAndReplay_PreserveInputAndOriginalTrace"]),
        ("CONV-07", "runtime", "关闭保活每轮回收进程；保活时追问复用进程", ["Scenario_Conversation_ProcessIsRecycledAfterTheTurnUnlessKeptAlive"]),
        ("CONV-08", "runtime", "切换到 Pi：平台工具经桥执行、历史保留、非白名单租户与未知运行时被拒", ["Scenario_Conversation_PiRuntimeRunsPlatformToolsThroughTheBridgeAndKeepsHistory"]),
        ("CONV-09", "gated", "引擎与进程重启后恢复原生会话历史", ["OpenCodeKeepAliveTests.CommittedSession_AfterEngineAndProcessRestart_RestoresNativeHistory"]),
        ("CONV-10", "gated", "冷启动后的自动压缩保留原生压缩上下文", ["OpenCodeKeepAliveTests.AutoCompaction_AfterColdRestart_RetainsNativeCompressedContext"]),
        ("CONV-11", "runtime", "删除会话：仅所有者可删，软删除后不可见", ["Scenario_Conversation_DeleteRemovesTheConversationForItsOwnerOnly"]),
        ("CONV-12", "unit", "会话路由在所有执行状态下强制所有权", ["ConversationOwnershipEndpointTests.ConversationRoutes_AllExecutionStatuses_EnforceOwnership"]),
        ("CONV-13", "runtime", "重连回放进行中的轮次且不再启动一轮", ["Scenario_Conversation_ReconnectReplaysTheActiveRunWithoutStartingAnother"]),
        ("CONV-14", "unit", "会话存储的追加、版本冲突与压缩记录", ["ConversationSessionStoreTests"]),
        ("CONV-15", "gap", "平台侧手动/自动摘要压缩接口：平台已移除该路径，压缩由 OpenCode 原生负责（见 CONV-10）", []),
    ],
    "combined": [
        ("COMBO-01", "runtime", "综合闭环：订单 → 政策 → 报表 Skill 真实计算 → 导出下载 300/480 → 跨租户不可见", ["Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant"]),
        ("COMBO-02", "runtime", "MCP + RAG：同一轮内外取数并按租户过滤", ["Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant"]),
        ("COMBO-03", "runtime", "Skill + MCP：Skill 说明驱动外部工具调用", ["Scenario_Combined_SkillInstructionsDriveExternalToolCalls"]),
        ("COMBO-04", "runtime", "Skill + 文件：脚本产物经平台导出下载", ["Scenario_Combined_CommissionReportIsComputedDownloadedAndIsolatedPerTenant"]),
        ("COMBO-05", "runtime", "文件 + 模型切换：换模型后文件仍可读", ["Scenario_Combined_UploadedFileStaysReadableAfterSwitchingTheModel"]),
        ("COMBO-06", "runtime", "权限变更：收回 scope 只移除受影响的能力", ["Scenario_Combined_RevokingScopesMidWayRemovesOnlyTheAffectedCapabilities"]),
        ("COMBO-07", "runtime", "异常：依赖故障不产出报表，下一轮恢复", ["Scenario_Combined_DependencyFailureProducesNoReportAndTheNextTurnRecovers"]),
        ("COMBO-08", "runtime", "从会话读取已上传的原文入库，7% 佣金合计 420，缺少比例不产出报表", ["Scenario_Combined_UploadedPolicyFeedsTheKnowledgeBaseAndThenTheReport"]),
        ("COMBO-09", "runtime", "并发：两租户同时得到各自的订单、政策与报表", ["Scenario_Combined_ConcurrentTenantsGetTheirOwnOrdersPoliciesAndReports"]),
        ("COMBO-10", "unit", "工具失败隔离", ["ToolFailureIsolationTests"]),
        ("COMBO-11", "unit", "工具并发规则", ["ToolConcurrencyTests"]),
        ("COMBO-12", "unit", "附件与审计标签", ["AuditAttachmentTests"]),
        ("COMBO-13", "unit", "多能力组合与重复工具名", ["AgentFeatureCompositionTests"]),
        ("COMBO-14", "runtime", "取消 + 外部工具：取消传播到进行中的外部调用", ["Scenario_Mcp_CancellingTheTurnCutsOffTheExternalToolCall"]),
        ("COMBO-15", "runtime", "超时 + 恢复：超时后运行时可继续服务", ["Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers"]),
        ("COMBO-16", "unit", "审批 + 工具执行", ["ToolApprovalExecutionTests", "ApprovalEndpointsTests"]),
        ("COMBO-17", "unit", "审计导出：工具桥与回放标签", ["TurnAuditExportTests"]),
        ("COMBO-18", "gated", "共享进程下并行会话的工具与文件作用域隔离", ["OpenCodeSharedSessionsTests.ParallelConversations_ShareProcessAndKeepToolAndFileScopesSeparate"]),
        ("COMBO-19", "gap", "Router 真实转发到 Engine 的部署级联调：需要 Router + Engine 同时运行的网络环境", []),
        ("COMBO-20", "gap", "审计网关（OTLP/Langfuse）端到端：需要外部采集网关", []),
    ],
}

CATEGORY_NAMES = {
    "permission": "权限", "model": "模型", "skill": "Skill", "mcp": "MCP",
    "rag": "RAG", "file": "文件", "session": "会话", "combined": "组合",
}


# xUnit 的 InlineData 各自产生一条 TRX 结果。不能让同一方法的一个参数替代其余参数。
RUNTIME_CASES = {
    "COMBO-08": 2, "PERM-01": 3, "PERM-05": 3, "PERM-06": 2, "PERM-07": 2, "PERM-13": 2,
    "MODEL-02": 2, "MODEL-04": 2, "MODEL-09": 3,
    "MCP-02": 2, "MCP-04": 2, "CONV-07": 2, "FILE-08": 5,
    "RAG-01": 2, "RAG-03": 2, "RAG-04": 2, "RAG-09": 2,
}


def test_keys(name):
    # 先剥掉 Theory 参数，防止参数里的测试名或同前缀的方法冒充目标。
    parts = name.partition("(")[0].split(".")
    if len(parts) < 2:
        return ()
    if parts[-2] == "OpenCodeSseTests":
        return (parts[-1],)
    return (parts[-2], ".".join(parts[-2:]))


def read_trx(paths):
    """返回 ({测试名: outcome}, 文件列表)。重复记录保留非通过状态。"""
    files = []
    for path in paths:
        if os.path.isdir(path):
            files.extend(sorted(glob.glob(os.path.join(path, "**", "*.trx"), recursive=True)))
        else:
            files.append(path)
    outcomes = {}
    for file in files:
        root = ET.parse(file).getroot()
        for result in root.iterfind(".//t:UnitTestResult", NS):
            name = result.get("testName")
            outcome = result.get("outcome")
            if name not in outcomes or outcome != "Passed":
                outcomes[name] = outcome
    return outcomes, files


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("paths", nargs="*", help="TRX 文件或包含 TRX 的目录")
    parser.add_argument("--layer", choices=["unit", "runtime"], required=True, help="本次核对哪一层：unit 或 runtime")
    parser.add_argument("--require", action="store_true", help="必测场景出现失败/未执行/零通过时返回非零")
    parser.add_argument("--category", choices=sorted(MANIFEST))
    parser.add_argument("--markdown", help="把汇总表写入该 Markdown 文件")
    parser.add_argument("--check-doc", help="校验覆盖矩阵文档与清单一致")
    args = parser.parse_args()

    missing_paths = [path for path in args.paths if not os.path.exists(path)]
    outcomes, files = read_trx([path for path in args.paths if path not in missing_paths])
    passed = sorted(name for name, outcome in outcomes.items() if outcome == "Passed")
    problems = [f"没有生成结果文件: {path}" for path in missing_paths]
    empty_runtime = args.layer == "runtime" and not passed
    if (args.require and not passed) or empty_runtime:
        problems.append("未执行任何通过的测试")
    if args.layer == "runtime":
        problems.extend(f"{name}: {state}" for name, state in outcomes.items() if state != "Passed")
    rows = []
    known = {entry[0] for scenarios in MANIFEST.values() for entry in scenarios}
    mapped = {method for items in MANIFEST.values() for _, layer, _, names in items
              if layer == "runtime" for method in names}
    by_test = {}
    for name, state in outcomes.items():
        keys = test_keys(name)
        for key in keys:
            by_test.setdefault(key, []).append(state)
        if RUNTIME_PREFIX in name.partition("(")[0] and not mapped.intersection(keys):
            problems.append("TRX 用例未登记到场景清单: " + name)

    for category, scenarios in MANIFEST.items():
        if args.category and category != args.category:
            continue
        stat = {"runtime": 0, "unit": 0, "gated": 0, "gap": 0}
        missing = []
        for scenario, layer, _, tests in scenarios:
            stat[layer] += 1
            if layer == "gap":
                continue
            # 只核对本层的场景；没有任何 TRX（例如只校验文档）时不做覆盖判定。
            required = layer == args.layer and (args.require or bool(files))
            if not required:
                continue
            for test in tests:
                seen = by_test.get(test, [])
                minimum = RUNTIME_CASES.get(scenario, 1)
                if len(seen) < minimum or any(state != "Passed" for state in seen):
                    if scenario not in missing:
                        missing.append(scenario)
                    problems.append(f"{scenario} {test}: 至少需要 {minimum} 例全部通过，实际 {seen}")
        rows.append((CATEGORY_NAMES[category], len(scenarios), stat["runtime"], stat["unit"], stat["gated"], stat["gap"], missing))

    header = "| 分类 | 场景数 | 新增（运行时） | 已有（进程内） | 已有（环境门控） | 缺口 | 本层未通过 |"
    lines = [header, "|---|---|---|---|---|---|---|"]
    for name, total, runtime, unit, gated, gap, missing in rows:
        lines.append("| %s | %d | %d | %d | %d | %d | %s |" % (name, total, runtime, unit, gated, gap, ", ".join(missing) or "—"))
    totals = [sum(row[index] for row in rows) for index in range(1, 6)]
    lines.append("| **合计** | **%d** | **%d** | **%d** | **%d** | **%d** | |" % tuple(totals))
    summary = "\n".join(lines)
    print(summary)
    print("")
    print("TRX 文件 %d 个，用例 %d 个（通过 %d）。layer=%s require=%s" % (len(files), len(outcomes), len(passed), args.layer, args.require))

    if args.check_doc:
        with open(args.check_doc, encoding="utf-8") as handle:
            doc = handle.read()
        entries = re.findall(r"^\| ([A-Z]+-\d+) \|", doc, re.MULTILINE)
        if len(known) != sum(map(len, MANIFEST.values())) or len(entries) != len(set(entries)):
            problems.append("场景清单或覆盖矩阵含重复编号")
        for scenario in sorted(known.symmetric_difference(entries)):
            problems.append("清单与覆盖矩阵编号不一致: " + scenario)

    if args.markdown:
        directory = os.path.dirname(os.path.abspath(args.markdown))
        os.makedirs(directory, exist_ok=True)
        with open(args.markdown, "w", encoding="utf-8") as handle:
            handle.write("### 场景回归汇总\n\n" + summary + "\n")
            if problems:
                handle.write("\n**未通过项**\n\n" + "\n".join("- " + item for item in problems) + "\n")

    if problems and (args.require or args.check_doc or empty_runtime):
        print("未通过项:", file=sys.stderr)
        for item in problems:
            print(" - " + item, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
