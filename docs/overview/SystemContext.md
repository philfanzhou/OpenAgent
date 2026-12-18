# 系统上下文

OpenAgent 是基于 .NET 10 与 ASP.NET Core 的多服务 Agent 平台。当前代码模块和修改入口见 [开发指南](DevelopmentGuide.md)，运行时细节见 [Design](Design.md)，未完成能力见 [任务清单](../planning/TODO.md)。

## 当前部署与调用边界

```text
浏览器 → Chat 服务 → Router（HTTP 网关）→ Engine.Host（HTTP/SSE 宿主）
                                      ├─ Application：执行协调、会话、模型授权与工具适配
                                      ├─ Capabilities：文件、RAG、内置工具与调用授权
                                      ├─ Runtime：ACP SDK → OpenCode 子进程 → LLM API
                                      ├─ Engine：配置、注册、心跳与热重载
                                      │    └─ Hosting：共享认证、身份与遥测（Router 也使用）
                                      └─ Framework：PostgreSQL、Redis 存储实现
OpenCode → 本轮 MCP 桥 → Application 平台工具 / 外部 MCP
Application → LLM（独立历史压缩服务）
Application → Capabilities → RAG（外部服务）
Application → Capabilities → 文件/对象存储；代码执行由 OpenCode 原生工具承担（宿主放行）
Contracts：跨项目的纯接口、配置、DTO 与无 SDK 的能力定义
```

该图表示运行时调用与宿主组装，不是项目引用白名单。Router 通过 HTTP 转发到 Engine.Host，不引用 Application 或 Capabilities；Application 与 Capabilities 是类库，不独立部署、不暴露 HTTP、不管理宿主生命周期。具体项目引用以 `.csproj` 和架构测试为准。

## 外部依赖与数据主责

| 依赖 | 接口与职责 | 故障或权限边界 |
|---|---|---|
| [OpenCode](../integrations/opencode-runtime.md) / [Pi](../integrations/pi-runtime.md) | ACP 驱动聊天、流式输出和工具迭代 | 原生工具由宿主按运行时放行 |
| [LLM API](../integrations/llm-provider.md) | Microsoft.Extensions.AI 提供工具抽象，Provider SDK 调用摘要与压缩服务 | 调用失败保留 Provider 异常 |
| [MCP Server](../integrations/mcp-server.md) | 平台维护配置与绑定，harness 经 ACP 接收定义并连接 HTTP 或 SSE 服务 | 传输与工具调用生命周期由 harness 和 MCP SDK 管理 |
| [Skill](../modules/capabilities.md) | 从 S3 解包目录或文件系统物化临时目录，供 harness 发现和 `read_skill_file` 读取 | 宿主不直接执行脚本 |
| [RAG](../integrations/rag-service.md) | QdrantAdapter 和 RagFlowAdapter 通过 HTTP REST 检索 | 检索失败返回空结果，主流程继续 |
| [PostgreSQL](../database/README.md) | Npgsql / EF Core 持久化会话、消息、配置和文件引用 | 持久化失败返回错误，不用内存数据替代 |
| [S3 兼容存储](../integrations/file-assets.md) | 文件原始字节、预览、下载与 Skill 包 | 未配置或写入失败时文件端点返回依赖错误 |
| [Redis](DataOwnership.md#redis-键与生命周期) | 缓存、服务发现与分布式协调 | Agent 和 LLM 配置缓存不可用时回源数据库 |
| [身份提供方](../modules/security.md) | 生产 HTTP 身份认证 | 平台执行授权检查 |

联调时按[集成索引](../integrations/README.md)查配置，按[可观测性](Observability.md)关联日志。持久化边界见[数据所有权](DataOwnership.md)，执行错误见[执行模块](../modules/execution.md)。

## 功能范围

| 原需求编号 | 范围 | 详细文档 |
|---|---|---|
| R-01 | ACP 推理与数据库中的 Agent/模型配置 | [Engine](../modules/engine.md) |
| R-02 | 请求管线、验证、追踪与审计 | [Pipeline](../modules/execution.md) |
| R-03～R-06 | Skill、MCP、RAG 与工具调用 | [能力索引](../modules/capabilities.md) |
| R-07 | 会话持久化与独立文件资产 | [会话存储](../modules/conversation.md)、[文件资产](../integrations/file-assets.md) |
| R-08 | 流式推理输出 | [Streaming](../modules/execution.md) |
| R-09 | 错误分类、传播与错误码 | [错误处理](../modules/execution.md) |
| R-10 | 认证、租户与能力授权 | [安全索引](../modules/security.md) |

功能范围不表示全部生产保障已完成；异常重放、压缩恢复、MCP 认证与统一授权的剩余范围见任务清单。HTTP 端点归 Engine.Host/Router，前端归独立 Chat 项目，配置管理归 Engine 及 Host 管理入口。

## Workflow 兼容入口

当前仓库没有 Agent.Workflow 项目、程序集、容器或可部署端点。Router 仅保留 `workflow` 意图和 `RouterSettings:Routing:WorkflowEndpoint` 配置契约，Development 地址是占位配置。

未部署 Workflow 时不应向该入口发送请求，生产推理应转发到已注册的 Engine。接入实现前需补齐鉴权、健康检查、发现、超时降级和集成测试，任务见 F06；占位入口不作为服务可用性证据。
