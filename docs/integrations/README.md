# 集成点索引

本目录按外部系统组织集成文档。

| 集成点 | 说明 | 文档 |
|--------|------|------|
| OpenCode ACP 运行时 | 平台执行、工具桥接、配置与验证范围 | [opencode-runtime.md](opencode-runtime.md) |
| Pi ACP 运行时 | 租户启用方式、临时工作区与历史续聊 | [pi-runtime.md](pi-runtime.md) |
| 原生压缩 | 上下文窗口快照与 SSE 示例 | [压缩事件](../modules/conversation.md#原生压缩与上下文窗口) |
| ACP SDK | 单包 C# 协议、Client/Agent、进程、八阶段与验证 | [acp-dotnet-sdk](acp-dotnet-sdk/README.md) |
| 文生图 | OpenAI 兼容连接、Agent 绑定、审批与附件交付 | [image-generation](image-generation.md) |
| LLM Provider | 大模型推理（OpenAI/Azure OpenAI/Anthropic） | [llm-provider](llm-provider.md) |
| 配置目录 / Matrix 接入边界 | 当前 Engine 配置读取与运行前解析；Matrix 为后续可替换来源 | [matrix](matrix.md) |
| Agent Provider | Router 意图识别与第三方 Agent 服务接入 | [agent-provider.md](./agent-provider.md) |
| Intern Decision | 意图识别服务请求、授权候选和故障降级 | [Router](../modules/router.md#intern-decision-路由接口) |
| File Assets | 独立用户文件、S3 兼容对象存储、预览与模型文件能力 | [file-assets.md](./file-assets.md) |
| PostgreSQL | EF Core 会话与文件资产持久化 | [../database/](../database/) |
| MCP Server | 外部工具协议（Model Context Protocol） | [mcp-server](mcp-server.md) |
| RAG Service | 知识检索（Qdrant/RagFlow） | [RAG](../modules/capabilities.md#rag) |
| Redis（Engine 视角）| 缓存、服务注册与会话锁 | [数据所有权](../overview/DataOwnership.md#redis-键与生命周期) |
| Keycloak | 本地 OIDC/JWT、Realm、SPA Client 与测试用户 | [keycloak](keycloak.md) |
