# Agent Provider 集成

Router 通过 `IAgentProvider` 统一调用自有 Engine 和第三方 Agent 服务。Provider 负责目录协议、会话归属探测、意图调用、目标解析和请求配置；Router 负责公开目录、授权、Provider 映射、会话亲和与统一转发。

## 公开 Agent Catalog

`GET /api/v1/agent/agents`（兼容别名：`GET /api/v1/agents`）会读取所有 Provider 的目录，并依次应用已注册的 `IAgentAccessControl`。响应仍为按 `agentId` 排序的 `AgentSummary[]`，不会包含 `providerId`、内部地址或 Provider 配置。

公开 `agentId` 保留 Provider 发布的稳定 ID，Router 只在内部维护其 Provider 映射。同一用户可见范围内若两个 Provider 发布相同 `agentId`，目录和显式选择均返回 `409 agent-id-conflict`，不会用 Provider 前缀改写 ID 或按注册顺序静默选取。

显式 `agentId` 同样经过目录和授权过滤，再定位 Provider。不存在和未授权统一返回 `404 agent-not-found`。部分 Provider 暂时不可用时仍展示可用目录，全部不可用时返回 `503 agent-provider-unavailable`。

Engine 从 PostgreSQL 按租户查询目录元数据，仅解析 OpenCode 配置中的模型信息。目录查询省去指令、上下文策略、MCP、RAG 和 Skill 配置，完整配置读取仍执行原有校验。

启用 Redis 时，Router 在每个 Provider 的目录内按区分大小写的 `agentId` 去重查询 ACL，保留原始条目进行重名检测。每批最多 64 个 ID，冷缓存下通过共享连接并发执行单键 `GET`。30 秒内复用 ACL 快照，每次按当前用户重新判断权限。键不存在时沿用公开语义。键类型错误、ACL 解析失败或 Redis 连接故障且没有有效快照时，隐藏受影响的条目并保留其他已授权条目。如果没有可返回的已授权条目，或显式选择的 Agent 无法确认授权，则返回 `503 agent-authorization-unavailable`。

## 会话归属与亲和

亲和记录以租户和 `conversationId` 的摘要为键，值只保存内部 `providerId` 与 `Pending`/`Confirmed` 状态；配置 Redis 时由分布式缓存持久化，未配置时使用进程内分布式缓存实现。

1. 新会话完成显式或自动选择后写入 `Pending` 亲和，重试仍固定到同一 Provider。
2. 续聊先读取亲和，再通过 Provider contract 验证归属；首次验证成功后转为 `Confirmed`。
3. 旧会话没有亲和时逐一探测所有 Provider；唯一命中会回填 `Confirmed`，实现无停机迁移。
4. 已确认会话在原 Provider 不存在时重新探测其他 Provider；唯一命中会更新归属。
5. 已绑定 Provider 不可用、迁移探测不完整或 Provider 已移除时不回退到默认 Provider，避免拆分会话历史。

亲和键包含租户边界；所有归属探测都在 Engine 侧使用已验证的用户上下文执行。Provider 对无权访问、跨租户或已删除会话统一返回未找到语义。会话同时命中多个 Provider 时返回冲突，不自动选取。

## Provider contract

第三方接入实现 `IAgentProviderFactory` 和 `IAgentProvider`，并注册 Factory。`AgentProviderRequestContext` 只包含已认证用户上下文和当前请求认证令牌，不传递 `HttpContext`；租户从 `IAgentUserContext.TenantId` 获取。内置 Engine Provider 原样透传当前请求的 `Authorization`；Router 与 Engine 使用同一套认证配置和认证管线，用户和租户身份不通过自定义 header 传输。

- `GetAgentsAsync`：返回 `AgentProviderCatalog`；`IsAvailable=false` 表示不能形成完整目录。
- `ResolveConversationAsync`：返回 `NotFound`、`Found`、`Forbidden` 或 `Unavailable`。
- `RecognizeIntentAsync`：调用指定意图 Agent，返回标准化选择结果。
- `ResolveForwardingAsync`：按 action、租户与会话解析聊天目标。
- `ConfigureRequestAsync`：在 YARP 转发前处理 Provider 认证或协议适配。

内置 Engine Provider 使用 `GET /api/v1/agent/provider/conversations/{conversationId}` 探测归属。请求复用当前调用方的 `Authorization` 令牌；端点从 Engine 已验证的 `IAgentUserContext` 获取用户和租户，只返回 204/404，不返回会话内容。
意图识别使用 `POST /api/v1/agent/chat/intent`，默认生成并持久化普通会话，便于通过现有会话查询接口查看；该调用使用 Provider 配置的服务凭据，不转发渠道用户上下文。Engine 入口的 `PersistIntentConversations` 开关可切回无会话执行。

## 配置

```json
{
  "RouterSettings": {
    "IntentRecognition": {
      "Enabled": true,
      "ProviderId": "self-engine",
      "AgentId": "intent-router",
      "FallbackAgentId": "default",
      "MinimumConfidence": 0.5,
      "TimeoutMs": 5000
    },
    "AgentProviders": {
      "DefaultProviderId": "self-engine",
      "Providers": [
        {
          "Id": "self-engine",
          "Type": "OpenAgentEngine",
          "Settings": {
            "AgentListPath": "/api/v1/agent/agents",
            "ChatPath": "/api/v1/agent/chat",
            "ConversationPath": "/api/v1/agent/provider/conversations",
            "ServiceHeaders": { "Authorization": "use-a-secret-provider" }
          }
        },
        {
          "Id": "partner-a",
          "Type": "OpenAgentEngine",
          "Settings": {
            "BaseUrl": "https://partner.example",
            "ServiceHeaders": { "Authorization": "use-a-secret-provider" }
          }
        },
        {
          "Id": "gina",
          "Type": "Gina",
          "Settings": {
            "BaseUrl": "https://gina.example",
            "AgentListPath": "/api/agentlist",
            "ChatPath": "/api/chat",
            "DefaultAgentId": "general",
            "ServerToken": "use-a-secret-provider-token"
          }
        }
      ]
    }
  }
}
```

The `Gina` provider supports the Gina `GET /api/agentlist` and `POST /api/chat` endpoints. It maps the selected Router agent to `X-Gina-Agent-Id`, maps `X-Conversation-Id` to `X-Gina-Session-Id` when the Gina session header is absent, and preserves the caller's `Accept: text/event-stream` header for streaming responses. Gina's opaque session ID is passed through; because the two-endpoint contract has no session-owner probe or intent endpoint, the provider does not claim conversation ownership or perform provider-side intent recognition.

`OpenAgentEngine` 在没有 `BaseUrl` 时使用 `IRouteTable` 发现 Engine 实例；`Gina` 必须配置 `BaseUrl`，不会回退到 Engine 地址。`Settings` 对 Registry 保持不透明，敏感凭据应由环境变量或密钥配置源注入。`DefaultProviderId` 仍是必填的注册表兼容配置，但不会覆盖显式 Agent 映射或会话亲和。Fallback Agent 也必须存在于完整、已授权的目录中；migration 已为 `development` 租户种子 `default` 与意图分类 Agent `intent-router`（见 [Configurations](../database/tables/Configurations.md)），其他租户需自行创建。

实际渠道会话统一使用 `ConversationType.Channel`，具体渠道通过已有的 `ClientType` 区分；意图识别的会话分类和会话 ID 由 Engine 入口内部生成，不由 Provider 请求携带。

## 错误语义

| HTTP / ProblemDetails `type` 末段 | 含义 | 回退 |
|-------------|------|------|
| `404 agent-not-found` | Agent 不存在或当前用户不可见 | 无 |
| `409 agent-id-conflict` | 可见目录存在重复公开 ID | 无 |
| `409 conversation-owner-conflict` | 多个 Provider 声明同一会话 | 无 |
| `409 conversation-provider-mismatch` | 显式 Agent 与已绑定会话不在同一 Provider | 无 |
| `404 conversation-not-found` | 会话不存在、已删除或用户无权访问 | 无 |
| `503 agent-authorization-unavailable` | 无法取得有效 ACL | 拒绝访问 |
| `503 agent-provider-unavailable` | 已绑定的 Provider 不可用或所有目录都不可用 | 不跨 Provider 回退 |
| `503 conversation-owner-unresolved` | 无亲和且迁移探测不完整 | 不落到默认 Provider |
| `503 no-agent-available` | 意图和授权后的 fallback 均无法选择 Agent | 无 |

关键实现位于 `Backend/src/OpenAgent.Router/Routing/AgentCatalogService.cs`、`ConversationProviderResolver.cs` 与 `Backend/src/OpenAgent.Engine.Host/Endpoints/Provider/AgentProviderEndpoints.cs`。
