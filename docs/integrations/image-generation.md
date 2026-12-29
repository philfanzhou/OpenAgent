# OpenAI 兼容文生图

`generate_image` 是需人工审批的聊天工具。聊天模型组织提示词，Engine 调用独立的生图连接，将结果保存为当前会话的文件，再由聊天模型调用 `publish_files` 交付。启用前请确认文件存储可用、`FileAssets__Enabled=true`，并使用支持工具审批的客户端。

## 1. 在当前租户保存生图连接

使用已有模型管理 API。以下请求中的 `art` 是自定义连接 ID，`modelId` 为供应商提供的模型名称。用实际地址和密钥替换示例值。生产环境建议使用 HTTPS。

`PUT /api/v1/admin/llm/art`

```json
{
  "name": "商品配图",
  "format": "OpenAIImages",
  "endpoint": "https://gateway.example.com/api/v1",
  "modelId": "vendor-image-model",
  "apiKey": "<供应商密钥>"
}
```

- 官方服务的基地址为 `https://api.openai.com/v1`。第三方必须实现同步 `POST <基地址>/images/generations`。基地址要包含版本或代理路径，也可直接填写完整生成地址。禁止在地址中放入用户凭据、查询参数或片段。
- 密钥沿用平台的租户加密和脱敏机制。新建连接时留空可接入免密网关。更新时空值保留已有密钥，修改服务基地址时必须重新输入已有密钥或新密钥。不要将密钥写进提示词、Agent 配置或仓库。
- `GET /api/v1/admin/llm/art` 可核对保存结果，返回的 `apiKey` 应为空。带上 `id: "art"` 和上述配置可调用 `POST /api/v1/admin/llm/test-connection`。探测只请求 `GET <基地址>/models`，不会发起生图。部分兼容网关缺少此接口，实际生图仍需单独验收。
- 生图连接可省略 `contextTokens`。它不会出现在聊天选模列表中，也不能用作 `llmProfileId`、默认或内嵌聊天模型。`Multimodal` 表示聊天模型能接收图片，和生成图片分开配置。

## 2. 绑定 Agent

先通过 `GET /api/v1/admin/agents/{agentId}` 读取最新配置，保留其他字段及 `currentVersion`，仅修改 `config.openCode.imageModels`，再用 `PUT /api/v1/admin/agents/{agentId}/config` 回写完整文档并重新读取。以下仅为要修改的局部字段。

```json
{
  "imageModels": [
    { "profileId": "art", "sizes": ["1024x1024", "1536x1024", "1024x1536"] }
  ]
}
```

- 新 Agent 默认关闭。旧客户端未传此字段时保留已有绑定，显式传 `[]` 关闭。配置保存在既有 Agent JSON 列中，适用于 OpenCode 和 Pi 的平台工具。
- 可按优先顺序绑定多个同租户生图连接。默认使用首个可用且已授权的连接、该连接的首个尺寸。可显式指定 `profileId` 和 `size`。不会在一次调用失败后自动换模型。
- 每个 Agent 最多 16 个连接，每个连接最多 16 个不重复的尺寸。尺寸为正整数宽高，以小写 `x` 分隔，单边最多 4096。请按供应商实际支持的尺寸填写。省略 `sizes` 时使用示例中的三种尺寸。
- 保留既有 Agent、Tool、Function 授权检查。在发现及调用时使用 `Model` 资源 `<profileId>/<modelId>` 和 `invoke` 动作。审批通过后用新的授权作用域复核工具和函数权限，再读取 Agent 绑定及模型配置。直接解析本次校验过的数据库记录中的密钥，避免使用聊天缓存里的过期凭据。已配置的密钥解析失败时终止调用。权限、目标地址、模型或允许尺寸不再匹配时中止。删除模型后悬空的引用不会提供工具，重新使用同名连接 ID 前请核对已有绑定。

## 3. 确认能生成和交付

在新一轮会话中请求“画一张横版面包店插图并作为附件发送”。模型可调用以下工具参数。

```json
{ "profileId": "art", "prompt": "Warm bakery storefront at sunrise", "size": "1536x1024" }
```

1. 多节点部署时审批请求需路由到挂起该轮次的 Engine。若收到 `409 approval_not_local`，应恢复原会话路由，避免另起一次付费调用。检查审批预览中的目标服务、模型、尺寸和提示词。拒绝时不应向供应商发送请求。批准后提示词将发往该服务，可能收费。
2. 每次只生成一张图片，提示词最多 4000 个 UTF-16 代码单元。供应商请求仅包含 `model`、`prompt`、`size`、`n: 1`。有密钥时用 Bearer 鉴权，禁止认证请求自动跳转。
3. 供应商需默认返回 `data[0].b64_json` 或 `data[0].url`。URL 必须为可公开下载的 HTTP(S) 地址，若需鉴权请使用短期签名链接。下载不附带模型密钥，逐跳校验目标并在连接时复核 DNS，拒绝本机和内网地址。内网网关可直接返回 Base64。
4. 校验实际尺寸和图片内容，仅接受 PNG、JPEG、WebP。响应 JSON 和 URL 下载各自上限为 24 MiB，图片还受文件大小策略限制。整体网络请求限时 180 秒，其中下载最长 30 秒。
5. 检查工具返回的 `fileId`、后续 `publish_files` 调用和聊天附件，刷新后重新下载。超时或保存失败时供应商可能已计费，请先核对用量。平台没有自动计费重试或每日配额。

## 升级与扩展

本版移除了草稿中的 `ImageGeneration__*` 独立配置，试用过旧版的部署需按上面两步新建连接并绑定 Agent。无需数据库迁移。由于新增了持久化协议枚举，混合版本部署应先升级所有读取模型配置的服务，再写入 `OpenAIImages`。

仅兼容聊天接口、返回异步任务 ID 或使用原生厂商协议的服务需要独立适配。在 Contracts 中声明新 `ApiFormat` 并纳入 `IsImageGeneration()`，补充地址校验和连通性探测，在 Capabilities 中实现并注册 `IImageGenerationProvider`。适配器处理协议、鉴权及取回图片，返回原始字节。模型授权、审批、文件校验与交付由公共流程处理。
