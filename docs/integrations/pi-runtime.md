# Pi ACP 运行时

OpenCode 是默认运行时。通过 Engine Dockerfile 的 `runtime-with-pi` 构建目标可获得带 `@openma/pi-acp@0.1.8` 和 Pi 1.6.0 的试点镜像。设置 `Pi:Enabled=true` 和 `Pi:AllowedTenants` 后，允许名单中的租户可选择 Pi。独立部署可指定 `Pi:Executable` 为适配器的绝对路径，使用 Node.js 22.19 或更高版本。Engine 校验适配器版本和 HTTP MCP 能力后执行本轮。

用户在 Chat 顶栏选择 Pi 后发起新轮次。切换沿用平台会话 ID、已提交历史、Agent 配置与文件引用。Pi 每轮新建 ACP 会话并读取平台历史，以文本和图像上下文开始本轮。工具结果作为历史提供，历史工具调用无需再执行。实际运行时名称由 SSE 告知 Chat。

每轮使用私有工作区与进程配置，模型连接沿用用户在平台选择的模型。Pi 通过 `APPEND_SYSTEM.md` 加载 Agent 指令。宿主从原生系统提示词中移除 Pi 开发文档索引；没有平台工具和外部 MCP 时，也移除空的 MCP 服务提示。平台工具通过本轮工具桥授权，外部 MCP 使用受支持的 HTTP 传输。Pi 连接并发现 MCP 工具。有平台工具或外部 MCP 时，模型可用 `tool_search` 按需加载。`read_skill_file` 的描述提供已授权的 Skill，模型可用它读取 `SKILL.md` 和包内资料。宿主通过 `Pi:AllowedNativeTools` 选择模型可使用的原生工具，初始列表为空。Pi 仓库的工作区约束属于应用层措施，原生 shell 工具的主机权限取决于运行进程的身份与环境。

Pi 的私有 `models.json` 使用 `$OPENAGENT_PI_MODEL_KEY` 引用子进程环境变量。Anthropic Messages 配置可以沿用 OpenCode 的模型地址。Pi 客户端自行追加 `/v1/messages`，所以生成配置时会去掉地址末尾的 `/v1`，保留网关路径前缀。持久化的模型地址不变。

已用真实适配器和回环模型校验建会、关闭、指令、平台历史重放、HTTP MCP 工具桥、图片输入、流式响应和取消。在同一个 Engine 会话从 OpenCode 切换到 Pi 时，历史和 Agent 得到保留，历史工具调用不重复执行。本地经 Router 和 Engine 使用 GLM-5.3-Flash 验证了 OpenAI Chat Completions 和 Anthropic Messages 两种接口，Pi 与 OpenCode 均完成普通和流式续聊，并回读了会话记录。上线验收仍需覆盖目标环境中的文件交付、压缩后续聊及审计归集。回滚时关闭 `Pi:Enabled` 并重启 Engine。
