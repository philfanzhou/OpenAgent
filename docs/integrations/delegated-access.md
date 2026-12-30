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

1. 直接登录沿用 Authentication 主模式。设置 DirectTenant 后，平台校验 iss、aud、client_id，按配置补齐租户，并以 DirectScopes 进一步限制可执行操作。JWT 模式设置 DirectTenant 却缺少 `Authentication:ClientId` 时，服务启动时记录警告，拒绝直连 JWT 请求。普通登录沿用平台角色授权。普通委托与普通服务调用也要通过平台 Agent 名单检查，无法使用仅向指定平台角色开放的 Agent。员工渠道使用已登记的 SSO 身份检查平台角色。业务 Agent 在 Delegates 中列出后即排除普通客户端和服务。关闭委托时保留这些规则。
2. 后端代调使用独立受众。签发方的 JWT 必须包括唯一的 sub、aud、jti、iat、exp、tenant_id、act.sub、role 和 scope。若有 client_id，要求与 act.sub 相同。最多 300 秒，只下放 agent.execute 与 model.invoke。禁止 admin、嵌套委托和模型、运行时覆盖。注册唯一匹配的 Actor、Tenant、Agent 和 Role。配置 Agent 自带的模型，关闭未分区的向量库、工作区复用、长期记忆和外部工具。不得把配置文件中的业务 Agent 路由到其他 Provider。
3. 服务密钥沿用第三方凭据表。开启 RestrictServices 后按稳定服务主体和租户限定 Agent，配合服务的数据库 scopes。聊天要求 agent.execute 和 model.invoke，文件按操作增加 file.read 或 file.write，会话按操作增加 conversation.read 或 conversation.write。密钥独立启停和轮换，轮换保持主体不变。凭据验证使用摘要，后台签发的渠道密钥只展示一次。普通实例可以独立保留 Basic 和原有 API Key 行为。

## 员工渠道的企业邮箱匹配

### 升级准备

先应用 PostgreSQL 迁移 `20261229025110_VerifyChannelEmail`。标准 Compose 环境的 Engine 默认开启启动迁移，自行管理数据库时先通过发布流程迁移。升级所有 Engine 和 Router 后再启用渠道。回滚时先停止 Worker 并禁用专用密钥，避免新旧节点对同一邮箱采用不同的校验规则。

迁移后，历史记录的 `ChannelEmailVerified` 默认为 `false`，不会批量信任历史邮箱。员工正常访问工作台，由 `/api/v1/agent/me` 读取 SSO 令牌并重新确认邮箱，无需单独绑定。不要通过批量设置标记跳过验证。

### 后台创建渠道密钥

新部署优先使用管理员接口。Router 和 Engine 同步升级，应用迁移 `20261230085241_ChannelApiKeyPolicy`。保留企业登录 `Authentication__Mode=JwtBearer`，在两端启用 `Authentication__EnableApiKey=true`。首次开启前核对现存的服务密钥。若已开启，只需签发新 Key，不用增加 `.env.channel`、修改全局 `RestrictServices` 或执行登记 SQL。

租户管理员通过现有 SSO 登录，调用 `POST /api/v1/admin/api-keys/channel`。以下示例使用 HTTPS Router 根地址和管理员的 SSO 访问令牌，依赖 curl 和 jq。在可信终端执行，保管好输出的密钥文件，避免把令牌或密钥写入日志。

```bash
# 在安全环境中提供 ROUTER_URL 与 ADMIN_ACCESS_TOKEN，输出到新建的私有目录。
set -eo pipefail
umask 077
key_dir=$(mktemp -d)
printf 'Authorization: Bearer %s\n' "$ADMIN_ACCESS_TOKEN" |
  curl -fsS --header @- --header 'Content-Type: application/json' \
    --data '{"name":"ChannelWorker","agentId":"default","allowedDomain":"corp.example","allowFiles":true,"expiresInDays":90}' \
    "$ROUTER_URL/api/v1/admin/api-keys/channel" |
  jq -er '.plainKey | select(type == "string" and length > 0) | "OpenAgent__ApiKey=" + .' > "$key_dir/channel.env"
printf '密钥文件保存在 %s/channel.env\n' "$key_dir"
```

- 必填项 `allowedDomain` 只接受一个精确域名，不含 `@` 和通配符。默认名称为 `ChannelWorker`，默认 Agent 为 `default`，须对创建者可见、已有模型配置且不属于独立委托入口。省略 `expiresInDays` 时不自动过期，填写时允许 1 到 3650 天。
- 租户、SSO 签发方和服务主体由平台确定。签发方需与两端的 `Authentication__Authority` 完全相同。固定权限为 `channel.sso agent.execute model.invoke conversation.read conversation.write`，默认允许文件读写，`allowFiles=false` 可关闭。不能通过请求指定管理员角色或额外权限。
- 成功返回 HTTP 201，`key.channel` 记录 Agent、域名与签发方，`plainKey` 只返回这一次。把密钥文件中的一行安全填入 [ChannelWorker 精简模板](https://github.com/zzyyu/OpenAgent.ChannelWorker/blob/main/.env.sso.example)，同时填写相同的 `OpenAgent__AgentId` 和 `AllowedDomain`。不要把带有 `Bearer` 的字符串填入密钥。交付后清理临时文件。
- 精简模板通过 `Microsoft365__TenantId` 和 `Microsoft365__ClientId` 选择应用。Teams 使用 `Teams__Account` 与 `Teams__Password`，邮箱使用 `Email__Account` 与 `Email__ClientSecret`。不用的渠道将两项同时留空。员工仍须满足下方企业邮箱核验条件，目标 Agent 的权限应覆盖预期员工。
- 使用 `GET /api/v1/admin/api-keys` 查看当前租户的密钥，使用 `PUT /api/v1/admin/api-keys/{id}/enabled` 和 `{"isEnabled":false}` 停用。列表、明文回看、启停与删除仅限当前租户。创建新的渠道密钥会分配新的服务主体，切换前先处理完队列。新主体无法接续原分区的会话与文件。

### 首次部署

以下为保留的离线登记方式，适合仍使用静态服务规则的实例。与后台创建方式二选一。

在已配置企业登录的 OpenAgent Compose 环境中，从仓库根目录运行。需要 Python 3.8+ 和 Docker Compose。Router 和 Engine 的镜像都必须支持 `channel-v1`，目标 Agent 需自带模型。

```bash
python3 scripts/setup-channelworker.py
```

按提示填写 OpenAgent 的租户 ID、Agent ID（默认 `default`）、Router 的 HTTPS 地址、Microsoft 365 的租户 ID、应用客户端 ID、收信账号和允许的员工邮箱域名。两个租户 ID 分别来自 OpenAgent 和 Microsoft 365。脚本通过 Compose 读取两端的 SSO 签发方、实例和已有服务规则，选择新下标。仅支持标准 Compose 环境和单域名，已有渠道或自定义部署见下方手动配置。

脚本只在本地生成私有目录 `.env.channelworker/`，遇到已有目录会退出。三个文件的用途如下。

| 文件 | 部署位置 |
| --- | --- |
| `openagent.env` | 核对签发方与员工令牌的 `iss` 完全一致后，复制为 `deploy/openagent/.env.channel`。两个后端共用，Chat 不加载 |
| `register.sql` | 在目标 OpenAgent PostgreSQL 库执行一次，新增专用服务密钥的摘要和基础权限。工具权限按需追加 |
| `.env` | 仅交给 ChannelWorker，包含明文专用密钥，权限保持 0600。不要将整个目录上传到工单或镜像 |

**启用前**先确认现有服务密钥均已配置访问规则。启用 `RestrictServices` 会同时限制它们。核实邮箱回收流程、Exchange 内部认证头和 Teams 成员邮箱。以下命令假设已准备好新版镜像，且 psql 已通过环境变量选定正确的数据库。

```bash
cp -n .env.channelworker/openagent.env deploy/openagent/.env.channel
scripts/deploy.sh app
psql -X -v ON_ERROR_STOP=1 -f .env.channelworker/register.sql
```

在 Worker 目录使用生成的 `.env`，执行 `docker compose build`、`docker compose run --rm channelworker check`、`docker compose run --rm channelworker login` 和 `docker compose up -d`。离线检查仅验证本地配置，启动后需用授权和未授权员工分别验证。静态密钥轮换保留原 UserId、实例和渠道规则，停用旧密钥。回滚时先停 Worker、禁用专用密钥，再移走 `.env.channel` 并重新部署。

### 手动配置静态规则

邮件与 Teams 由可信 Worker 核验发送者。Router 和 Engine 各自校验专用 API Key、租户、Agent 和企业域。保持现有 JwtBearer 和 SSO 配置，两端同时开启 `Authentication__EnableApiKey=true` 和 `AgentAccess__RestrictServices=true`。后者会同时约束其他服务密钥，先为现有服务配置规则。以下示例假设渠道使用第一个 Services 条目，已有条目时追加到空闲下标。

```dotenv
AgentAccess__Instance=west
AgentAccess__Services__0__Actor=worker
AgentAccess__Services__0__Tenant=org
AgentAccess__Services__0__Agent=office
AgentAccess__Services__0__ChannelIssuer=https://id.example.org
AgentAccess__Services__0__ChannelDomains__0=corp.example
```

- Actor 使用专用密钥的 UserId。密钥仅交给可信 Worker，持有者可以在本规则内声明员工邮箱。限制网络入口，保护密钥，禁止记录原始请求头。不要将渠道密钥分发给用户或其他服务。
- 密钥 scopes 使用空格分隔的 `channel.sso agent.execute model.invoke conversation.read conversation.write file.read file.write`。工具按需追加最小 scope。禁止 Admin 角色或 `agent.admin`。渠道规则不接受普通密钥。专用密钥仅允许常规 GET /me 自检及渠道协议请求。管理接口、模型覆盖、外部上下文和其他 Agent 仍受限。
- 渠道先 GET `/api/v1/agent/agents`，携带 `X-OpenAgent-Contract: channel-v1`、`X-Agent-Id` 和 `X-OpenAgent-Channel-Email`。仅在目录包含目标 Agent 时使用响应的 `X-OpenAgent-Channel-Owner`。后续请求同时携带该标识。标识绑定实例、签发方、租户、服务主体、员工 subject 和 Agent。它只用于检查身份一致性，无法独立授权。
- Engine 仅在同租户、当前渠道邮箱已验证的 SSO 账户中按去首尾空格、忽略大小写的邮箱查找。仅接受唯一匹配且 Issuer 完全等于 ChannelIssuer 的账户。Basic、登录名、预分配邀请和显示名均不参与。无角色员工只能访问对其开放的 Agent。Router 从 Engine 内部查询身份和角色，再执行用户与角色 ACL。Engine 每次重新检查匹配及平台权限。渠道会话和文件与网页登录隔离。
- 每次 SSO 登记必须提供唯一的 `email` 和唯一的 `email_verified=true`。缺失、重复或未验证时，平台保留用户资料里的历史邮箱与角色，同时撤销渠道匹配资格。重新验证后自动恢复，更换邮箱后仅新地址可用。
- 平台不会主动轮询 IdP。在收到下一次 SSO 登记前，无法感知仅发生在企业目录里的变更。回收邮箱或员工离职前先停用旧身份并清理 OpenAgent 旧账号。不要用共享地址代替个人身份。
- Router 的 Agent 用户名单和知识库 `AllowedUserIds` 使用已解析的 SSO `subject`。知识库检索与索引均执行此检查。会话、文件归属及索引操作记录继续使用渠道分区 ID。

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
