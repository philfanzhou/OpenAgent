# LLM Provider

聊天模型推理与自动压缩统一由 ACP 对端 OpenCode 按运行时配置执行。平台只解析、授权并传递模型配置，不创建模型 SDK 客户端或单独调用摘要模型。连接格式包括 OpenAI Chat Completions、OpenAI Responses 与 Anthropic Messages，由运行时适配。

## 配置与选择

`LlmProviderProfile` 是租户级独立资源，保存：

- Model ID
- Modality (`Text` 或 `Multimodal`；当前多模态只支持图片)
- Context Tokens (`ContextTokens`，HTTP JSON 为 `contextTokens`)
- API Format
- Endpoint
- Temperature
- API Key（服务端租户绑定加密存储）

`OpenAIImages` 连接供 [文生图工具](image-generation.md) 使用，单独配置在 `config.openCode.imageModels`。

聊天请求可携带 `llmProfileId`，未选择时优先使用 Agent 的默认连接，再回落到内嵌模型。`AgentRuntimeResolver` 按已验证的 tenantId 分别加载 Agent 与 LLM Profile，完成资源授权后创建本次执行的 `LlmConfig`。平台将 LLM 的 `ContextTokens` 传给运行时；压缩策略由 OpenCode 管理，旧 Agent `ContextPolicy` 不再用于平台摘要调用。

当 Profile 的 Modality 为 `Multimodal` 时，受控大小的 `image/*` 文件会以内联二进制内容发送给模型；文本模型、超出限制的图片或读取失败时只保留 fileId manifest，由文件工具按需读取。默认每张图片最多 4 MiB，每次最多 4 张。

```text
AgentRequest(agentId, llmProfileId, tenantId)
  -> IAgentAuthorizationService (Agent 访问范围)
  -> IAgentConfigProvider
  -> ILlmConfigProvider
  -> IAgentAuthorizationService (模型使用权限)
  -> RuntimeAgentExecutor
  -> OpenCodeRuntime -> ACP session/prompt
  -> OpenCode（模型调用、工具循环与自动压缩）
```

管理 API 的 GET 和 PUT 响应均返回空 API Key。模型连接和 Agent 内嵌模型在地址不变时可提交空值或 `***` 掩码保留旧密钥。地址仅忽略末尾斜杠。若已有密钥，修改协议、主机、端口或路径时须重新输入密钥，否则保存和模型连接测试返回 HTTP 400。未配置密钥的服务仍可免密使用。模型和 RAG 的连接测试共用探测客户端，请直接填写最终地址。探测不会自动跟随重定向或保留 Cookie。密钥不得进入前端状态、日志或错误响应。

运行时的 ACP `usage_update` 提供上下文占用（Used）与窗口上限（Size）；它不是完整计费用量，缺失字段不伪造。

平台已移除直接模型交互记录器，原交互日志表和查询 API 保留历史读取。ACP 轮次不会通过原记录器保存模型原始请求/响应，详见 [会话文档](../modules/conversation.md)。密钥与附件原始字节不得写入平台日志。
