# 部署目录

初始化、启动、固定名称及迁移说明统一见 [部署指南](../docs/operations/deployment.md)。

| 入口 | 内容 |
|---|---|
| [openagent/.env.example](openagent/.env.example) | 共享认证与 Engine / Router 共用运行配置 |
| [openagent/backend.keys](openagent/backend.keys) | Engine / Router 共享变量名清单，无需填写 |
| [openagent/engine/.env.example](openagent/engine/.env.example) | Engine 专用配置 |
| [openagent/router/.env.example](openagent/router/.env.example) | Router 专用配置 |
| [openagent/chat/.env.example](openagent/chat/.env.example) | Chat 公开地址 |
| [openagent/docker-compose.yml](openagent/docker-compose.yml) | 业务栈：Engine、Router、服务端 Chat |
| [nginx/](nginx/) | 优先部署的独立 Nginx 与网络定义；`certs/` 证书同时供 Keycloak 使用 |
| [infrastructure/docker-compose.yml](infrastructure/docker-compose.yml) | 原基础设施配置，保持不变 |
| [infrastructure/keycloak/realm/](infrastructure/keycloak/realm/) | 原 Realm 配置 |
| [openagent/preview.compose.yml](openagent/preview.compose.yml) | 开发预览，见 [预览指南](../docs/operations/parallel-previews.md) |
