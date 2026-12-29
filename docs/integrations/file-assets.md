# 文件资产与对象存储

文件资产独立于会话：PostgreSQL 保存资产、所有者、状态、实际 S3 `ObjectKey` 和引用，S3/MinIO 只保存原始字节。聊天请求只传递 `fileIds`；执行期由文件服务读取内容给模型，消息与数据库中都不再存在旧附件对象或文件字节。

```text
POST /files -> PostgreSQL FileAssets(Pending) -> S3/MinIO -> FileAssets(Ready)
POST /chat/stream { fileIds } -> read ready files -> model -> message and file references
```

`FileAssetService` 是上传、读取和模型函数的唯一入口，`S3FileObjectStore` 是对象存储适配器（实现与 `FileAssets:ObjectStorage` Options 校验位于 `Backend/src/OpenAgent.Framework/ObjectStorage/`，经 `AddS3FileObjectStorage` 注册；Engine.Host 的 `AddFileAssetObjectStorage` 门面保留启用开关与健康检查组装）。未配置对象存储时文件端点返回依赖不可用；不存在旧的 multipart 聊天降级路径。

文件类型不做准入限制：任意扩展名（含 `.py`/`.js` 等脚本与未知扩展名）均可上传入库。`OpenAgent.Contracts.Files.FileMediaTypeCatalog` 仅作为类型推断目录（扩展名 → 规范媒体类型，含等价别名）：缺省或通用媒体类型（octet-stream）按扩展名推断规范类型，目录外扩展名按 `application/octet-stream` 存储，调用方显式声明的具体类型原样保留，不做扩展名一致性校验。`download_file` 的无扩展名补全与对象内容下发的 `Content-Type` 推断也由同一目录派生（目录外扩展名下发 `application/octet-stream`）；内容下发端点统一附加 `X-Content-Type-Options: nosniff`。read_file 的文本判定（`text/*` 及以文本存储的结构化类型）同样由此派生，目录外扩展名按二进制处理，走元数据信封而非报错。目录当前可识别 html/htm/css、md、csv、json、xml、txt、svg、drawio、png/jpg/jpeg/jps/gif/webp、pdf、zip、pptx、xlsx；新增可识别类型只需追加一条记录。沙箱执行同样不按类型过滤产物：仅空文件或超出存储层限制（如大小）的输出会被跳过并在工具结果的 `skippedFiles` 中报告原因，不会导致整个执行失败。

LLM Profile 选择 `Multimodal` 时，聊天请求中的 `image/*` 资产会在执行期以内联图片内容发送给模型；默认每次最多 4 张、每张不超过 4 MiB，可通过 `FileAssets:MaxInlineImageCount` 和 `FileAssets:MaxInlineImageBytes` 调整。历史消息重放时仅最近 `FileAssets:InlineImageHistoryTurns`（默认 2）个用户轮次重新内联图片，更早轮次的图片只保留文件描述符，避免长会话每次请求重复携带全部历史图片 token；当轮用户消息不受该窗口限制。`Text` Profile、非图片文件、超限图片和对象读取失败均不会发送二进制，只保留 fileId manifest。当前未开放音频、视频等其他多模态输入。

内联降采样（`InlineImageOptimizer`）采用"先验证、后解码"的管线：按内容嗅探真实格式（声明媒体类型可被任意伪造，以内探结果为准且必须与声明一致）、读取头信息获取真实尺寸，随后校验单帧像素数（`InlineImageMaxPixels`，默认 2^26）与解码内存预算（`InlineImageMaxDecodedBytes` = 宽×高×4 字节估算，默认 256 MiB），全部通过后才解码并等比缩放到 `InlineImageMaxLongEdge`。解码基于 SkiaSharp 且只取首帧：多帧图（动画 WebP/APNG）的解码内存与单帧图相同，帧数炸弹天然受限，需降采样的动画图输出为静态首帧（视觉模型只消费首帧）；尺寸已达标的小图按原字节内联（动画保持原样）。任一环节不通过（格式不符、数据畸形、超限）会以 `InlineImageRejectedException` 明确拒绝并记录告警日志（含 fileId 与具体原因），该图不再内联、模型仍可通过工具读取原文件——不会回退为把原始字节继续发给模型，防止小体积头部声明超大尺寸的解压炸弹。上述限制只作用于图片内联处理，普通文件上传与存储不受影响。

OpenCode 和 Pi 共用附件提示。文件描述符保留文件标识、类型、大小和内联状态，分享链接的使用规则由 `create_file_transfer_url` 工具说明提供。启用文件交换时，工作区清单列出本轮原件的 `fileId` 和相对路径，以及已恢复成品的路径。没有原件、已恢复成品和已启用的原生工具时，省略工作区提示。启用原生工具后，即使没有附件也会提示 `outputs/` 的自动保存规则。

模型通过 `write_file` 创建文本或由运行时自动保存成品后，平台登记 `FileAsset`，文件不会自动出现在 assistant 消息中。模型调用 `publish_files` 并传入一个或多个 `fileId` 后，选中的资产才会关联到当前 assistant 消息；这允许模型保留中间产物、批量发布 Markdown 与图片。消息只要带有文件引用，续接会话时都会把对应文件重新注入原消息的模型上下文（user、assistant 均适用）；模型还可以调用 `list_files` 发现当前会话引用的文件，再按需 `read_file` 或 `publish_files`。是否向用户交付仍由消息级发布引用决定。首条消息也必须沿用前端创建的 conversationId，确保上传文件引用和本次模型请求使用同一会话范围。前端可使用消息中的 `fileId` 调用认证下载端点；模型不应直接输出未经授权的 MinIO URL。

启用文件资产后，模型还可以调用 `download_file`。该函数只接收公开的 HTTP(S) 地址，下载结果写入当前租户、用户和会话范围，并建立会话引用；工具返回 `fileId`、文件名、MIME 和长度。下载器会限制响应大小、超时和重定向次数，并拒绝回环、链路本地、私有网段及多播地址。

本地依赖由仓库根目录 `deploy/infrastructure/docker-compose.yml` 提供 PostgreSQL、MinIO 与 bucket 初始化。开发环境中使用 `ConnectionStrings:OpenAgentDatabase` 和 `FileAssets:ObjectStorage` 配置。

| 端点 | 用途 |
|---|---|
| `POST /api/v1/agent/files` | 用 `multipart/form-data` 上传单个文件，返回 `fileId` |
| `GET /api/v1/agent/files/{fileId}` | 读取资产元数据 |
| `GET /api/v1/agent/files/{fileId}/content` | 认证预览内容 |
| `GET /api/v1/agent/files/{fileId}/download` | 认证下载 |
| `GET /api/v1/agent/files/catalog/{fileId}/content` | 本人文件下载，无需会话引用；`preview=true` 最多返回前 512 KiB |
| `GET /api/v1/agent/files/object?path=...` | 按当前租户分区内的对象键读取内容 |
| `POST /api/v1/agent/files/{fileId}/share` | 创建分享链接（认证，body 指定 `mode`/`expiresInSeconds`） |
| `GET /api/v1/agent/files/shares` | 查询当前用户在该租户下仍有效的分享链接（认证，按创建时间倒序；已过期/已用尽/已撤销的不返回） |
| `DELETE /api/v1/agent/files/shares/{shareId}` | 撤销一条分享链接（认证，软删除）；标记失效后令牌立即 404，不存在/已失效/非本人统一 404 |
| `GET /api/v1/share/{token}` | 匿名分享下载；令牌即凭证，过期或超次数统一 404 |

通过 Router 访问时，创建、查询和撤销分享均要求登录。下载分享的 GET 路由仅向 Engine 传递分享令牌和跟踪上下文，Engine 负责核销。普通附件预览和下载需要传入关联的 `conversationId` 查询参数。

权限校验通过 `FileAssetScope` 的 TenantId/OwnerUserId 边界在 `FileAssetService` 内强制执行（缺失时抛 `TenantDataIsolationException`）。

会话、个人文件夹和分享下载从存储按块写入 HTTP 响应，受 `FileAssets:MaxFileSizeBytes` 和登记的文件长度双重限制。按对象键读取时没有登记长度，使用配置上限。首次写出前失败仍返回统一错误响应，写出后失败会中断传输。客户端断开时取消后续读取。

下载响应携带 `Cache-Control: private, no-store`，避免缓存复用绕过核销。分享链接在读取对象前原子核销。单次链接即使遇到读取失败、超限或客户端取消也不能再次使用。若需重试，请重新创建链接。

## OpenCode 文件收发

[输入准备、自动归档与冷启动](opencode-runtime.md#文件输入交付与冷启动)由运行时处理。文件工具按轮次授权，资产访问仍校验租户、用户和会话引用。工作区副本与原资产独立，原生 shell 的权限取决于进程身份。

OpenCode 和 Pi 在向模型提供工具前，按本轮授权和宿主原生工具配置筛选。启用文件资产且有会话 ID 时，默认提供 `list_files`、`read_file`、`write_file`、`download_file`、`create_file_transfer_url`、`publish_files`，仍受权限限制。文件交换关闭时仅按文件 ID 发布。

| 启用文件交换后的操作 | 行为 |
|---|---|
| 读取原件 | 本轮附件自动进入工作区。原生工具白名单非空时提供 `import_file(fileId)`，按需恢复本会话有权访问的原件。平台 `read_file` 仍可按文件 ID 或对象键读取。 |
| 写入成品 | 宿主明确放行原生 `write` 且本轮提供 `publish_files` 时，隐藏 `write_file`。模型直接用目标文件名写入 `outputs/`。仅放行受限写入规则时保留平台写入。 |
| 保存和交付 | `publish_files(paths)` 保存并附上成品，返回文件 ID。`publish_files(fileIds)` 附上已有资产。只需保存时，让运行时在正常轮末自动归档，后续通过 `list_files` 获取 ID。 |

旧指令中的 `export_file` 已移除。需要交付时改用 `publish_files(paths)`。只归档的工作区文件无法在本轮提前取得新文件 ID。文件名取自成品路径，同一路径和内容重复保存时复用已有资产，内容变化时创建新资产。

验收时分别检查上传、会话引用与消息保存。拒绝越界路径、链接、设备与管道，验证并发修改、超限和取消时的快照一致性。跨进程重试可能留下未发布资产。消息保存失败不得发送成功 `done` 或确认原生会话可续接。取消时先停止接收操作，再排空传输，未排空的环境不得回池。

端到端验证用真实 OpenCode 与独立 S3 存储，上传 `销售表.xlsx`，生成分析表和 PNG，发布后清空测试工作区并核对下载哈希、附件恢复与续聊。记录操作系统、解析库和字体。回退时按[部署指南](../operations/deployment.md#启用-opencode-文件交换)关闭交换入口并排空在途操作，保留资产、消息引用和下载能力。

## HTML 附件在线预览

前端聊天界面对 `text/html` 附件提供在线预览：预览弹窗中不再展示源码文本，而是直接渲染为 HTML 页面。实现路径与图片预览一致——前端经认证 `GET /files/{fileId}/content` 拉取字节后转为 blob URL 交给渲染层（浏览器 iframe 无法携带 `Authorization` 头，不能直接引用端点地址），内容按需懒加载，不随会话预取。

HTML 在 `sandbox="allow-scripts"`（不含 `allow-same-origin`）的 iframe 中渲染：页面脚本可运行以满足图表类报告，但运行于 opaque origin，无法访问应用 DOM、localStorage/sessionStorage（会话令牌所在）或 Cookie，也没有弹窗、表单与顶层导航能力。平台不提供“新窗口打开”式预览：顶层 blob 页面会继承应用源，脚本即可读取会话令牌。相对路径子资源（如 `./chart.png`）在 blob 基址下无法解析会静默失败，因此预览面向自包含 HTML（如 `mcp-data-report` 产出的 `report.html`）；引用外部资源的文件下载后查看。

## 文件分享链接（MCP 传输 / 用户分享）

分享链接由平台自身的文件分享服务签发与核销（`FileShareService` + `openagent.file_share_links` 表），对外只暴露
`/api/v1/share/{token}` 这个不透明地址，不再生成 S3 预签名 URL，因此不会泄露对象存储 endpoint、bucket、
对象键布局或 Access Key。数据库只保存令牌的 SHA-256 哈希，与第三方 API Key 的存储约定一致；下载计数通过
条件 `UPDATE` 原子核销，多实例部署下“单次下载”仍然严格。

链接策略有两层：**消费方默认**（`audience`，未显式指定 `mode` 时生效）与**显式模式**（`mode`）。

消费方默认策略（`audience`）：

| 消费方 | 默认有效期 | 默认下载限制 |
|---|---|---|
| `mcp`（交给第三方 MCP 工具拉取） | 2 小时 | 最多 2 次 |
| `user`（交给最终用户；默认值） | 3 天 | 不限次数 |

显式模式（`mode`，指定后覆盖 audience 默认）：

| 模式 | 有效期默认值 | 下载限制 |
|---|---|---|
| `temporary` | 15 分钟 | 有效期内不限次数 |
| `singleUse` | 24 小时 | 仅 1 次，下载后立即失效 |
| `longTerm` | 30 天 | 有效期内不限次数 |

按 audience 默认生成的分享在查询列表中显示为 `Custom` 模式，实际有效期/次数以
`ExpiresAt`/`MaxDownloads` 为准。REST 创建端点（`POST /files/{fileId}/share`，body 也可带
`audience`）不指定任何参数时按 `user` 默认策略生成。

`expiresInSeconds` 可覆盖模式或消费方的默认时长，实现自定义失效日期；必须为正数，上限受
`FileAssets:Share:MaxLifetimeSeconds` 约束，而该配置本身有 **365 天硬上限**
（`FileShareOptions.MaxLifetimeLimitSeconds`，配置超过会在启动校验时失败），因此不存在永久有效的分享。
各默认时长通过 `FileAssets:Share` 配置：`TemporaryLifetimeSeconds`、`SingleUseLifetimeSeconds`、
`LongTermLifetimeSeconds`、`UserAudienceLifetimeSeconds`、`McpAudienceLifetimeSeconds`、
`McpAudienceMaxDownloads`；绝对地址基地址配置 `FileAssets:Share:PublicBaseUrl`（未配置时 REST
创建按请求 origin 拼接，模型工具返回相对路径——部署时应配置该值，例如环境变量
`OPENAGENT_SHARE_PUBLIC_BASE_URL`，保证返回的 URL 始终是可直达的绝对地址）。

模型侧由大模型调用内部工具 `create_file_transfer_url` 生成（保持原工具名），可选参数 `audience`、`mode` 与
`expiresInSeconds`。链接的查询与撤销不再暴露为模型工具（模型无从得知 `shareId`，曾导致误传空参数），
仅保留 REST 侧由前端调用：`POST /api/v1/agent/files/{fileId}/share`（body 同样支持
`audience`）创建、`GET /api/v1/agent/files/shares` 查询、`DELETE /api/v1/agent/files/shares/{shareId}` 撤销。
`create_file_transfer_url` 的工具描述会提示模型：链接创建后无法由模型撤销，应优先选择较短有效期，
并向用户说明有效期与下载次数限制。两个场景不变：

- **MCP 跨系统传输**：大模型判断某个第三方 MCP 工具需要文件 URL 时调用（传 `audience="mcp"`，默认 2 小时/2 次下载），并把返回的 URL 作为参数传给该 MCP 工具。
- **用户下载/分享链接**：用户需要直接下载链接时调用，把 URL 作为分享链接交给用户；必须同时告知有效期（`expiresAt`）与下载限制（`singleUse` 链接下载一次后失效），不得表述为永久链接。

创建响应与列表项都带 `shareId`（令牌哈希），用户可通过
`GET /api/v1/agent/files/shares` 查询自己仍有效的分享（已过期、已用尽或已撤销的不返回），
并用 `DELETE /api/v1/agent/files/shares/{shareId}` 撤销；撤销为软删除（把失效时间改写为当前时刻），
令牌立即 404、记录保留作审计。明文令牌只在创建响应的 `url` 中出现一次，列表不返回 URL。

响应示例：

```json
{
  "shareId": "267ed5e832a60f49d48508f763de6c546b09c51f4c3be9993b4f0cafe5600de5",
  "fileId": "c745f86af1e44857ac63d463f0bc0495",
  "url": "https://engine.example.com/api/v1/share/0d9a2b7c4e5f6a8b9c0d1e2f3a4b5c6d",
  "mode": "Temporary",
  "expiresAt": "2026-08-26T12:00:00Z",
  "maxDownloads": null
}
```

`fileId` 是 OpenAgent 的业务资产 ID；`url` 指向本平台分享端点，不包含 `objectKey` 或任何 S3 定位信息；
接收方无需对象存储凭据。普通上传、查询、预览、认证下载和聊天流程不生成分享链接。

> 兼容说明：对象存储层的 `CreateReadUrlAsync`（S3 预签名）仍作为底层能力保留，但所有对外链路
> （模型工具与 REST 分享）不再使用预签名 URL；`PublicServiceUrl` 配置与
> `OPENAGENT_S3_PUBLIC_SERVICE_URL` 环境变量已移除，S3 只需配置内部服务地址
> `ServiceUrl`，无需公网域名。

## 图片处理依赖（SkiaSharp，MIT）

内联图片处理依赖 `SkiaSharp`（MIT 许可，无条件商用免费、无注册或构建期许可校验），
版本统一在 `Backend/Directory.Packages.props` 管理。Skia 与 Chrome 同源、由 Google
持续模糊测试，NuGet 安全记录干净（唯一一条历史公告为 2023 年 libwebp CVE-2023-4863，
早已修复）。

部署注意：SkiaSharp 含原生库 `libSkiaSharp`（Windows 随主包分发；Linux 通过显式引用的
`SkiaSharp.NativeAssets.Linux` 提供 glibc 资产，匹配 Engine.Host 的 `aspnet:10.0` 镜像，
当前基于 Ubuntu 24.04）。`libSkiaSharp.so` 依赖系统 `libfontconfig1`，
Engine.Host Dockerfile 的构建与运行阶段已安装；若更换基础镜像或使用 Alpine（musl），
需改用 `SkiaSharp.NativeAssets.Linux.NoDependencies` 变体。

Engine.Host Dockerfile 按 BuildKit 的 `TARGETARCH` 选择 RID（amd64 → `linux-x64`，
arm64 → `linux-arm64`）还原并发布。不带 RID 的 `dotnet publish` 会把 SkiaSharp 全平台
原生库与 Windows PDB（约 490MB）一并复制进输出；按 RID 发布后 publish 层从约 512MB
降到约 36MB。
