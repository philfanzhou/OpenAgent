# 聊天文生图

Engine.Host 提供默认关闭的 `generate_image` 工具。每个部署可指定一组租户、Agent 和 OpenAI 图片模型。聊天模型仍负责组织提示词、调用工具和交付附件。

## 配置

向 Engine.Host 注入以下环境变量并重启。将占位值替换为实际标识，通过部署密钥管理注入 `ImageGeneration__ApiKey`，不要将密钥写入仓库。

```dotenv
FileAssets__Enabled=true
ImageGeneration__Enabled=true
ImageGeneration__TenantId=<tenant-id>
ImageGeneration__AgentId=<agent-id>
ImageGeneration__Model=<openai-image-model-id>
```

选择支持 [OpenAI Images API](https://developers.openai.com/api/docs/guides/image-generation) 的模型，需接受 PNG 输出并返回 data[0].b64_json。启用后缺少模型、密钥、租户或 Agent 配置会导致启动校验失败。关闭时设置 `ImageGeneration__Enabled=false` 并重启。

## 验收

1. 确认目标 Agent 和用户具备调用 `generate_image` 与 `publish_files` 的权限，聊天客户端支持工具审批。使用有会话 ID 的聊天。
2. 发送“画一张横版的面包店插画并作为附件发送”。核对审批卡上的模型和提示词。拒绝时应无生成请求。
3. 再次发起并批准后，提示词会发送至 OpenAI，可能产生费用。每次生成一张 PNG，默认 1024x1024，也支持 1536x1024 和 1024x1536。提示词最多 4000 个 UTF-16 代码单元。
4. 检查工具返回的 fileId 和后续 `publish_files` 调用，刷新会话后下载附件。切换到未配置的租户或 Agent 确认工具不可见。

HTTP 请求超时 180 秒，响应上限 24 MiB，图片还需符合平台文件限制。超时或存储失败时上游可能已计费，请先检查用量和已有附件。当前没有日额度控制，建议在供应商侧配置费用告警。
