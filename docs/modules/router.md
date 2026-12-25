# Router 服务发现、限流与就绪

Router 使用 Redis Engine 注册索引发现动态实例，并以静态 `RouterSettings:Routing` 作为明确的回退路径。实现位于 `Backend/src/OpenAgent.Router/`；Engine 注册协议见 [service-registration](engine.md)。

## 服务发现

- Engine 维护 `engine:registry:index` Set，并以带 TTL 的 `engine:registry:{engineId}` String 保存注册值。
- Router 通过 `SMEMBERS` 读取索引，再用一次 `MGET` 批量读取注册值，不执行 `KEYS`/`SCAN` 全库枚举。
- 注册值按 EngineId 排序；候选实例按 intent 过滤，再按负载、EngineId 确定性排序。
- 会话亲和使用 tenantId 与 conversationId 的组合键。带 ID 的新聊天首次绑定动态 Engine Provider 时，若一致性哈希命中的实例负载达到 100，Router 在负载低于 100 的健康候选中重新哈希。全部满载时沿用原哈希，由 Engine 做最终准入。
- 仅改选时在现有 Provider 亲和记录中保存 EngineId，沿用 24 小时过期时间。追问、续播和取消按当前发现快照解析该 ID。负载反转不会迁移会话。记录过期、实例离线或被隔离时回退到正常选路。已存在的会话（包括显式预创建的空会话）和固定 BaseUrl 不触发首次分流。
- TTL 已过期、心跳超时、JSON 无效或索引悬空的实例会被排除；悬空索引成员会尽力清理。

## 故障与告警策略

| 场景 | 行为 | 可观测性 |
|------|------|----------|
| Redis 不可用 | 默认清空动态快照并走静态路由；可配置短时使用 last-known 快照 | Warning 日志、`discovery_refresh_total{outcome="redis_error"}` |
| 注册过期/无匹配 intent | 排除实例并走静态路由；无静态路由时返回不可用 | Warning 日志、发现选择指标 |
| 下游转发失败 | 将目标隔离一段时间，后续选择下一动态实例或静态目标 | Warning 日志、转发失败与选择指标 |
| 下游 ready 失败 | ready 探测下一候选；回退可用时返回 Degraded，否则 Unhealthy | 探测计数与结构化日志 |

## 限流降级

固定 fail-open 无法在 Redis 故障时维持安全边界，因此默认 `FailureMode=Local`：每个 Router 进程使用并发安全的本地令牌桶继续限流。也可显式选择 `FailOpen`（可用性优先）或 `FailClosed`（安全边界优先）。所有拒绝响应均为 429，并携带秒级 `Retry-After`。

指标 `openagent_router_rate_limit_decisions_total` 按 outcome、source 与 degraded 标签区分 Redis、local、fail-open 和 fail-closed 路径。

## Intern Decision 路由接口

Router 向 `POST /v1/route` 发送 JSON。请求包含用户本轮的 `query`、映射为 `{Agent ID: 说明}` 的 `agents`，以及其中一个 Agent ID 作为 `fallback`。候选经过平台授权，最多 62 个。授权候选中存在已配置的 fallback 时使用它，否则选第一个候选。服务密钥通过 `OPENAGENT_INTERN_DECISION_API_KEY` 提供，放在请求的 `X-API-Key` 头。

响应包含 `agent`、`confidence` 和 `action`。`execute` 与 `review` 可进入 Router 的候选与置信度复核。`fallback`、无有效决策、网络故障或超时时，Router 继续执行配置的授权回退规则。HTTP 请求不走系统代理，也不跟随重定向。HTTP 失败日志保留状态码和 Provider ID。

调用时限使用 `RouterSettings:IntentRecognition:TimeoutMs`，默认 5000 毫秒。连续 5 次请求失败后暂停调用 30 秒，冷却后允许一个探测请求，通过后恢复。调用人取消会传递到下游。部署新服务地址时先确保 `RouterSettings:AgentProviders:Providers:<索引>:Settings:BaseUrl` 与现网配置一致，再验证 Auto 实际选路和降级行为。

本地合同测试由 `OPENAGENT_INTERN_DECISION_TEST_URL` 启用，缺少测试服务会显示跳过。部署核对见 [部署指南](../operations/deployment.md)。

## Provider 请求日志

Router 会在 `Information` 级别记录 Provider 的请求方法、目标 URI、请求头，以及下游响应状态码和响应头；YARP 转发会记录经过 Router 和 Provider 映射后的最终请求头。意图识别还会记录 Provider、意图 Agent、候选数量和最终选择结果，Gina 会记录确定性 Agent 选择结果。

请求/响应体只在 `Debug` 级别记录，并限制长度。`Authorization`、`Cookie`、`Set-Cookie`、API Key、Token、Secret、Password 等敏感 Header 的值会脱敏为 `[REDACTED]`。

生产环境如需查看意图识别请求体，可仅将 Router 调整为 Debug：

```json
{
  "Serilog": {
    "MinimumLevel": {
      "Override": {
        "OpenAgent.Router": "Debug"
      }
    }
  }
}
```

对应环境变量为 `Serilog__MinimumLevel__Override__OpenAgent.Router=Debug`。

## 健康检查

Router 自己暴露存活、就绪和明细报告，统一端点语义见 [健康端点契约](../overview/Observability.md#健康端点契约)。`/health/report` 的 `service` 为 `openagent-router`，只包含 Router 的检查，不混入 Engine 的数据库、模型或文件存储明细。

- `router`：仅检查 Router 进程存活，标签 `live`。
- `router-ready`：检查 Redis 发现路径和下游 Engine 的 `/ready`，标签 `ready`，整体检查上限 5 秒。无 Redis 的静态路由模式正常；Redis 故障或使用可用回退目标时 Degraded；无可服务下游时 Unhealthy。保留既有目标隔离与回退选择规则。

## 关键配置

| 配置 | 默认值 | 说明 |
|------|--------|------|
| `RouterSettings:RateLimiting:FailureMode` | `Local` | Redis 限流失败时的降级模式 |
| `RouterSettings:ServiceDiscovery:RedisFailureMode` | `StaticOnly` | `StaticOnly` 或 `LastKnown` |
| `RouterSettings:ServiceDiscovery:SnapshotMaxAgeSeconds` | `15` | last-known 快照最长可用时间 |
| `RouterSettings:ServiceDiscovery:FailureQuarantineSeconds` | `30` | 下游失败后的隔离时间 |
| `RouterSettings:ServiceDiscovery:ReadinessPath` | `/ready` | Engine 下游就绪端点 |
| `RouterSettings:ServiceDiscovery:ReadinessTimeoutMs` | `2000` | 单次下游探测超时 |

## 验证

Router 测试不依赖真实 Redis；限流失败/降级路径使用 mock，Engine readiness 使用进程内 TCP 测试下游验证。

## 独立仓迁移核对（#333）

对照基线为平台 dev `6a558b18`、平台 main `3950343e` 和独立仓 main `bc11841f`。平台 dev 的发布和 Engine 集成测试仍直接使用平台 Router。生产容器的镜像来源、摘要和上一次可回退摘要尚待核实，当前应保留两个平台分支的源码和构建依赖。

| 范围 | 对照结果 | 完成迁移前的工作 |
| --- | --- | --- |
| 路由与会话绑定 | 两边的 ConversationProviderStore 都有 Redis 首次绑定的条件写入。平台 dev 使用 KeyTtl，独立仓按 affinity 计算保留时间。 | 对相同会话验证首选实例、并发绑定和过期后的重路由。 |
| 授权、撤权与故障 | 平台 dev 使用 30 秒 ACL 快照，读取故障时可继续采用有效快照，过期返回 503。独立仓在 Redis 读取异常时立即返回 503。 | 确认生产要求的故障行为及撤权窗口，在独立仓覆盖正常撤权、Redis 中断和恢复。 |
| 流式转发 | 平台 dev 的 StreamingForwardingError 在流式响应开始前遇到转发故障时可写出 SSE error 和 done。独立仓 ForwardingErrorHandler 的对应分支返回 HTTP problem；响应已开始时保留断流。 | 用相同的聊天和续播请求验证首帧前故障与首帧后断流，决定客户端兼容行为。 |
| Engine 接口与测试 | 平台 dev 的 OpenAgent.Engine.Tests 以 RouterHost 别名直接引用同仓项目，TurnAuditExportTests 通过该宿主请求 Engine 并检查跨服务追踪。 | 用独立仓发布镜像驱动同一套转发和追踪验收，再解除项目引用。 |
| 构建与部署 | 平台 dev 发布工作流从 Backend/src/OpenAgent.Router/Dockerfile 构建 openagent-router，预览 Compose 也引用该文件。平台 main 仍有 src/OpenAgent.Router 和本地镜像构建脚本，Compose 接受 OPENAGENT_ROUTER_IMAGE 覆盖。独立仓从自身仓库发布 GHCR 包 openagent.router。 | 分别更新平台发布、预览构建、部署与回退引用。先在测试环境验证带摘要的镜像组合。 |

代码核对入口见 [平台 dev Router](https://github.com/philfanzhou/OpenAgent/tree/6a558b18ebe517aa5d03bd8fe4e7e8ebe2acca22/Backend/src/OpenAgent.Router)、[平台 main 部署](https://github.com/philfanzhou/OpenAgent/tree/3950343ea72658bc98565dd4a9e6d74ba14d3dd7/deploy/openagent)、[独立 Router](https://github.com/philfanzhou/OpenAgent.Router/tree/bc11841f5f341d55c6e93721c3032e83be1d148e/src/OpenAgent.Router) 和 [平台发布矩阵](https://github.com/philfanzhou/OpenAgent/blob/6a558b18ebe517aa5d03bd8fe4e7e8ebe2acca22/.github/workflows/release.yml)。

生产核验时，从运行中的 Router 容器取得 image ID，再读取该镜像的 RepoDigests 和构建 revision。将结果与当次发布的 registry manifest 或构建记录核对，并在 #333 记录当前版本、升级目标与回退版本各自的仓库和摘要。本地 latest 别名可被重新打标。核对时两个仓库的 GitHub Deployments 均为空，生产摘要需由实际部署记录补足。
