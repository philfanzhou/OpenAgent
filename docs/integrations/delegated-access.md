# 委托访问与会话隔离

默认沿用实例原有认证方式。普通实例无需配置 AgentAccess、入口证书或任何业务地址。Router 和 Engine 必须同步升级。以下是使用同一 OIDC 签发方、两种受众的独立示例。每个逻辑实例使用不同的 Instance 和 Audience，并分开数据库、Redis、对象存储路径与审计项目。

```json
{
  "Authentication": {
    "Mode": "JwtBearer", "Authority": "https://id.example.org",
    "Audience": "chat-west", "ClientId": "chat-west",
    "RequireHttpsMetadata": true, "EnableApiKey": true
  },
  "AgentAccess": {
    "Enabled": true, "Instance": "west", "Issuer": "https://id.example.org",
    "Audience": "resource-west", "TrustedPeers": ["192.0.2.10"],
    "DirectTenant": "org", "DirectScopes": ["agent.execute", "model.invoke"],
    "Delegates": [{
      "Actor": "partner", "Tenant": "org", "Agent": "guide",
      "Role": "member", "Scope": "required", "ModelKeys": ["region"]
    }],
    "RestrictServices": true,
    "Services": [{ "Actor": "integration:scanner", "Agent": "extract", "Tenant": "org" }]
  }
}
```

## 三种入口

1. 直接登录沿用 Authentication 主模式。设置 DirectTenant 后，平台校验 iss、aud、client_id，按配置补齐租户，并以 DirectScopes 进一步限制可执行操作。JWT 模式设置 DirectTenant 却缺少 `Authentication:ClientId` 时，服务启动时记录警告，拒绝直连 JWT 请求。普通登录沿用平台角色授权。委托与服务调用也要通过平台 Agent 名单检查，无法使用仅向指定平台角色开放的 Agent。业务 Agent 在 Delegates 中列出后即排除普通客户端和服务。关闭委托时保留这些规则。
2. 后端代调使用独立受众。签发方的 JWT 必须包括唯一的 sub、aud、jti、iat、exp、tenant_id、act.sub、role 和 scope。若有 client_id，要求与 act.sub 相同。最多 300 秒，只下放 agent.execute 与 model.invoke。禁止 admin、嵌套委托和模型、运行时覆盖。注册唯一匹配的 Actor、Tenant、Agent 和 Role。配置 Agent 自带的模型，关闭未分区的向量库、工作区复用、长期记忆和外部工具。不得把配置文件中的业务 Agent 路由到其他 Provider。
3. 服务密钥沿用第三方凭据表。开启 RestrictServices 后按稳定服务主体和租户限定 Agent，配合服务的数据库 scopes。聊天要求 agent.execute 和 model.invoke，文件按操作增加 file.read 或 file.write，会话按操作增加 conversation.read 或 conversation.write。密钥独立启停和轮换，轮换保持主体不变。数据库只存现有格式的凭据摘要。普通实例可以独立保留 Basic 和原有 API Key 行为。

## 信任链

在独立入口验证调用方客户端证书。入口必须清除调用方提交的 X-OpenAgent-Verified-Client，然后仅针对已登记的证书写入对应的客户端 ID。公开入口永远清除此头。Router 的 TrustedPeers 只列直接相连的验证代理，Engine 只列 Router 的真实对端地址。禁止共享可绕过验证的代理或允许外部直连。禁止根据不可信 X-Forwarded-For 推导受信对端。内网链路需要独立访问控制和加密。所有副本同时配置 Redis ACL 和 AgentAccess。策略拒绝与 ACL 拒绝各自生效。

## 协议 1

`POST /api/v1/agent/chat/stream` 或 `/chat`。请求带 Authorization、X-OpenAgent-Contract 值 1、X-Agent-Id 和 X-OpenAgent-Scope-Id。聊天请求内也可提供 Agent 与范围，两处同时出现必须相同。新会话不指定 ID，续聊必须传已有且归属一致的 ID。历史、搜索、取消、恢复及文件必须保留相同的请求头，下载还需 conversationId。受保护的 Engine 响应带 X-OpenAgent-Contract 值 1。

```json
{"message":"请介绍办理流程","context":{"agentId":"guide","scopeId":"obj_X2","externalContext":{"region":"west"}}}
```

范围支持 required、optional 和 disabled。无范围分区与显式范围分离。仅允许 1 到 128 位可见不透明字符，字符集为英文字母、数字及 `._~-`。只有带范围的受信请求能使用 ModelKeys 允许的上下文。每项值最多 512 个 UTF-16 单元，最多 16 项，序列化后不超过 4096 字节。内容仅用于当前轮用户消息，保留原问题用于归档。禁止把敏感个人资料放进上下文。工具不能直接读取此字典。模型可能复述资料，运营方仍需检查模型侧留存。

## 存储与回滚

先执行 ScopedAgentPartitions 迁移。归属由实例、签发方、租户、主体类型、调用方、登录主体、Agent、范围的有序 JSON 数组派生。UserId 和 OwnerUserId 使用 oa1_ 前缀及 SHA-256 十六进制摘要。原始主体、调用方与已验证角色保留在执行上下文。会话和文件的可空 PartitionId 保存摘要并带索引，旧数据保持空值。受保护流量跳过共享响应缓存及幂等重放，路由亲和使用分区键，后台流受令牌期限约束。禁止直接用旧节点读取新数据。

先升级 Engine，再升级内置 Router。启用前清空旧实例路由并检查目录能力标识。验证普通登录和历史、授权矩阵、服务密钥轮换、跨范围续聊与下载拒绝。检查生产审计采集器关闭正文和附件记录，禁止采集 Authorization、原始范围或业务上下文。回滚时先关闭外部入口，再关 Enabled，并保留隔离规则、版本和存储。不得用 AllowAll 修复认证失败。
