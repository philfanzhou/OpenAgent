# Security — 认证、授权与租户

安全域负责 Agent 请求的三道关卡：认证建立可验证的请求身份，权限评估决定资源可用性，租户校验保障多租户数据隔离的第一道防线。

## 认证（Auth）

认证只负责建立可验证的请求身份，不负责角色、Agent ACL、能力权限或租户授权决策。

| 能力 | 行为 |
|---|---|
| Basic 登录 | Chat 通过 `POST /auth/login/password` 接收账号密码，向配置的 Router 请求 `GET /api/v1/agent/me` 验证身份。浏览器不保存 Basic 凭据。 |
| OIDC 登录 | Chat 服务端与企业 IdP 执行 OIDC Authorization Code + PKCE |
| JwtBearer API | JWT Bearer 校验 issuer、audience、签名和 lifetime，不接受 URL token；启用第三方 API Key 后，API Key 请求由数据库校验 Bearer 凭据，不访问 Keycloak |
| 登录态 | Chat 服务端在内存中保存并续期凭据。浏览器使用 HttpOnly 会话 Cookie 和 CSRF 校验值 |
| 租户 | Production 仅信任 `tenant_id`/`tid` claim；客户端 tenant header 不覆盖 claim，不一致返回 403 |
| Development 兼容 | 仅 Development 的 Basic 认证允许 `X-Tenant-Id` 作为 claim 缺失时的回退，并由 Router 净化后转发 |
| 失败 | 401 清理会话并重新登录；403 保留身份并交由授权界面处理 |

```json
{
  "Authentication": {
    "Mode": "JwtBearer",
    "Authority": "https://idp.example.com",
    "Audience": "openagent-api",
    "RequireHttpsMetadata": true,
    "ClockSkewSeconds": 60,
    "AllowDevelopmentAnonymous": false,
    "DevelopmentTenantId": "development"
  }
}
```

生产环境缺少 `Authority` 或 `Audience` 会启动校验失败；启用 HTTPS metadata 时 Authority 必须为 HTTPS。`Basic` 模式任意环境可用：内置双账号 `admin` / `test`（默认密码与用户名相同），设置 `Authentication:BasicPassword` 后双账号共用该密码。Development 可显式启用匿名兼容，但默认关闭。

### 第三方 API Key 模式

工作台 JWT 仅用于用户身份。Router 和 Engine 拒绝带有 `idtyp=app` 或 `gty`、`grant_type` 值为 `client_credentials`、`client-credentials` 的令牌，防止机器身份参与用户登记和首位管理员初始化。未标明身份类型的机器令牌无法可靠区分，部署时应在身份提供方为工作台配置仅限用户的 audience。机器集成使用平台 API Key。

Router 查询角色失败或返回的租户、用户不匹配时，目录排除无法确认权限的 Agent，保留同一或其他服务商中独立通过授权的 Agent。如果发生授权服务故障且没有可返回的 Agent，目录返回 HTTP 503。显式指定 Agent 时只校验同名候选。目标授权查询失败返回 HTTP 503，目标不存在或确认无权访问返回 HTTP 404。

第三方 API Key 是独立于 Basic/JWT Bearer 的新增认证方案，可以与原有方案并存。第三方集成只需开启 `Authentication:EnableApiKey`（默认关闭）；API Key 和其绑定的用户、租户、权限全部保存在 PostgreSQL 的 `openagent.third_party_api_keys` 表中；Router 将 Bearer 凭据交给内部 Engine 查询，明文 Key 不进入配置文件或代码库。

请求只支持 `Authorization: Bearer <api-key>`。当前迁移包含两个仅用于本地演示的种子：`oa_demo_tenant_a_2026` 和 `oa_demo_tenant_b_2026`，分别绑定 `tenant-a` 和 `tenant-b`，权限为 `agent.execute model.invoke`，且默认 `IsEnabled=false`；本地联调时需在数据库中显式启用。生产部署必须替换种子凭据或保持禁用。

API Key 的启用状态、租户和 scope 由数据库记录决定，调用方不能通过租户 Header 覆盖。轮换时新增记录、切换调用方凭据，再将旧记录的 `IsEnabled` 设置为 `false`。API Key 模式仍然执行 Agent ACL、能力权限、租户隔离、限流和审计。生产环境应将 Engine 保持为内网服务；Router 与 Engine 必须使用同一个数据库。

### 端点与前端会话

Chat 提供 `GET /auth/session`、`POST /auth/login`、`GET /auth/callback` 和 `POST /auth/logout`。Router 与 Engine 只校验请求凭据，保留 Basic 失败锁定和 JWT 校验。

`X-Tenant-Id` 只用于 Development 的 Basic 联调。Production 中该 header 不能建立或覆盖租户身份；缺少租户 claim 的受保护资源请求会被拒绝，header 与 claim 不一致时返回 403。Router 仅在 Development 向 Engine 转发从认证上下文解析并净化后的租户值，Production 转发始终移除租户 header。

Engine 的会话执行上下文与存储当前用户上下文统一按 `sub` → `NameIdentifier` → `Identity.Name` 解析用户主体。已认证的 Agent／Admin 请求缺失有效用户主体时返回 `PermissionDenied`，不回退为共享的 `anonymous` 用户。用户 ID、租户 ID 的数据归属比较区分大小写；角色／权限值的大小写规则不变。会话存储与失败路径的访问规则见 [会话访问边界](conversation.md#会话访问边界)。

## 权限评估（Permission）

身份契约 `IAgentUserContext` 位于 Contracts，HTTP 认证与身份建立由 Engine/Hosting 和宿主管道负责。资源授权接口与实现位于 Capabilities/Security；Application 在运行配置解析、能力发现和实际调用时接入授权，不在业务能力中引入宿主或 SDK 依赖。

```text
管理请求 → PlatformAdmin 策略 → 租户内置 Admin → 资源归属检查
聊天请求 → IAgentAuthorizationService → Agent 名单 → 已启用能力与资源限制
第三方 API Key → 数据库授权范围 → Agent 名单 → 已启用能力与资源限制
```

- Router 与 Engine 通过 `RequestIdentity` 映射用户主体、租户和资料。后台执行使用当前轮次的身份快照。
- Engine 仅注册 `PlatformAgentAuthorizationService`。原有 `Authorization:Mode` 不再生效，测试替身只在测试工程中注册。管理接口在绑定请求正文之前执行 `PlatformAdmin` 策略。
- SSO 只验证身份、解析租户并提供用户资料。令牌中的角色、组、scope 和权限不参与业务授权。已验证的 Basic 登录使用同一份租户角色表。第三方 API Key 的权限独立来自平台数据库。
- 已认证的工作台用户可以列出并使用本租户模型。可用 Agent 包括通用 Agent 和当前平台角色获准使用的受限 Agent。发现和调用工具、MCP、Skill 时检查所属 Agent 的权限，单次执行内复用相同 Agent 的判定，下一轮重新读取。能力必须由 Agent 启用，资源本身的访问限制和审批仍然有效。
- Router 的 Redis ACL 如需匹配角色，使用当前凭据调用 Engine 内部只读接口 `GET /api/v1/agent/current-roles`。该请求不登记用户，返回的租户与用户主体必须匹配。部署时先升级 Engine 再升级 Router。Router 和知识库里的角色名单匹配平台角色名。平台暂无用户组映射，原来只允许 SSO 组的资源需由管理员明确改配平台角色，否则保持受限。

### 平台用户角色与 Agent 可见性

系统配置读取、写入、连接测试和角色管理统一查询当前租户的数据库角色。只有分配到内置 `Admin` 的用户拥有管理权限。SSO 令牌的角色、Basic 账号名称和同名普通业务角色均不能直接授权。

工作台读取 `GET /api/v1/agent/me` 时，Engine 在 PostgreSQL 事务内按租户登记身份并返回当前角色。角色名称和管理员标志来自同一条记录。SSO 使用 `iss` 与 `sub`，已验证密码的 Basic 使用 `urn:openagent:basic` 与登录名。匿名开发身份和 API Key 不参与初始化。默认由每个租户首位完成登记的用户获得内置 Admin。租户内并发登录串行处理。

如需指定初始管理员，在所有 Engine 实例的 `engine/.env` 中设置 `OPENAGENT_INITIAL_ADMIN_USERNAME`。非空时关闭首登自动授权。按登录名精确匹配，区分大小写。Basic 使用登录名，SSO 取 `preferred_username` 或 `username`，不使用显示名或用户 ID 作为授权依据。请保证登录名唯一且不可由其他用户自行认领。该配置适用于所有未初始化的租户，指定用户必须能登录目标租户。已有初始管理员记录的租户继续使用原记录。首次升级登记时，内置角色取代该用户原有的单一业务角色，请检查其受限 Agent 访问名单。

管理员交接时，先给另一位已登录用户分配内置 Admin，再调整原管理员的角色。系统禁止移除最后一名管理员。初始管理员记录仅用于展示和首次升级，不会在交接后重新授权。内置 Admin 不支持按登录名或邮箱预分配。

1. 管理员打开「设置 → 角色配置」，新建业务角色。
2. 用户使用企业 SSO 登录工作台后出现在用户列表。管理员按角色筛选，或按用户名、邮箱、SSO 用户 ID 搜索，直接在行内选择角色，也可以勾选多个用户后批量设置。Engine 从 Access Token 依次读取 `preferred_username`、`username`。首次登记缺少登录名时，列表依次显示 `name`、已验证邮箱、`sub`。显示名和 `sub` 不参与登录名授权。已有用户名等于 `sub` 时，下次访问 `/api/v1/agent/me` 可自动补齐，身份和角色绑定保持不变。
3. 尚未登录的同事可以预分配：填写其登录名或已验证的邮箱并选择角色。预分配以「待登录」出现在同一个列表里，可以改角色或删除。对方首次登录时，Engine 在登记事务内按登录名或已验证邮箱匹配（忽略首尾空格和大小写），把角色写到用户记录并删除预分配；管理员已经在用户列表里设置的角色不会被预分配覆盖。登录名或邮箱对应的用户已经登录过时，预分配被拒绝，应直接在列表中设置角色。
4. 在「Agent 访问范围」为 Agent 选择「所有用户」或「仅指定角色」，然后保存该行。受限模式留空时，聊天目录隐藏该 Agent，用户也无法发起新轮次。工作台用户刷新目录即可看到最新结果。

每个已登记用户在当前租户可分配一个本地业务角色，用来匹配 Agent 名单。角色管理员使用受限 Agent 时也要满足对应名单和既有执行授权。已有和新建 Agent 缺省沿用租户内可见性。未分配角色的用户与 API Key 身份只适用未受本地名单限制的 Agent。需要自动路由的环境应保持内部调用所需的意图 Agent 对相应调用身份可用。

Engine 的目录和新轮次从 PostgreSQL 读取规则，流式轮次使用运行快照里保留的平台身份判定，结果与非流式一致。Router 使用带当前用户凭据的 Engine 目录，并继续应用已有的 Router ACL；外部供应方目录继续使用供应方及 Router 的规则。已开始的轮次与用户已有的会话历史仍按原有生命周期和归属规则处理。

管理 API 位于 `/api/v1/admin/role-access`，Router 在所有环境逐条转发这一组路由，由 Engine 校验租户的角色管理员。`GET /users` 把已登录用户和待登录的预分配合并、排序并分页返回，可按搜索词、角色或「未分配」过滤；`GET /users/summary` 返回筛选用的计数；`/invitations` 的新增、改角色和删除只作用于预分配。数据模型与部署顺序见 [配置表](../database/tables/Configurations.md#角色与-agent-访问)。

### 管理端按 Agent 权限过滤

Agent、MCP、Skill 与 RAG 的管理 API 用同一份 Agent 名单计算当前用户有权限的 Agent 集合，实现位于 `Backend/src/OpenAgent.Engine.Host/Endpoints/AgentAccess.cs`：只有平台管理员可以进入管理端，具体资源继续按 Agent 名单及归属过滤。同一管理请求内复用已计算的可访问范围。

- **Agent 配置**：`GET /api/v1/admin/agents` 只返回有权限的 Agent，按 ID 读取或保存无权限的 Agent 返回 404。
- **MCP 与 Skill**：归属的 Agent 全部无权限时资源不可见（列表不返回，按 ID 操作返回 404）；响应里的 `agentIds` 去掉无权限的 Agent，不泄露受限 Agent 的存在。归属写入只能增删自己有权限的 Agent，其余原样保留；删除资源要求对全部归属 Agent 都有权限，否则 403。合并规则见 [Agent 归属](../integrations/mcp-server.md#agent-归属)。
- **RAG**：`GET /api/v1/admin/rag/instances` 按实例的 `agentIds` 过滤。通用实例和至少绑定一个可访问 Agent 的实例可见。存储该实例的 Agent 无权访问时，列表隐藏其 ID，资源只读。修改或删除须能管理原绑定的所有 Agent 和存储该实例的 Agent。

普通用户可查看自己的登录信息和工作台健康状态。管理接口的读取、写入和连接测试都要求内置 Admin 权限。Skill 同名重传在写对象和发布前验证全部绑定，保留已有绑定。运行时的聊天目录过滤与轮次授权沿用原有规则，不经过这里。

## 租户校验（Tenant）

TenantValidation 确保请求的用户上下文中包含有效的 TenantId：`AgentUserContextMiddleware` 在请求入口（认证中间件之后）校验 `userContext.TenantId`，缺失时抛 `TenantDataIsolationException`（ErrorCode 5003），由 `AgentExceptionHandlerMiddleware` 经 `ErrorMapper` 映射为 HTTP 400。

仅校验 TenantId 是否存在，不校验租户存在性、状态或数据归属；存储层负责实际数据隔离。

## 代码入口

- 认证 Handler 与注册：`Backend/src/OpenAgent.Engine/Hosting/Security/`（BasicAuthenticationHandler、ApiKeyAuthenticationHandler）、`Hosting/Authentication/AgentAuthenticationExtensions.cs`。
- 第三方 Key 身份查询：`Backend/src/OpenAgent.Framework/Security/EfThirdPartyApiKeyIdentityResolver.cs`。
- 身份上下文映射：`Backend/src/OpenAgent.Engine.Host/Middleware/AgentUserContextMiddleware.cs`；租户校验：`EngineAdmissionMiddleware.cs`。
- SSO 用户角色与预分配：契约 `Backend/src/OpenAgent.Contracts/Security/RoleAccess.cs`，存储 `Backend/src/OpenAgent.Framework/Security/RoleAccessStore.cs`，管理端点 `Backend/src/OpenAgent.Engine.Host/Endpoints/Admin/Roles/`。
- 管理端按 Agent 权限过滤：`Backend/src/OpenAgent.Engine.Host/Endpoints/AgentAccess.cs`。
- 授权接口与实现：`Backend/src/OpenAgent.Contracts/Security/`（AgentUserContext、AgentAuthorization）、`Backend/src/OpenAgent.Capabilities/Security/`（IAgentAuthorizationService、PlatformAgentAuthorizationService、AgentAuthorizationExtensions）。
- 测试：`Backend/tests/OpenAgent.Capabilities.Tests/Security/AgentAuthorizationExtensionsTests.cs`；角色登记、预分配与端点：`Backend/tests/OpenAgent.Framework.Tests/RoleAccessStoreTests.cs`（需 `OPENAGENT_TEST_ROLE_DATABASE`）、`Backend/tests/OpenAgent.Engine.Tests/Hosting/RoleAccessEndpointsTests.cs`、`Backend/tests/OpenAgent.Router.Tests/Integration/RouterHostIntegrationTests.cs`。
- 会话与 PKCE 位于 OpenAgent.Chat 的 `server/Sessions.cs` 和 `server/OidcClient.cs`。
