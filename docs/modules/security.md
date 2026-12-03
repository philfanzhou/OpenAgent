# Security — 认证、授权与租户

安全域负责 Agent 请求的三道关卡：认证建立可验证的请求身份，权限评估决定资源可用性，租户校验保障多租户数据隔离的第一道防线。

## 认证（Auth）

认证只负责建立可验证的请求身份，不负责角色、Agent ACL、能力权限或租户授权决策。

| 能力 | 行为 |
|---|---|
| Production 登录 | 前端通过企业 IdP 执行 OIDC Authorization Code + PKCE |
| Production API | JWT Bearer 校验 issuer、audience、签名和 lifetime，不接受 URL token；启用第三方 API Key 后，API Key 请求由数据库校验 Bearer 凭据，不访问 Keycloak |
| 密码登录 | Basic 模式下 `/api/v1/auth/password/token` 返回 Basic 凭据，校验内置双账号（`admin` / `test`）或配置的共享密码 |
| 登录态 | access token、refresh token、PKCE verifier/state 仅存于 `sessionStorage`，不进入 `localStorage`；OIDC 会在 access token 到期前自动续期 |
| 租户 | Production 仅信任 `tenant_id`/`tid` claim；客户端 tenant header 不覆盖 claim，不一致返回 403 |
| Development 兼容 | 仅 Development 的 Basic 认证允许 `X-Tenant-Id` 作为 claim 缺失时的回退，并由 Router 净化后转发 |
| 失败 | 401 清理会话并重新登录；403 保留身份并交由授权界面处理 |

```json
{
  "Authentication": {
    "Mode": "JwtBearer",
    "Authority": "https://idp.example.com",
    "Audience": "openagent-api",
    "ClientId": "openagent-chat",
    "Scopes": [ "openid", "profile" ],
    "RequireHttpsMetadata": true,
    "ClockSkewSeconds": 60,
    "AllowDevelopmentAnonymous": false,
    "DevelopmentTenantId": "development"
  }
}
```

生产环境缺少 `Authority`、`Audience` 或 `ClientId` 会启动校验失败；启用 HTTPS metadata 时 Authority 必须为 HTTPS。`Basic` 模式任意环境可用：内置双账号 `admin` / `test`（默认密码与用户名相同），设置 `Authentication:BasicPassword` 后双账号共用该密码。Development 可显式启用匿名兼容，但默认关闭。

### 第三方 API Key 模式

第三方 API Key 是独立于 Basic/JWT Bearer 的新增认证方案，可以与原有方案并存。第三方集成只需开启 `Authentication:EnableApiKey`（默认关闭）；API Key 和其绑定的用户、租户、权限全部保存在 PostgreSQL 的 `openagent.third_party_api_keys` 表中；Router 将 Bearer 凭据交给内部 Engine 查询，明文 Key 不进入配置文件或代码库。`Authentication:EnableKeycloak` 仍独立控制 Keycloak/OIDC 登录入口，不影响 API Key 请求。

请求只支持 `Authorization: Bearer <api-key>`。当前迁移包含两个仅用于本地演示的种子：`oa_demo_tenant_a_2026` 和 `oa_demo_tenant_b_2026`，分别绑定 `tenant-a` 和 `tenant-b`，权限为 `agent.execute model.invoke`，且默认 `IsEnabled=false`；本地联调时需在数据库中显式启用。生产部署必须替换种子凭据或保持禁用。

API Key 的启用状态、租户和 scope 由数据库记录决定，调用方不能通过租户 Header 覆盖。轮换时新增记录、切换调用方凭据，再将旧记录的 `IsEnabled` 设置为 `false`。API Key 模式仍然执行 Agent ACL、能力权限、租户隔离、限流和审计。生产环境应将 Engine 保持为内网服务；Router 与 Engine 必须使用同一个数据库。

### 端点与前端会话

`GET /api/v1/auth/config` 可匿名读取公开登录参数；Basic 密码端点在 Basic 模式映射，内置双账号（`admin` / `test`）任意环境可用。前端交换 OIDC code 后立即清理回调查询参数；OIDC refresh token 仅用于当前标签页的自动续期，不会进入 `localStorage`、URL、日志或错误详情。退出登录或 refresh token 失效后才要求重新进行交互式登录。

`X-Tenant-Id` 只用于 Development 的 Basic 联调。Production 中该 header 不能建立或覆盖租户身份；缺少租户 claim 的受保护资源请求会被拒绝，header 与 claim 不一致时返回 403。Router 仅在 Development 向 Engine 转发从认证上下文解析并净化后的租户值，Production 转发始终移除租户 header。

Engine 的会话执行上下文与存储当前用户上下文统一按 `sub` → `NameIdentifier` → `Identity.Name` 解析用户主体。已认证的 Agent／Admin 请求缺失有效用户主体时返回 `PermissionDenied`，不回退为共享的 `anonymous` 用户。用户 ID、租户 ID 的数据归属比较区分大小写；角色／权限值的大小写规则不变。会话存储与失败路径的访问规则见 [会话访问边界](conversation.md#会话访问边界)。

## 权限评估（Permission）

身份契约 `IAgentUserContext` 位于 Contracts，HTTP 认证与身份建立由 Engine/Hosting 和宿主管道负责。资源授权接口、门闩与实现位于 Capabilities/Security；Application 在运行配置解析、能力发现和实际调用时接入授权，不在业务能力中引入宿主或 SDK 依赖。

```text
IAgentUserContext + AgentAuthorizationRequest
    → IAgentAuthorizationService
    → AgentAuthorizationGate
    → allow 或 AgentException(PermissionDenied)
```

- 双阶段校验：发现阶段过滤可见性，执行阶段复核权限，避免发现与调用之间权限变化仍沿用旧授权。
- `AgentAuthorizationGate` 拒绝时统一返回 `PermissionDenied`。
- `Authorization:Mode` 在能力域注册时选择实现；Options 默认 `AllowAll`，Engine.Host 随仓库提供的 `appsettings.json` 显式配置为 `Claims`。
- Claims 模式拒绝未认证身份；`Admin` 角色允许全部资源；其余身份按 `scope`、`scp`、`permissions` 声明中的空格分隔值匹配 `agent.admin`、`{resource}.{action}` 或 `agent.{action}`，角色和权限值不区分大小写。`AllowAll` 直接放行，不检查认证状态，不能视为认证保护。

Claims 模式按资源类型和动作判断。平台托管的 Agent 另有按具体 Agent ID 的角色名单，其他资源继续使用各自的权限及归属规则。`ResourceId` 仅使用业务标识。

### SSO 用户角色与 Agent 可见性

首位角色管理员由部署方在 Engine 的 `RoleAccess:BootstrapAdmins` 中指定。名单按租户、SSO 签发方 `iss` 与用户标识 `sub` 精确匹配，企业 SSO 只需提供这些身份信息。名单为空时，角色管理入口关闭，首位登录者也不会自动获得管理权限。

1. 预定管理员先用企业 SSO 登录一次，在「设置 → 连接」查看当前租户、SSO 签发方和 SSO 用户 ID。相同字段也可从已认证的 `GET /api/v1/agent/me` 的 `tenantId` 与 `ssoIdentity` 读取。
2. 由部署方用这三个实际值填写 Engine 的环境变量。Compose 部署将其写入 `deploy/openagent/engine/.env` 后重新创建 Engine 容器。所有 Engine 实例应使用相同名单，可以按索引添加多个管理员。

   ```dotenv
   RoleAccess__BootstrapAdmins__0__TenantId=example-tenant
   RoleAccess__BootstrapAdmins__0__Issuer=https://id.example.com/realms/company
   RoleAccess__BootstrapAdmins__0__Subject=example-oidc-subject
   ```
3. 管理员刷新工作台，在「设置 → 用户与角色」创建第一个业务角色。目标用户登录工作台后会登记，管理员可在「用户角色」按用户名或 SSO 用户 ID 搜索并分配。用户名取 `preferred_username`，缺失时依次使用登录名声明或 `sub`。改名后，原角色绑定随同一 SSO 身份保留。
4. 在「角色权限」为 Agent 选择「当前租户所有用户」或「仅指定角色」，然后保存。受限模式留空时，聊天目录隐藏该 Agent，用户也无法发起新轮次。工作台用户刷新目录即可看到最新结果。

每个 SSO 用户在当前租户可分配一个本地角色，用来匹配 Agent 名单。管理权限由 Engine 的管理员名单授予。管理员使用受限 Agent 时也要满足对应名单和既有执行授权。已有和新建 Agent 缺省沿用租户内可见性。未分配角色的用户、Basic 与 API Key 身份只适用未受本地名单限制的 Agent。需要自动路由的环境应保持内部调用所需的意图 Agent 对相应调用身份可用。

Engine 的目录和新轮次从 PostgreSQL 读取规则。Router 使用带当前用户凭据的 Engine 目录，并继续应用已有的 Router ACL；外部供应方目录继续使用供应方及 Router 的规则。已开始的轮次与用户已有的会话历史仍按原有生命周期和归属规则处理。管理 API 位于 `/api/v1/admin/role-access`，Router 仅转发这一组角色管理路由到 Engine 的权限校验。数据模型与部署顺序见 [配置表](../database/tables/Configurations.md#角色与-agent-访问)。

## 租户校验（Tenant）

TenantValidation 确保请求的用户上下文中包含有效的 TenantId：`EngineAdmissionMiddleware` 在请求入口（认证中间件之后）校验 `userContext.TenantId`，缺失时抛 `TenantDataIsolationException`（ErrorCode 5003），由 `AgentExceptionHandlerMiddleware` 经 `ErrorMapper` 映射为 HTTP 400。

仅校验 TenantId 是否存在，不校验租户存在性、状态或数据归属；存储层负责实际数据隔离。

## 代码入口

- 认证 Handler 与注册：`Backend/src/OpenAgent.Engine/Hosting/Security/`（BasicAuthenticationHandler、ApiKeyAuthenticationHandler）、`Hosting/Authentication/AgentAuthenticationExtensions.cs`、`AuthenticationEndpointExtensions.cs`。
- 第三方 Key 身份查询：`Backend/src/OpenAgent.Framework/Security/EfThirdPartyApiKeyIdentityResolver.cs`。
- 身份上下文映射：`Backend/src/OpenAgent.Engine.Host/Middleware/AgentUserContextMiddleware.cs`；租户校验：`EngineAdmissionMiddleware.cs`。
- 授权接口与实现：`Backend/src/OpenAgent.Contracts/Security/`（AgentUserContext、AgentAuthorization）、`Backend/src/OpenAgent.Capabilities/Security/`（IAgentAuthorizationService、Claims/AllowAll 实现、AgentAuthorizationGate）。
- 测试：`Backend/tests/OpenAgent.Capabilities.Tests/Security/AgentAuthorizationGateTests.cs`。
- 前端会话与 PKCE：[OpenAgent.Chat 的 API 层](https://github.com/philfanzhou/OpenAgent.Chat/blob/main/src/api.ts) 及其认证模块。
