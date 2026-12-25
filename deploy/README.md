# 部署目录

初始化、启动、固定名称及迁移说明统一见 [部署指南](../docs/operations/deployment.md)。

| 入口 | 内容 |
|---|---|
| [openagent/.env.example](openagent/.env.example) | Engine、Router 与 Chat 的共享配置 |
| [openagent/engine/.env.example](openagent/engine/.env.example) | Engine 专用配置 |
| [openagent/router/.env.example](openagent/router/.env.example) | Router 专用配置 |
| [openagent/chat/.env.example](openagent/chat/.env.example) | Chat 可选私有配置与 [共享配置项](openagent/chat.keys) 的覆盖值 |
| [openagent/docker-compose.yml](openagent/docker-compose.yml) | dev 业务栈：Engine、Router、Chat |
| [nginx/](nginx/) | 优先部署的独立 Nginx 与网络定义；`certs/` 证书同时供 Keycloak 使用 |
| [infrastructure/docker-compose.yml](infrastructure/docker-compose.yml) | PostgreSQL、Redis 及可选的 MinIO 和 Keycloak |
| [Keycloak Realm](infrastructure/keycloak/openagent-realm.json) | 首次启动时导入的登录客户端与声明映射 |
| [可选审计采集器](openagent/audit-collector.compose.yml) | 独立启动，读取 [Collector 配置](openagent/audit-collector.yaml) |
| [openagent/preview.compose.yml](openagent/preview.compose.yml) | 开发预览，见 [预览指南](../docs/operations/local-preview.md#并行预览实例) |
