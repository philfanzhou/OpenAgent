# Keycloak 本地认证集成

本目录提供 OpenAgent 的本地 Keycloak OIDC 集成。它只用于本地开发和集成测试，生产环境应替换为 HTTPS、正式数据库、密钥管理和企业域控/LDAP 配置。

## 启动

先按 [部署指南](../operations/deployment.md) 运行 `scripts/deploy.sh init`。
应用项目固定为 `openagent-app`、入口为 `openagent-nginx`；应用通过固定的 `openagent-infrastructure` 网络连接基础设施。
在共享 `deploy/openagent/.env` 中检查公开 Authority 和内部 HTTPS MetadataAddress，须与现有 IdP 一致且 CA 受信任。

```bash
# 基础设施仍单独管理；先准备其专用 .env，按原 Compose 填写数据库/S3等凭据。
# 已有基础设施保持原配置，需要内置 Keycloak 时启用其 profile。
docker compose --env-file deploy/infrastructure/.env -f deploy/infrastructure/docker-compose.yml --profile storage --profile keycloak up -d
scripts/build-images.sh
scripts/deploy.sh
```

访问（证书已被系统信任时）：

- 工作台：`https://localhost:8081`
- Keycloak 管理台：`https://localhost:58081/admin/`
- Keycloak Realm：`openagent`
- 管理员：默认用户名为 `admin`，可通过 `OPENAGENT_KEYCLOAK_ADMIN_USERNAME` 修改。启动前必须设置 `OPENAGENT_KEYCLOAK_ADMIN_PASSWORD`
- 用户和租户组织：不在 Realm 文件中预置，需要在管理台手动创建

公开地址固定使用 HTTPS。基础设施配置保持不变，Keycloak 的 PEM 证书 `tls.crt`、私钥 `tls.key`
与 Nginx 共用 `deploy/nginx/certs/`；自定义位置时，按[部署指南](../operations/deployment.md#证书数据卷与迁移)设置 Nginx 证书目录。
Keycloak 容器内 HTTPS 端口固定为 `8443`，默认按公开 Issuer 发现元数据。内部地址不同时可显式指定受信任的 HTTPS discovery 地址。

Realm、OIDC Client、API audience、`tenant_id` claim 和 Organization 能力由 [openagent-realm.json](../../deploy/infrastructure/keycloak/openagent-realm.json) 导入；用户、密码、邮箱和租户组织由业务管理员手动维护。

在 Realm Settings → User Profile 中定义单值字符串属性 `tenant_id`，只允许管理员编辑。管理员为每个用户设置该值，禁止用户通过注册或个人资料自行切换租户。Chat 客户端的 `tenant-id` 映射器从该属性读取租户，无默认值。

### 已有 Realm 迁移

首次导入以外，重启不会覆盖已有 Realm。先备份现有配置，核对用户、组织和历史业务数据的租户归属，逐个补齐用户属性。然后在 `openagent-chat` 的专属客户端范围中，将原固定声明映射器替换为 **User Attribute**。User Attribute 和 Token Claim Name 都填写 `tenant_id`，类型选 String，关闭多值，启用 Access Token、ID Token 和 UserInfo。确认没有其他映射器继续发放固定的 `tenant_id` 或冲突的 `tid`。

安排用户重新登录，并在旧令牌失效后验证不同租户账号的访问范围。配置变更不会改写已签发的令牌，也不会迁移历史数据。

停止应用时只删除应用容器，不影响 PostgreSQL、Redis、MinIO 数据：

```bash
docker compose -p openagent-app \
  -f deploy/openagent/docker-compose.yml \
  down
```

基础设施生命周期单独管理；停止业务不应删除 PostgreSQL 或 Data Protection 数据卷。

## 功能开关

认证配置统一放在共享 `deploy/openagent/.env`，以 env_file 同时注入 Engine / Router。生产环境示例：

```dotenv
ASPNETCORE_ENVIRONMENT=Production
Authentication__Mode=JwtBearer
Authentication__AllowDevelopmentAnonymous=false
Authentication__Audience=openagent-api
Authentication__Authority=https://sso.example.com/realms/openagent
Authentication__ClientId=openagent-chat
```

- `Authentication__Mode` 支持 Basic 与 JwtBearer。应用默认 Basic，当前部署示例显式选择 JWT；如改用 Basic，直接在共享 `.env` 设置 `Authentication__BasicPassword`，Production 下不能留空。
- `Authentication__EnableApiKey=true` 时，Router 和 Engine 增加数据库中的第三方 Bearer API Key 认证，不访问 Keycloak；该开关与 `Authentication__Mode` 并存，不替换 Basic/JWT Bearer 方案。API Key 记录位于 `openagent.third_party_api_keys`。
- 在 `deploy/openagent/.env` 中填写 `OPENAGENT_CHAT_PUBLIC_ORIGIN=https://chat.example.com`，注册回调 `https://chat.example.com/auth/callback` 和退出返回地址 `https://chat.example.com/`。升级时核对 [Chat 配置优先级](../operations/environment-variables.md#chat-环境变量及优先级)。
- `Authentication__Audience` 指定 API 的 JWT 受众。
- 共享配置 `Authentication__Authority` 是浏览器使用的公开 Issuer 地址；`Authentication__MetadataAddress` 是 Engine/Router 访问 discovery 的服务端地址。
- Engine 和 Router 固定解析认证 token 中的租户 claim，并在 Agent/管理接口缺少租户时拒绝请求，不提供关闭租户隔离的配置。
- 本地 Realm 已启用 Organization。`organization` scope 可提供组织信息，租户声明由独立的用户属性映射器生成。
- 请确认发给 API 的 Access Token 包含登录名 `preferred_username` 或 `username`。只在 ID Token 或 UserInfo 中提供登录名时，Engine 无法读取。详见[用户登记与授权](../modules/security.md#平台用户角色与-agent-可见性)。
- 邮箱由 Keycloak 用户资料维护，并通过 OIDC `email` scope 返回。

退出登录会调用 Keycloak 的 OIDC end-session endpoint，并在下一次登录时发送 `prompt=login`，避免浏览器保留 Keycloak SSO 会话导致“退出后直接进入”。

## 认证边界

- Keycloak 负责用户、密码、OIDC 登录和 JWT 签发。
- Router 和 Engine 都验证 issuer、audience、签名和有效期。
- `sub` 是用户身份，`tenant_id` 是本地测试租户 claim；生产环境不能由客户端 header 建立租户身份。
- `MetadataAddress` 只用于容器内访问 Keycloak 的 backchannel discovery；浏览器仍使用 `Authority` 的公开地址。
- OpenAgent 的 Agent、会话、文件、MCP、Skill 和实际副作用授权仍由服务端授权层负责，不由本地 Realm 角色直接替代。

## 验证

```bash
curl -fsS -H 'X-OpenAgent-Request: 1' https://chat.example.com/auth/session
curl -i http://localhost:55011/api/v1/agent/me
```

第二个请求应为 `401`。在管理台手动创建用户和 Organization 后，浏览器登录应显示 JWT 中配置的用户名、邮箱和租户。

使用组织管理时，管理员应核对用户属性与组织归属。平台依据令牌中的 `tenant_id` 或 `tid` 授权，不自动比对 Organization alias。缺少可信租户声明时，Router 对 Agent 和管理请求返回 403。
