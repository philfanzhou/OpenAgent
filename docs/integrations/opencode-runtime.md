# OpenCode ACP 聊天运行时

本分支将聊天默认执行入口切换为 OpenCode，依赖独立的 [ACP SDK](acp-dotnet-sdk/README.md)。用户明确选择 OpenCode；镜像版本由 `Backend/opencode.version` 固定，本机其他版本必须独立验收。实现状态与 PR 顺序只维护在 [任务清单](../planning/TODO.md)，验证事实见实现 PR（#234、#243）。

升级时检查租户已有的运行时 ID。`openagent-opencode` 与 `openagent-pi` 由平台保留，内置项优先，旧同名配置仍保留在存储中。管理端列举时会记录冲突告警。如需沿用自定义 OpenCode 超时，请在运行时管理中使用新的 ID 重建配置，并切换相应引用。Pi 是否可用由租户部署配置决定。

## 架构与目录

```text
Backend/src/
  OpenAgent.Contracts/Runtime/IAgentRuntimeDriver.cs  平台输入、事件和工具回调契约
  OpenAgent.Application/Execution/
    RuntimeAgentExecutor.cs        端点稳定入口；身份/配置/文件/持久化协调
    RuntimePreparation.cs          能力、MCP、Skill、历史准备
    RuntimePreparationScope.cs     部分结果和资源生命周期
  OpenAgent.Runtime/               平台适配类库，IsPackable=false；根目录为 harness 无关组件
    RuntimeServiceExtensions.cs    AddOpenCodeRuntime 组合入口
    AcpEventMapper.cs              协议更新到既有平台事件；工具名前缀由构造参数指定
    RuntimeToolBridge.cs           MCP 桥：主站端口挂载（MapRuntimeToolBridge）+ 每轮 bearer 注册；无宿主挂载或主站绑定不可达时回退自建 loopback 端点
    AcpSessionMcp.cs               外部 MCP server 定义到 ACP session/new 条目
    OpenCode/                      OpenCode 专属 adapter；未来其他 ACP harness 平行建目录
      OpenCodeRuntime.cs           并发配额、ACP 创建/续接、提交确认、取消和回收
      OpenCodeProcess.cs           可执行文件解析、模型格式、受控环境及 OpenCode 配置
      OpenCodeProcessKeeper.cs     空闲进程保活池：复用、空闲清扫与会话数上限
      OpenCodeSkills.cs            Skill 无链接复制到 .opencode/skills
      OpenCodeWorkspace.cs         专属目录权限及链接检查
      OpenCodeOptions.cs           可信宿主配置
  OpenAgent.Runtime.Acp/           单 NuGet SDK，完全独立于平台
Backend/tests/
  OpenAgent.Runtime.Tests/         驱动、桥、环境与真实 OpenCode 测试
  OpenAgent.Application.Tests/Execution/AcpExecutionTests.cs
  OpenAgent.Engine.Tests/Hosting/OpenCodeSseTests.cs
```

Runtime 只引用 Contracts、Runtime.Acp 和官方 MCP SDK；Application 只引用平台契约，不接触 ACP 类型。Engine.Host 负责组合。没有增加第二个 SDK NuGet 包，也没有把平台类型移进 SDK。Runtime 根目录只保留对任何 ACP harness 通用的组件（事件映射、工具桥、MCP 透传映射、组合入口）；OpenCode 专属的可执行文件解析、启动配置、Skill 物化与驱动实现收敛在 `OpenCode/` 子目录（命名空间 `OpenAgent.Runtime.OpenCode`）。后续接入其他 ACP harness 时平行新增目录，不改动根目录中性组件。

## 一轮执行

平台将同一份 Agent 指令交给所选运行时。OpenCode 保留原生系统提示词，通过受控的 `instructions` 文件加载 Agent 指令。

1. HTTP 身份与入口治理不变。平台解析并授权 Agent/模型，建立 Tenant/User/Conversation/Trace 身份，再进入 Host 有界准入；获准后校验附件、获取既有会话锁与版本（见 N03）。
2. 平台把历史、平台自有工具、外部 MCP server 定义和 Skill 包准备成 RuntimeInvocation。历史加载、工具发现与各 feature 工厂互不依赖，并行执行后按注册顺序合并（EF 仓储均按调用创建独立 DbContext，天然并发安全）；工厂失败时已启动的任务进入统一释放路径。平台工具函数带本轮闭包；每次回调校验 Tool/Function 的 invoke 权限，沿用工具超时、独占/只读并发和结果字符预算。外部 MCP server 不再经平台代理连接（见"MCP 透传"），其凭据与限流由 harness 持有。MCP server 定义与 Runtime profile 的读取在单例仓储内有 30 秒 TTL 进程内缓存（含负结果），写入/删除即时失效，跨进程仍有最多 30 秒陈旧窗口。
3. 驱动按复用键（会话归属 + 启动身份哈希）获取保活进程，未命中或已过期时才启动新的 `opencode acp` 进程并执行 initialize。进程拥有独立的主目录（HOME/XDG 状态目录与进程工作目录），跨轮次保活时保持 harness 缓存为热；ACP 会话 cwd 固定为该进程拥有的 `workspace` 子目录，同归属追问复用目录缓存。每轮将窗口内附件更新到该工作区 `uploads/`，供原生 read/bash 使用；目标目录和已有目标文件均拒绝符号链接，附件随进程工作区回收。平台自有工具经宿主共享 MCP 桥暴露：桥是宿主单例，Engine.Host 经 `MapRuntimeToolBridge` 把桥路由挂到主站已有端口（自闸门在用户上下文/准入中间件之前短路桥流量），没有独立监听站点；库/测试等无宿主挂载、或主站无可 loopback 直连的 http 绑定时，回退为自建 loopback 端点。每轮向共享桥注册本轮工具集并持有独立 256 bit 随机 bearer，身份不取自模型参数，整轮取消或租约释放后拒绝新请求。启用的 Skill 包在进程创建时复制到其工作区 `.opencode/skills/<name>`，拒绝包根目录及包内符号链接/reparse point；通过显式 `skills.paths` 交由 OpenCode 原生 skill 工具发现。
4. 复用进程直接跳过启动与 initialize。平台历史检查点（存储版本 + 有效压缩代次）、工具 schema 与已提交的 harness 状态一致且对端支持 resume/close 时，执行 `session/resume` 续接同一原生 session，只发送本轮新增输入；否则执行 `session/new` 并传入完整平台历史。两条路径都携带本轮新 bearer 的 MCP 定义，cwd 为固定工作区，随后按需选模并 `session/prompt`。OpenCode 直接调用选定的模型，平台工具经 MCP 桥调用，外部 MCP 工具由 OpenCode 原生连接调用。平台不设置 OpenCode 的 `agent.steps`，Agent 不再有最大轮次上限；运行时长由整轮时限（`TurnTimeoutSeconds`）约束。
5. 消费 session/update，合并工具增量、保留调用 ID、去除桥的显示名前缀，将正文、reasoning、工具结果和计划映射到 AgentStreamEvent。相同工具参数更新不重复发送；参数确有变化时沿同一个 ID 更新。`session_info_update` 携带的会话标题映射为 `TitleUpdated`，由平台在轮次提交时写入会话（见[会话标题](../modules/conversation.md#会话标题)）。
6. ACP prompt 结束后关闭当前 ACP 句柄并排空其更新队列。驱动先吊销本轮工具 bearer，再将 usage 交给执行器观察，随后调用平台 `CommitAsync`；平台持有会话锁完成消息与状态保存，返回新检查点，驱动才将原生 session 标为可续接并归还进程。执行器完成幂等确认后发送 usage/done。平台提交失败、取消或中断时，进程不再复用，失败路径仍保存部分正文、reasoning 与工具记录。平台提交成功后，如果本地检查点因磁盘或权限错误写入失败，驱动记录告警（EventId 4508）并丢弃该原生会话。本轮仍正常结束，下轮用平台历史重建会话，无需重新发送请求。
7. 取消发送 session/cancel 并等待原 prompt 结果；SDK 对不确认的进程执行有界回收。轮次结束后关闭本轮 ACP 会话、吊销本轮桥注册（共享端点保留给后续轮次）、释放本轮工具资源，保留平台会话数据。完整成功轮次的进程和工作区一起归还保活池；失败、取消、空闲到期、会话数或总量超限时，由 `OpenCodeProcessKeeper` 统一销毁进程：从未提交过的主目录整个回收，已提交的只保留原生数据库（`.state/data`）与工作区。

OpenCode 的原生工具默认 `* = deny`，仅允许 `openagent_*` 平台桥工具；按 Agent 配置透传的外部 MCP server 按归一后的名称追加对应 `server_*` 放行，启用 Skill 时仅按本轮授权名称放行原生 `skill`，其余技能名称保持拒绝。宿主可通过 `OpenCode:AllowedNativeTools` 显式放行原生工具（如 `read`/`edit`/`write`，可带参数模式如 `bash[npm *]`），默认空保持全拒绝；放行即把对应主机读写/执行面直接交给 harness 进程（应用层授权，非 OS 沙箱），由宿主知情选择，白名单参与进程复用身份，改动后不复用旧权限进程。条目禁止花括号（OpenCode 在 JSON 解析前展开 `{file:...}`/`{env:...}` 宏），启动校验拒绝。底层及生产基础配置的 `AllowedNativeTools` 仍为空；开发配置保留原有显式授权 `read/edit/write/bash`，代码执行走 OpenCode 自身。生产需要代码执行时，必须在干净服务身份/受控执行环境中显式配置同样的所需权限，不能依赖 Runner 兜底。Client 不启用文件/终端回调，ACP 权限请求默认拒绝。桥路由挂载在主站端口上时，仅接受 loopback 远端（其余一律 404，不暴露路由存在性）与命中本轮注册的 bearer（未命中 401），公共认证与准入管线不感知桥流量。独立 Runner 沙箱已移除：平台不再提供 execute_code/workspace 文件工具/run_skill_script，代码执行完全依赖宿主放行的 OpenCode 原生工具。文件资产策略继续约束平台侧工具。这是应用层授权和进程环境隔离，**不是操作系统沙箱**；本轮不宣称解决恶意 harness 的主机访问问题，也不实现人工审批。

## MCP 透传

- 对当前 Agent 可用的外部 MCP server（租户注册表里通用或专属的条目；旧记录有绑定时沿用旧绑定，无绑定时通用，另有内联 `Servers` 存量兼容，见[资源归属](../modules/capabilities.md#资源归属mcp--skill)）经租户过滤与逐 server 授权后，直接作为 ACP `session/new` 的 mcpServers 条目交给 OpenCode 原生连接。
- OpenCode 用服务器名拼工具名（`{server}_{tool}`）。`AcpSessionMcp` 归一名称并为同名服务器分配唯一后缀，ACP 注册与 `permission` 通配使用相同的名称和大小写。存量名称的处理见 [MCP 名称规则](mcp-server.md#名称规则)。
- 聊天执行不再建立平台侧外部 MCP 客户端：McpClientPool、McpToolFactory、read_mcp_resource 与延迟加载（search_tools/DeferredToolInjector）已删除；平台桥只承载平台自有工具（文件、能力、`read_skill_file`）。OpenCode 自行读取 MCP 工具目录。设置页的短生命周期连接诊断仅握手和读取目录，不参与聊天（见 [MCP Server 集成](mcp-server.md#设置页连接测试)）。
- 安全取舍必须知情：透传后外部 server 的凭据（可选 Bearer 或 X-API-Key）由 harness 进程直接持有，逐调用授权、超时与预算不再经过平台；harness 与 server 之间的网络路径也不再受平台管控。

## Skill 物化

- 启用的 Skill 包物化到进程级内容缓存目录（键 = 租户 + 对象键 + 包 SHA-256，首次仍逐文件下载并校验完整性，staging 原子提交；未登记哈希的记录退回一次性目录随轮释放），进程首次创建时再复制到其工作区 `.opencode/skills/<name>`，复制与无包哈希时的内容指纹计算均拒绝包根及包内链接并响应取消，后续复用独立副本，不延长平台缓存租约；追问轮次命中缓存即零下载，新包发布自然失效旧键。缓存根目录按进程隔离（含进程 ID）；轮次以租约持有包引用，淘汰只回收零引用条目，活跃包不会被删除。OpenCode 原生 skill 工具按需加载 SKILL.md，平台不再把 skill 文本注入提示词。
- Skill 包内文件的受限读取（`read_skill_file`）作为平台桥工具提供，限制在物化包目录内；包内脚本不再有平台执行路径，Skill 物化进工作区后可由宿主放行的 OpenCode 原生工具（如 `bash`）直接运行。

## 独立 Runtime 设置

Runtime 在独立设置页保存 ID、名称、Provider 和单轮时限，存入 PostgreSQL 的租户隔离表；它不属于 Agent 配置，也不包含模型、Skill 或 MCP 绑定。聊天顶部选择已保存项，通过 `context.runtimeId` 传入；服务器校验当前租户所有权和 Provider。实际时限受宿主上限约束。OpenCode 可选，Claude Code/Codex CLI/Gemini CLI 在前端禁用并由服务器拒绝。原有模型和能力设置及绑定保持原行为。

## 模型与历史

- 聊天顶部独立选择已保存的 LLM 连接并通过 `llmProfileId` 传入；Agent 编辑器不再提供 OpenCode 或内嵌模型配置，也不再显示“使用 Agent 模型”选项。后端暂保留旧 API 的 `AgentConfig.OpenCode.Model` 回退与密钥保护，以兼容已有配置；新前端要求选择独立 LLM 连接。
- 原生 OpenCode 进程完成 ACP `initialize` 后发送 `runtime` SSE 事件，携带驱动 Provider、保存的 Runtime ID/名称及对端报告的 Agent 名称/版本。平台将身份写入 assistant 消息 metadata.extensions，成功、失败/取消均保留已观察到的身份。前端回复下方显示“实际运行时”，刷新从持久化记录恢复；握手失败或旧消息不伪造运行时标识。
- 只将本轮授权后的 Endpoint、ModelId、ApiFormat、Temperature、ContextTokens 交给 OpenCode。ApiKey 用独立子进程环境变量传入，配置中只放 `{env:OPENAGENT_MODEL_API_KEY}`，不拼接到命令、提示词或日志。
- OpenCode 会在 JSON 解析前展开配置宏。驱动在序列化时转义租户文本中的花括号，只还原随机占位的密钥引用，避免 `{file:...}`/`{env:...}` 指令变成宿主文件读取或环境变量展开；有真实进程回归测试。
- 子进程只继承 PATH/PATHEXT/COMSPEC/SystemRoot/WINDIR 白名单，不透传服务数据库口令或云凭据环境变量；用户配置的非注入保证仍依赖干净服务身份（见下文）。PATHEXT 缺失会让按名解析（`python` → `python.exe`）表现为"命令不存在"，Windows 上另会从子 PATH 剔除商店别名目录（`%LOCALAPPDATA%\Microsoft\WindowsApps`——AppModel 激活的存根在受控环境下挂死，且掩盖 PATH 中靠后的真实安装）。启动命令由宿主配置，聊天请求不能替换。宿主显式设置时额外透传 Node TLS 覆盖 `NODE_TLS_REJECT_UNAUTHORIZED`（跳过证书校验）与 `NODE_EXTRA_CA_CERTS`（追加自签名 CA），用于自签名证书的模型端点；未设置不进入子进程环境。
- ApiFormat 映射为 OpenAI Chat Completions、OpenAI Responses、Anthropic 对应的 AI SDK Provider；Chat Completions 由确定性本地模型 + 真实 OpenCode 覆盖；Anthropic Messages 已通过智谱兼容端点真实模型调用，含 Skill/MCP 与 HTTP/SSE。OpenAI Responses 仍待真实服务商互操作验收；不据此宣称官方 Anthropic Claude 模型已验证。
- ContextTokens 未配置时用 128000 作为驱动配置回退值；输出上限为上下文的四分之一且不超过 16384。实际模型限制应在平台模型 profile 中配置，不把回退值当作服务商能力。
- 生成的模型定义按 Profile 的 Modality 写入 `modalities.input`（Multimodal 为 `text`+`image`，Text 为 `text`），输出恒为 `text`，与 Pi 的 models.json 一致。OpenCode 只把模型声明过的输入模态发给模型：不声明时 1.x 把自定义 provider 模型视为纯文本，会把内联图片块替换成 "does not support image input" 提示文字，平台侧的多模态开关因此失效；2.4.3 的默认能力已含图片，但声明仍需保留以兼容 1.x。 升级后沿用原有会话检查点和共享数据库路径。修改模型连接的 Modality 后，运行时会重启进程并从原有数据库续接会话。
- 默认每轮使用该会话独占的 ACP 连接和独立的工具 bearer；原生 session 通过 `session/resume` 跨轮延续。OpenCode 进程与固定工作区按"会话归属 + 启动身份 + Skill 内容"（租户/用户/会话/Agent、可执行文件、模型端点/密钥/参数、指令、Runtime ID、完整外部 MCP 定义、原生工具策略与 Skill 内容哈希）在 `KeepAliveSeconds` 窗口内保活复用，追问轮次免付进程冷启动，且不跨会话归属共享进程。新建 session 时旧消息按 role/content 序列化为嵌入 JSON 资源，并附窗口内图片；续接时只传当前 query 及当前附件，历史由 harness 保留。平台会话主键与持久化事实源不变；已提交 session 的原生数据库、固定工作区与检查点保存在 `SessionStateRoot`，进程重建后可通过 `session/resume` 恢复；不依赖 `session/load` 重放。缺少有效状态、不支持 resume/close 或恢复被拒绝时使用平台历史重建，并输出脱敏降级日志。历史中的工具结果是上下文数据，不会自动重放执行。
- ACP 的 `usage_update` 提供当前上下文占用和窗口上限。终态事件、SSE `done.contextWindow` 和消息 `metadata.contextWindow` 保留最近一次有效的 `used`、`size` 及 `source=acp.usage_update`。未提供计费明细时 `usage` 保持空值。

## 配置与启动

免 Docker 的本机启动、前端配置与数据生命周期见 [本机预览](../operations/local-preview.md)。

开发机可用 `npm install -g @opencode/cli@2.4.3` 安装与 Engine 镜像一致的版本，再验证 `opencode --version`。首个执行轮次按以下顺序解析可执行文件（`OpenCode:Executable`，默认 `opencode`）：配置为路径且存在时直接使用；否则依次探测 PATH 目录直接命中、各 PATH 目录与 npm 默认全局根（`%APPDATA%\npm`）下的 npm 安装布局（`node_modules/@opencode/cli/bin` 及对应平台包，兼容旧版 `opencode-ai` 布局）；Windows 上仍找不到时经 `cmd.exe` 转发 `.cmd/.bat` shim 兜底，全部未命中时报 `DependencyUnavailable` 并附带安装指引。Linux/macOS 的 npm 启动器可直接执行，PATH 命中即可。Engine 镜像内嵌的 Linux 原生二进制版本由仓库根的 `Backend/opencode.version` 锁定，`scripts/build-images.sh` 与 Release 工作流读取该文件并经 `OPENCODE_VERSION` 构建参数传入。镜像按架构直接安装 `@opencode/cli-linux-arm64` 或 `@opencode/cli-linux-x64-baseline`；OpenCode 本体自包含、运行无需 Node/npm，镜像另含 python3 与 node 22（npm 不随镜像分发），供宿主放行的原生工具（如 `bash`）与脚本在容器内执行——这扩大的是容器内可执行面，不改变应用层授权的性质。镜像 label 记录 `io.openagent.opencode-version`，Engine 与 Router 使用相同的平台版本标签。`latest` 仅保留给手动 `docker build` 的临时构建，构建脚本直接使用版本文件，临时验证可手工传入 `OPENCODE_VERSION` 构建参数；预览脚本仍支持其专用的临时覆盖变量。升级 OpenCode 时先修改版本文件，并以 `docker build --target runtime-tests` 通过真实进程回归后再发布。 `scripts/preview.sh up` 同样读取版本文件（允许 `OPENAGENT_OPENCODE_VERSION` 临时覆盖），先显式传入 `OPENCODE_VERSION` 构建，再以 `up --no-build` 启动，避免预览重新构建时回落到 latest。

```json
{
  "OpenCode": {
    "Executable": "opencode",
    "Arguments": ["acp"],
    "RequestTimeoutSeconds": 30,
    "TurnTimeoutSeconds": 1800,
    "MaxConcurrentTurns": 8,
    "MaxPromptCharacters": 2097152,
    "LogUsageUpdates": false,
    "SessionStateRoot": "/home/app/openagent-sessions",
    "KeepAliveSeconds": 300,
    "MaxKeptProcesses": 16,
    "SharedSessionsPerProcess": 1,
    "MaxSharedProcesses": 4,
    "MaxSessionsPerProcess": 64,
    "SessionStateRetentionDays": 14,
    "AllowedNativeTools": [],
    "CpuQuotaCores": 0,
    "MemoryLimitMegabytes": 0
  }
}
```

`WorkspaceRoot` 默认是系统临时目录下的 `openagent-acp`；镜像改用 `/var/lib/openagent/opencode`。必须为绝对路径，父目录由运维可信地提供，根目录由服务账户独占；Unix 创建模式为 0700，已有目录若开放组/其他用户访问则拒绝使用，需运维先收紧权限。Windows 需预置仅服务账户可访问的 ACL。根目录和各 owner/随机轮次/进程目录拒绝链接。启动时验证配置格式，首轮创建目录时验证文件系统。并发上限为每个 Host 的进程租约配额，不是已验证的生产容量。Host 有界准入先于准备资源；驱动物理执行门额外等待最多 RequestTimeoutSeconds 并响应调用者取消。驱动整轮时限从拿到物理执行空位后开始，包含初始化和推理；Host 执行时限更早，从准入成功起包含准备和持久化。RPC 时限限制初始化/配置等调用，prompt 由整轮时限控制。工具桥复用主站端口；主站仅绑定 https 或特定非通配地址、无法 loopback 直连时，自动回退为独立 loopback 监听。

`LogUsageUpdates` 打开后，每轮 `usage_update`（上下文占用 used/size）以 Information 级别写入日志（EventId 4500），用于追踪各轮 token 占用；不落对话报文，生产环境保持关闭。

每轮另有一行分段计时日志（EventId 4501，Information，默认开启，不含对话内容）：`process`（进程获取/启动+initialize，近 0 表示命中保活）、`sessionNew`（ACP session/new + 桥租约）、`prompt`（模型配置+发送）、`firstUpdate`（prompt→首个 session/update，衡量 ACP 链路活性）、`firstToken`（prompt→首个可见 token，包含 harness 准备与模型 TTFT）、`stream`（首 token→轮次完成）、`close`（会话关闭+清理+归还）。用于判别延迟归属；firstToken 同时包含 harness 内部准备，需结合模型请求发送时刻区分模型侧耗时。

默认独占模式下，进程与工作区空闲保留 300 秒，最多 16 个空闲会话；`KeepAliveSeconds=0` 可关闭。`MaxSessionsPerProcess`（默认 64）限制累计轮次；到期、失败、取消或超限回收进程；已提交的原生会话状态保留在 SessionStateRoot，失败/取消轮次的原生状态作废，每个会话最多保留一个空闲进程，池满时淘汰最久未使用者；会话配置变更会替换旧空闲项。原生会话主目录首次随机生成；恢复时重用检查点指向的原目录，只有命中同一归属和配置身份的独占租约才能继续使用，不跨租户/用户/会话/Agent 复用。Skill 使用平台验证过的包哈希参与身份；无哈希时计算本地文件内容哈希，避免给正常追问重复扫描包内容。300 秒窗口和 LRU 容量上限共同限制空闲进程驻留；忙进程上限仍由 `MaxConcurrentTurns` 控制，独占模式的进程数按两者之和估算（在跑 + 保活，默认 24 个）。工具桥仍按轮次注册、吊销独立 bearer，不保留上一轮的工具闭包。

**2.4.3 单会话对照。** Linux arm64 容器使用同一 ACP 驱动和本地确定性模型，容器峰值从 1.19.3 的 643 MiB 降到 464–473 MiB（约 27%），只统计 ACP 父进程的峰值 RSS 从 611 MiB 降到 117–120 MiB。容量预算应使用包括 2.x 服务子进程及文件页的容器口径，并在实际并发、模型和工具负载下复测。

**1.19.3 进程内存基线**（同一环境，2026-11-30，`dev@e822965e`）。一轮后空闲的进程 RSS 约 0.49–0.55 GB，几乎全是私有内存：JavaScriptCore/bmalloc 堆约 375 MB、匿名读写页约 14 MB、JIT 代码约 10 MB，只有约 85 MB 的可执行文件页在进程间共享；N 个进程合计约 `0.45 × N + 0.4 GB`，Engine 自身约 0.27 GB。单独拉起一个 `opencode acp` 进程：`initialize` 完成即约 370 MB，建会话后冲到 0.55–0.75 GB，空闲 40 秒回落到约 0.41 GB——这部分是上游应用自身的底座，21 轮追问内没有随轮次增长的趋势。`BUN_JSC_forceRAMSize`、`BUN_JSC_gcMaxHeapSize`、`BUN_GC_TIMER_INTERVAL`、`BUN_JSC_useConcurrentGC` 以及 `OPENCODE_DISABLE_CHANNEL_DB`、`OPENCODE_EXPERIMENTAL_DISABLE_FILEWATCHER`、`OPENCODE_DISABLE_EMBEDDED_WEB_UI`、`OPENCODE_FAST_BOOT`、`OPENCODE_DISABLE_PRUNE` 实测都没有影响（变化在 ±40 MB 的运行间波动内）；编译后的可执行文件不接受 Bun 命令行参数（`--smol`、`--jitless` 会让进程启动即退出）。这组对照中，关闭 DFG JIT 或关闭全部 JIT 的收益超出波动范围。见[环境变量文档](../operations/environment-variables.md)。

**后台依赖安装。** OpenCode 1.x 加载配置时，会对 XDG 配置目录、`OPENCODE_CONFIG_DIR` 和工作区里的 `.opencode` 目录各启动一次后台依赖安装（添加 `@opencode-ai/plugin`，供 JS/TS 配置文件 import），上游没有开关，1.19.6 仍然如此。安装会访问 npm registry 并解包数千个文件：保活开启时，进程在轮次结束后约 30 秒内持续占用 1.3–1.6 核，并在主目录留下 npm 缓存和 `node_modules`。平台只通过 `OPENCODE_CONFIG_CONTENT` 提供 JSON 配置，不加载 JS/TS 配置插件。`OpenCodeConfigDependencies` 在创建进程目录时向这三处预置满足上游跳过检查的空壳（空的 `node_modules` 目录加只登记依赖名的 `package-lock.json`），使安装成为空操作。空壳不含真实包，上游若确实需要该包会回到按需安装；已有目录只拒绝链接，不收紧权限位，升级前已提交的会话仍可追问。

隔离压测对比（WSL2，20 vCPU / 15.5 GB，2026-11-27，基线 `dev@9099f7f3`）：保活进程空闲 15 秒时的 CPU 1148% → 15.3%，进程回收后每会话落盘 244 MB → 7 MB，追问 4 并发吞吐 1.00 → 1.43 轮/秒，新会话 8 并发吞吐 0.73 → 1.08 轮/秒。

**会话状态落盘与回收。** 进程销毁时，已提交的主目录只保留原生数据库（`.state/data`）与工作区；`.state` 下的其余目录是进程运行期文件（Bun 的 JIT 映射、缓存、配置依赖桩、临时文件），下次启动时由进程重建。同一归属目录里因换键、检查点变化或恢复失败留下的旧主目录，在下一次获取该目录时删除。此前没有任何机制删除会话状态，`SessionStateRoot` 随会话数无限增长。现在 `OpenCodeSessionStateSweeper` 随宿主启动（延迟 20 秒后首轮，之后每 15 分钟）回收不再被任何进程使用的归属目录：异常退出留下的残留与已失效（无有效检查点）的目录在静默期后回收（持久根 5 分钟；工作区根取轮次超时与保活窗口的较大值再加 5 分钟），已提交的目录自最后一次成功提交起超过 `SessionStateRetentionDays`（默认 14 天，0 表示不按时间回收）后回收。回收器仅处理名称和布局符合运行时约定的归属目录。轮次执行和保活期间持有目录租约，共享存储上的 Engine 使用同一组根目录锁协调归属目录创建与删除。同一会话的进程启动和运行期文件清理共用独占会话锁，淘汰时仅清理仍归该进程所有的运行期文件。被回收的会话下一轮回放平台历史，功能不受影响。每轮回收输出一行日志（EventId 4504），回收失败为告警（4505）。同一评分卡下的对比：进程回收后每会话落盘 7 MB → 1 MB（精确值 6380 KB → 852 KB），延迟与吞吐在波动范围内持平；在 403 个真实会话目录上把一半的检查点时间回拨 15 天后重启，21 秒后恰好回收这 201 个，其余 202 个全部保留。

缺少可执行文件、启动失败或 ACP 异常会明确失败，没有第二条执行路径。外部错误正文不会原样进入 SSE/会话；日志记录异常类型。工作区清理失败会告警并保留可定位目录，不删除其他轮次或宿主根目录。

### 会话复用边界

- 每轮使用 `session/resume` 重新连接 MCP 并轮换 bearer；空闲期旧凭证无效，不长期保留请求作用域或工具回调。该方案沿用现有 SDK，不新增工具代理、常驻事件消费者或分布式 session 服务。
- 工具 schema、平台历史版本、旧有效压缩投影代次变化时重建原生 session。启动配置、Skill 内容或归属变化时换新进程/工作区。自定义上下文 Provider 仍使用完整历史的新会话路径。
- OpenCode 2.x 的 `opencode/retry` 通知指示 `provider.transport` 时，同一模型步骤尚未输出正文可继续重试。正文已经通过 SSE 发出则以 `LlmConnectionFailed` 结束，保留失败轮次的已发片段，防止两次回答拼接。工具结果开始新的模型步骤。该行为依赖运行时提供重试通知。
- 追加发生版本冲突重试或幂等去重时不签发续用检查点；平台落库失败、未确认取消或消费者中断时销毁进程。已提交成功后的清理错误不会把持久化记录重新写成失败。
- 存储版本与检查点保存在受控原生状态目录中，跨进程恢复要求目录仍可访问；它不构成 Worker 分布式故障迁移或 fencing 协议。恢复不可用时从平台历史重建，不自动重放有副作用的工具。

### 共享 ACP 进程

宿主将 `OpenCode__SharedSessionsPerProcess` 设为 `4` 可启用共享进程。默认值 `1` 使用独占模式。共享限于同租户、同用户、同 Agent 且启动配置与 Skill 内容一致的会话。配置了原生工具或外部 MCP 的请求，以及使用自定义上下文而无可提交检查点的请求，继续使用独占进程。每个会话使用自己的工作区、ACP session、检查点和按轮发放的工具凭据。

`MaxSharedProcesses` 单独限制共享池内正在启动、运行、空闲和回收中的进程数，默认 4。满时先回收最久未用的空闲实例，其余请求等待名额并支持取消。一个共享身份同时使用一个共享实例；其并发轮次同时受 `SharedSessionsPerProcess` 和全局 `MaxConcurrentTurns` 限制。空闲进程受 `KeepAliveSeconds` 管理，Linux cgroup v2 达到可见有限额的 80% 时提前回收共享空闲进程。达到累计轮次上限或轮次执行失败时，共享实例停止接收新轮次，待已有轮次退出后回收。平台提交成功后，单个会话的本地检查点写入失败只清理该原生会话和工作区，共享实例仍可接收追问，无需等待其他会话结束。进程级断连仍会影响该实例的全部会话。**配置 `MemoryLimitMegabytes > 0` 时共享池自动禁用**（见下节：进程级内存限额无法归因到单个任务，超限终止会连坐同进程的其他会话）；CPU 配额是限速性质的防干扰约束，与共享池兼容，不参与该判定。

已提交的共享原生数据库存入 `SessionStateRoot/.shared`，每个会话的工作区和检查点仍在其原有的独立归属目录中。共享实例退出后，下一次使用同一数据卷可以恢复原生会话。新开启共享时，已有可用独占检查点的会话继续沿用原生状态。关闭共享、原生状态不可用或其他 Engine 正持有同一共享数据库时，可以使用独占进程和平台历史继续。会话检查点按既有保留期回收。共享实例启动时尝试清理共用数据库内已过期的原生记录；共享组的全部记录过期后，回收器可直接删除整个空闲数据库目录。

### 资源隔离（#349）

单任务 CPU/内存资源隔离分三层，全部默认关闭（未配置时执行路径与现状完全一致）：

- **CPU 限速**：`OpenCode__CpuQuotaCores`（0=关，建议按 `核数 / MaxConcurrentTurns` 量级配置）。每个执行进程（含其子进程树，含放行的原生 bash 等子进程）在启动时迁入委托根下的子 cgroup，写 `cpu.max` 限速——甲的重任务超额先被限速，在额度内继续执行，不抢占乙的执行。CPU 时限不改既有 deadline 逻辑：达到轮次时限（`TurnTimeoutSeconds` / Runtime 的 `TurnTimeoutSeconds` 取小）仍由超时路径停止，错误码为 `RuntimeCpuTimeLimitExceeded`（8205），用户文案"本次任务达到最长运行时间，已停止"。
- **内存限额**：`OpenCode__MemoryLimitMegabytes`（0=关）。写 `memory.max` 限制进程树总量；控制器每秒读 `memory.events`，发现 `oom_kill` 增量即终止整棵进程树并归因到当轮，错误码 `RuntimeMemoryLimitExceeded`（8204），用户文案"本次任务使用的内存超过上限，已停止"。轮次回执沿用 `state="failed"`，失败原因经 `MessageErrorMetadata.Code` 持久化（SSE error 事件与会话消息同文案）。
- **整机内存压力准入**：`RuntimeAdmission__MemoryPressureHeadroomPercent`（默认 10）与 `MemoryPressureSamplingSeconds`（默认 2）。优先采样引擎自身 cgroup 的可见限额（与共享池回收同一口径），无限额时退回 `/proc/meminfo` 的 `MemAvailable`。可用余量低于阈值时新轮次进入排队等待（不 429、不终止在跑轮次），压力解除后自动放行；采样失败一律按无压力处理。

**进程组回收**：工作进程退出后，控制器通过 `cgroup.events` 的 `populated` 判断本次创建的子组及其后代是否仍有进程。无法读取该字段时逐组检查 `cgroup.procs`。有残留时向该子组的 `cgroup.kill` 写入 `1`，随后从最深层开始删除空组。内核不支持终止操作、写入被拒绝或重试后仍无法删除时记录告警。

**cgroup 可用性与降级**：写 cgroup 需要运维委托（systemd `Delegate=yes`，或容器 `--cgroupns=private` + 可写 `/sys/fs/cgroup`）。`OpenCode__CgroupRoot` 可显式指定委托根（绝对路径），未设置时按 `/proc/self/cgroup` 自动定位。委托根不存在或建组/写入被拒绝时，限额对当次进程启动降级关闭并记录一次 Warning（EventId 4506），不影响执行。非 Linux 平台一律关闭。部署要求见[部署指南](../operations/deployment.md#单任务-cpu内存资源隔离349)。

**共享进程池与内存限额的互斥**：`memory.max` 是进程级约束，共享进程内多个会话共享同一限额，OOM 终止无法归因到单个任务且会连坐同进程的其他在跑轮次（其表现为既有"会话级隔离失败"路径：连接断开、可重试的 `DependencyUnavailable`，进程 drain 后回收）。因此 `MemoryLimitMegabytes > 0` 时同租户/用户/Agent 不再走共享池，改用独占进程——独占进程按会话归属创建，限额与轮次一一对应。若确需共享池，保持 `MemoryLimitMegabytes=0`，用 CPU 配额做防干扰保护并依赖 `MaxSessionsPerProcess` 控制会话/内存累积。

**已验证与待验证**：控制器逻辑（建组、限额写入、`memory.events` 增量判定、回收）由内存假文件系统单测覆盖；Linux 真实 cgroup 交互用例 `OpenCodeCgroupLinuxTests` 需要委托环境（`OpenCodeCgroupFact` 探测不可写时 Skip），经 Engine Dockerfile 的 `runtime-cgroup-tests` 目标执行。真实 OOM 归因（限额压到触发 oom_kill 的端到端路径）与双用户干扰压测基线需要 Linux 容器环境，尚未在本机验证。

## 兼容组件与后续范围

MAF（Microsoft.Agents.AI 全系包）已移除；PlatformChatHistory 使用显式 Load/Persist 生命周期。模型推理与自动压缩均由 OpenCode 承担，平台无摘要模型客户端或手动压缩端点。压缩事件审计、OpenCode 1.19.3 原生导出适配、持久恢复和降级规则见 [会话文档](../modules/conversation.md#上下文压缩)。Microsoft.Extensions.AI 仅用于平台消息和工具抽象，不再创建 `IChatClient`。

OpenCode 内部可能产生标题等辅助模型请求，本轮未采集其底层 HTTP 请求/响应到平台 LLM interaction 表，也不据此伪造 usage。其中标题生成结果由平台消费并写入会话标题（见[会话标题](../modules/conversation.md#会话标题)）。

Worker/分布式租约与 fencing、RunGrant、跨重启事件重放、人工审批、MCP server 鉴权头透传和其余服务商验收仍按任务清单单独推进。本轮没有部署或修改线上配置。需要回退时回退此平台接入 PR；独立 SDK PR 可继续保留。

## 验证方法

2026-11-13 压缩审计与持久恢复：固定 1.19.3 原生二进制配合本地 HTTP/SSE 模型，运行时套件 125 项通过、3 项平台门控跳过；自动压缩后连续销毁进程与 DI 容器，第三轮模型输入仍包含原生摘要且无平台历史嵌入。默认后端与前端验收数量见 [会话验证](../modules/conversation.md#验证)。

2026-10-28 本地验收（dev `0f670f86` 基线）：macOS arm64、.NET SDK 10.0.301、真实 OpenCode 1.19.3 + 即时本地模型；完整驱动每组剔除首轮后采样 6 次。保活关闭首字 p50 1656.3 ms，固定工作区 + 新 session 140.4 ms，检查点匹配后 resume 同一原生 session 142.8 ms（范围 110.0–185.9 ms）。后两者短文本开销相近：每轮轮换凭证仍需重新注册 MCP，未达到固定凭证直连原型的 19 ms；本次 session 复用的收益是保留原生多轮上下文、避免重复注入平台历史。结果不含真实模型计算、平台数据库和前端，窗口外首轮仍需冷启动。回归覆盖原生历史续接、本轮工具闭包、提交失败回收、手动压缩/版本冲突失效、续接取消、HTTP/SSE 保存顺序及提交后清理异常；全量后端 1116 通过、25 环境门控跳过。构建保留既有 RuntimeBoundaryTests 可空警告。

2026-10-29 合并最新 dev `d38a3513` 后重新验收：构建通过，全量后端 1005 通过、3 项环境门控跳过；其中真实 Runtime 94 通过。保留 N02 的私有目录/Skill 链接拒绝、Runner 移除与原生执行配置，并新增复用工作区附件更新、附件目录/文件链接拒绝、Skill 指纹链接拒绝回归。测试数量随 dev 删除 Runner 与旧能力用例而变化，不与上一基线直接比较。

2026-10-29 保活策略更新：默认 300 秒、16 个空闲会话，使用现有字典按最近归还时间淘汰最久未使用者，不引入第二套队列。相同会话配置变更直接替换旧空闲进程。构建通过，真实 Runtime 95 通过、3 项环境门控跳过；新增回归验证刷新后 LRU 淘汰顺序及工作区回收。

默认执行 `dotnet build Backend/OpenAgent.sln` 和 `dotnet test Backend/OpenAgent.sln --no-build`。真实 OpenCode 场景显式设置可执行文件路径：

```sh
export OPENAGENT_TEST_OPENCODE=/absolute/path/to/opencode
dotnet test Backend/tests/OpenAgent.Runtime.Tests
dotnet test Backend/tests/OpenAgent.Engine.Tests --filter FullyQualifiedName~OpenCodeSseTests
```

测试启动临时 Kestrel 模型服务，使用假 key 与确定性响应，覆盖中文/历史、平台工具回喂、取消、错误脱敏，以及 HTTP/SSE → 会话保存 → 续聊。未设置变量时显式跳过真实进程场景，普通边界测试继续运行；不依赖 PostgreSQL/Redis/外部模型账户。`OpenCodeSseTests` 同时承载按权限、模型、Skill、MCP、RAG、文件、会话与组合分类的编号场景，分类运行、必测门禁与覆盖矩阵见 [场景回归测试](../operations/scenario-regression.md)。

Linux 可通过 Dockerfile 的独立测试阶段复现相同链路：

```sh
docker build -f Backend/src/OpenAgent.Engine.Host/Dockerfile --target runtime-tests \
  --build-arg OPENCODE_VERSION="$(cat Backend/opencode.version)" .
```

SDK 控制台继续只有 SDK 引用，外部连接入口见 [控制台使用](acp-dotnet-sdk/USAGE.md#opencode)。测试事实、镜像验证与未验收范围以实现 PR #234 的描述为准。

官方参考：[ACP 接入](https://docs.opencode.ai/docs/acp/)、[配置](https://docs.opencode.ai/docs/config/)、[Provider](https://docs.opencode.ai/docs/providers/)、[权限](https://docs.opencode.ai/docs/permissions/)。配置宏的解析顺序曾按 [1.18.35 配置源码](https://github.com/anomalyco/opencode/blob/v1.18.35/packages/opencode/src/config/config.ts)核对（历史验证事实）。官网与二进制随版本演进，验收以实际安装的 OpenCode 二进制为准。


## N02：宿主继承缓解与受支持模式

初始基线为 `origin/dev@768a8c1e`，交付前已合入 `origin/dev@45802efd`（保留 SkiaSharp 依赖、Runner 移除与附件工作区文件化）。范围为 Runtime/OpenCode、Engine 镜像/开发配置、Data Protection 卷挂载和 Runtime.Tests。N02 不修改 SDK 协议、依赖白名单、RAG 或 Worker/RunGrant 实现；Runner 移除来自已合入的最新 dev。代码执行按用户要求走 OpenCode 自身；最新 dev 已移除 Runner，本 PR 不恢复该路径。N02 原始验收时 `KeepAliveSeconds=0`；当前保活与 LRU 策略见上文“进程与工作区保活”。

### 当前缓解

- HOME 与 USERPROFILE 指向同一个进程私有 home；APPDATA/LOCALAPPDATA、四个 XDG 目录、OPENCODE_CONFIG_DIR、TMPDIR/TMP/TEMP 均收拢到 `p-<random>/.state`，进程 cwd 与 ACP 轮次 cwd 分离。API key 仍仅通过该子进程白名单环境传入。PATH 与 Node TLS 覆盖仍属于可信宿主配置，并非出站访问控制。
- 固定设置 `OPENCODE_DISABLE_PROJECT_CONFIG`、`OPENCODE_DISABLE_EXTERNAL_SKILLS`、`OPENCODE_DISABLE_CLAUDE_CODE`，阻止祖先项目配置/指令与 `.claude/.agents` 自动扫描；授权 Skill 由相对 ACP cwd 的显式路径发现。关闭默认插件、模型目录抓取和 LSP 下载，避免这些默认扩展来源；OpenCode 启动时对配置目录的后台依赖安装由预置空壳跳过（见上文「后台依赖安装」）。这不代表整个进程已无外呼，保活仍需受空闲时限与数量上限约束。
- 保留配置宏转义、底层原生工具默认拒绝及 ACP 文件/终端回调关闭；开发配置继续显式放行 `read/edit/write/bash`，保持 OpenCode 自身代码执行能力。Runner 不作为本轮执行方案。按名称授权 Skill 避免附带放行 OpenCode 内建或其他磁盘技能。目录检查与包复制防止正常执行中误跟随链接，不承诺抵抗同 UID 恶意进程并发替换路径的竞态。
- Engine 发布镜像及 `runtime-tests` 阶段使用 .NET 镜像的非 root `app` 身份（UID 1654），干净系统 home 为 `/home/app`。Engine 和 OpenCode 仍共享这一身份；它消除开发者账户的隐式继承，不能隔离 Engine 自身的配置、进程内凭据或其他租户。

2.4.3 仍可发现服务身份 home 下的 `.agents/skills`。平台只将本轮已授权下发的 Skill 名称加入许可规则。进程仍使用干净的服务账户、受控工作区和配置目录。旧版 1.19.3 的 [Skill 扫描](https://github.com/anomalyco/opencode/blob/v1.19.3/packages/opencode/src/skill/index.ts)、[扫描开关](https://github.com/anomalyco/opencode/blob/v1.19.3/packages/opencode/src/effect/runtime-flags.ts)、[全局 home](https://github.com/anomalyco/opencode/blob/v1.19.3/packages/core/src/global.ts)、[配置目录](https://github.com/anomalyco/opencode/blob/v1.19.3/packages/opencode/src/config/paths.ts)与[配置合并](https://github.com/anomalyco/opencode/blob/v1.19.3/packages/opencode/src/config/config.ts)说明了为什么不能只改 HOME：系统身份的 `~/.opencode` 仍可进入配置来源，系统 managed config 也能参与合并。测试专用 `OPENCODE_TEST_HOME` / `OPENCODE_TEST_MANAGED_CONFIG_DIR` 只用于构造临时反例，生产代码不设置或透传它们。macOS managed preferences 也不在上述开关的隔离保证内。

| 模式 | 适用边界 | N03/N04 使用条件 |
|---|---|---|
| OpenCode 原生执行：干净独立 OS 服务账户，或一次性非 root 测试容器 | 仅可信开发/单一信任域；系统 home、祖先目录、XDG 与 managed config 均由运维确认干净，不挂载个人 HOME/凭据/socket；显式授权所需 read/edit/write/bash。开发配置保留此授权 | 使用仓库锁定版本和专属目录，记录实际工具列表和 Node/Python 版本；N03 冷启动基线保活 0，确定性本地模型，并包含真实代码执行负载；N04 仅实验性调整保活后恢复 0 |
| 最小工具模式（底层默认拒绝） | 用于纯聊天/平台工具的独立对照，不能替代原生代码执行验收；external_directory 仍为单独权限，不因放行 bash 自动开放 | 与执行模式分别报告，不能用该模式数据声称 Node/Python 执行容量；跨目录探针另行标记其权限 |
| 个人账户、脏服务账户、共享 Engine 容器承载互不信任租户 | 不获多租户安全验收；环境白名单与应用权限不足以形成 OS 隔离 | 不用于得出多租户安全或生产容量结论 |

Windows 原生运行必须使用独立服务账户、干净系统用户 profile 和受限目录 ACL，并为该账户安装/指定绝对路径的 OpenCode。不要依赖覆盖 USERPROFILE 修复系统 homedir。本轮没有 Windows 测试机，原生 Windows 1.19.3 的 homedir、junction/ACL、进程回收均待该环境实测；Unix 的 0700 测试不能替代它。

### 面向不可信多租户的后续执行边界（与 N16.2 Worker 联动）

每次运行分配独立受限执行环境，默认轮次结束销毁；Worker 控制面只负责投递已授权输入、事件和取消，不把 Engine 的环境或文件树带入执行环境。最低验收如下，尚未在 N02 实现：

| 边界 | 部署要求与验收 |
|---|---|
| 文件 | 只读最小根文件系统；每轮独享 scratch/home/tmp 与授权输入副本；不挂载 Engine 配置、密钥、Docker socket、宿主 HOME 或共享可写 Skill 缓存。逃逸路径、绝对路径、符号链接/junction 和跨租户同名资源攻击必须在 OS 层被拒绝 |
| 进程/身份 | Linux 独立 user/mount/PID/IPC namespaces、非特权 UID、drop capabilities、no-new-privileges、seccomp/LSM；不共享 host PID。Windows 用每轮受限 VM/Hyper-V 等可验收边界，Job Object 单独不足以提供文件/网络隔离。跨轮/租户不可观察或终止对方进程 |
| 资源 | cgroup v2 或等效约束 CPU、memory/swap、pids、文件描述符、临时盘/产物配额及墙钟时限；租约失联、取消或超时终止整个执行组并清理，OOM/超额事件可归因于该轮 |
| 出站 | 默认拒绝；仅经受控代理放行授权模型/MCP 目标；阻断云 metadata、宿主和内部网络、任意 DNS/重定向绕过。仅把本轮所需短期凭据交给运行环境；平台桥应由 Worker 提供可达且鉴权的转接，不能直接沿用同宿主 loopback 假定 |
| 生命周期 | 运行标识与 Tenant/User/Conversation 绑定，禁止跨身份复用；仅在完整隔离边界内评估保活。平台取消、Worker 失联、协议中断、进程逃逸与清理失败均需有界处置与审计；RunGrant/分布式 fencing 由对应任务实现 |

### 2026-10-28—29 验证与未验收项

- 最新基线 `45802efd` 已移除 Runner，测试数量随之变化。macOS arm64、SDK 10.0.301：全解决方案构建成功，默认后端 972 通过、25 跳过、0 失败；跳过为真实 OpenCode/Windows 环境门控。现存 nullable 与 SkiaSharp 过时 API 告警未在 N02 修改或压制。
- Linux arm64、SDK 10.0.403：标准 Dockerfile 的 `runtime-tests` 与 `runtime` 两个目标均构建成功，OpenCode 固定为 1.19.3。测试使用非 root UID 1654 的干净 app profile、临时 canary、确定性本地模型和假 key；未读取真实用户凭据。此前缓存镜像复测与独立 npm tarball SHA-512 校验仍可辅助复现，最终门禁以标准 Dockerfile 结果为准。
- 真实 Runtime 套件 88 通过、1 个 Windows 专属用例跳过、0 失败（89 总数包含普通边界测试）；Host SSE 1 通过。真实进程夹具使用同一非并行测试集合，避免多个独立冷启动夹具争抢资源；首次未分组运行曾出现技能/MCP 45 秒超时，独立复测及最终分组全套通过。生产超时和并发配置未调整，容量由 N03 的显式负载验证。
- `OpenCodeNativeExecutionTests` 读取实际开发配置，由真实 OpenCode 通过 bash 执行 Node/Python；覆盖工作区附件读取、本地模块加载、JSON 文件读写、私有临时目录、非 root 身份和结果回传。执行路径不依赖 Runner。第三方依赖仍需在执行环境预置，本次不引入旧 Runner 的依赖集合。
- 发布镜像本地检查：UID 1654、Node 22.23.4、Python 3.12.3、OpenCode 1.19.3；状态目录及 Data Protection 目录可由服务账户写入。镜像只在本机构建，未发布或部署。
- `OpenCodeIsolationTests` 包含：探针子进程环境/cwd/temp、可注入对照组与收紧后无注入、脏身份 .opencode 配置仍注入的反例、默认强制越界 read 拒绝、跨租户/用户同名会话与 Skill、显式授权 shell/外部目录后的文件与同级进程可见性。`OpenCodeSkillsTests` 覆盖路径穿越、包根/包内链接拒绝、副本不回写缓存及取消；既有真实取消/失败用例检查轮次工作区及进程 home 回收。
- 最新部署脚本测试 10 通过、布局测试 3 通过。合成 Data Protection key-ring 已验证 root 写入、迁移位置/权限后 UID 1654 解密、迁回旧位置后 root 解密；未使用或迁移实际部署密钥。
- Windows 原生账户/ACL/junction/进程回收、真实服务商、实际部署与未来 Worker 多租户隔离未验收；探针子进程不等于真实 harness，Linux /proc 结果不能替代 Windows 进程视图验收。保活空闲阈值仍未测定，默认保持 0。

### 回退

需要立即关闭保活时设置 `KeepAliveSeconds=0`。出现兼容问题时停用受影响 Runtime/能力或回退相应 PR；不能把恢复个人 HOME、允许宿主技能继承作为安全回退；原生工具授权也不能代替多租户 OS 隔离。Skill 每轮复制增加磁盘开销，N03 需计入准备/清理成本。Skill 新进程首次复制与工作区回收仍需计入准备/清理成本。非 root 镜像的 Data Protection 卷权限迁移与旧镜像回退见[部署指南](../operations/deployment.md#证书数据卷与迁移)。既有 `WorkspaceRoot` 若权限过宽，应停机后由运维收紧为专属目录，不让应用自动更改未知宿主目录权限。

## 文件输入、交付与冷启动

启用 `FileAssets:Enabled` 后，OpenCode 默认启用文件交换，在 ACP 建会成功后准备文件。本轮附件从 S3 流式写入 `inputs/<fileId>/<安全文件名>`，校验通过后才可使用。历史原件用 `list_files` 找到资产 ID，再通过 `import_file` 按需恢复。

OpenCode 将最终成品写在 `outputs/`。轮次正常结束时，平台流式保存符合要求的成品，校验一致的版本复用原资产。自动保存会跳过不符合规则或在本地无法读取的文件，达到轮次限额时停止。冷启动尝试恢复各路径最近保存的版本，跳过无法读取或校验失败的旧成品。两种自动操作均记录跳过原因，本轮附件和显式导入、导出、发布仍会返回各自的错误。中间文件和临时文件放在 `outputs/` 外，随本地工作区回收。

模型调用 `publish_files(paths)` 才会把成品挂到助手消息，已有资产可继续用 `publish_files(fileIds)`。发布会复用已保存的版本，已发布附件随完成、失败或取消的已保存消息保留。对象存储与平台文件资产维护历史版本的下载链接。

空闲 OpenCode 进程回收后，下一轮自动创建进程。已提交的本地原生会话仍可按检查点恢复。ACP 建会阶段遇到连接中断时允许再启动一次，建会成功后才绑定文件租约。

输入和成品各默认最多 10 个、200 MiB，单文件沿用 FileAssets 限额。文件交换使用进程内并发传输限制，默认最多 2 个。生产启用方式见 [部署指南](../operations/deployment.md#启用-opencode-文件交换)。

在 Linux 或 macOS 上可以用真实 OpenCode、Python 3 和独立的 S3 兼容测试服务运行文件交换验收。将可执行路径和测试存储地址、凭据分别设置到 `OPENAGENT_TEST_OPENCODE`、`OPENAGENT_TEST_S3_URL`、`OPENAGENT_TEST_S3_ACCESS_KEY`、`OPENAGENT_TEST_S3_SECRET_KEY`，然后运行：

```sh
dotnet test Backend/tests/OpenAgent.Engine.Tests --filter FullyQualifiedName~OpenCodeFileExchangeTests
```

## N03：并发准入、排队与取消

已变基到 `dev@3ce714a9`（N02 已合入）；实现入口为 `Backend/src/OpenAgent.Application/Execution/Admission/`。Host 通过 Application 的单例 TurnAdmission 统一覆盖 sync、intent 和 stream，Agent/模型授权与所选 Runtime 校验在准入之前。会话元数据可用于授权/选 Agent：省略 AgentId 时仅通过 GetMetadataAsync 读取 UserId/AgentId/软删除标记，EF 直接投影会话表，写穿层绕过完整记录缓存及预热；消息历史、会话锁、附件及工具资源仅在获准后准备。Application 不引用 Runtime/ACP，纯状态和错误信息留在 Contracts。

配置节 `RuntimeAdmission`：

| 字段 | 默认 | 约束/含义 |
|---|---:|---|
| MaxConcurrentTurns | 8 | Host 活跃轮次上限，1–128；包括准备、执行、终态持久化及清理。默认与 `OpenCode:MaxConcurrentTurns` 相同 |
| MaxQueuedTurns | 16 | Host 等待上限，0–4096；0 表示关闭排队并立即拒绝 |
| MaxConcurrentPerTenant | 8 | 单租户活跃上限，1–Host 活跃上限；默认与 Host 相同，即不额外限制 |
| MaxQueuedPerTenant | 16 | 单租户等待上限，0–Host 等待上限；默认与 Host 相同，单租户部署可以用满整个队列 |
| MaxConcurrentPerUser | 2 | 同一租户内单账号的活跃轮次上限，至少 1 |
| MaxQueuedPerUser | 4 | 同一租户内单账号的等待上限，0 表示该账号不排队 |
| QueueTimeoutSeconds | 120 | 排队截止时间，1–3600 秒；不消耗执行时限 |
| ExecutionTimeoutSeconds | 1800 | 从准入成功起到准备/执行/持久化结束的取消时限，1–86400 秒；与所选 Runtime 的时限取较小值 |
| RetryAfterSeconds | 1 | 队列满/排队超时提示的重试间隔，1–3600 秒；不自动重试有副作用的轮次 |

字段需成组调整，不能将租户限额设得高于 Host 上限；格式/范围错误在启动时失败。配置为 Host 局部、启动时固定，不提供分布式容量或热改现存队列。`OpenCode:MaxConcurrentTurns` 保留最后的活跃进程租约门，默认 8，与 Host 活跃上限相同；调低 `RuntimeAdmission:MaxConcurrentTurns` 时宜一并调低它，否则被接纳的请求还可能在驱动内等待。准入默认值只保证队列有界并在过载时给出信号，不按主机内存标定：本任务不改保活池与 `MaxKeptProcesses`（当前默认保活 300 秒、空闲上限 16），默认配置在 16 GB 主机上仍会因空闲进程占满内存而失败，见任务清单的 LT 记录。

每个 Engine 进程按 `(TenantId, UserId)` 统计账号用量。执行和排队分别受进程、租户和账号三层上限约束。在没有其他负载且内存充足时，同一账号同时提交 8 个不同会话的请求，默认可执行 2 个、排队 4 个，其余 2 个收到 HTTP 429。

调度等待队列时，按入队顺序放行同时满足租户和账号限额的请求。某账号已满时，同租户其他有空位的账号可以先执行。排队取消/超时立即移除等待项；取消与授予竞态通过单一锁串行化，并在准备前再次检查请求 token。活动轮次取消后必须先回收进程/工具、写回中止状态并释放会话锁，最后归还准入名额。排队中止不启动 OpenCode、不创建本轮消息或保存虚假的运行终态；已开始的用户取消/失败沿用部分结果持久化，执行截止导致的取消映射为 Failed 和 RuntimeExecutionTimeout。

HTTP/SSE 行为见[执行协议](../modules/execution.md#执行编排)。**过载提示。** 队列满时 Engine 在流开始之前返回 HTTP 429，带 `Retry-After` 与问题详情（`errorCode` 8201、`retryAfterSeconds`），Router 原样透传；排队超时（8202）在流内以 `error` 加 `done{status:"error"}` 收尾，携带同一重试间隔。前端不把这两种情况当作执行故障：气泡用提示色显示「排队已满」或「排队等待超时」及可重试的说明，同时弹出提示条而不是错误；排队中的轮次显示「正在排队，请稍候…」。被 429 拒绝的请求在服务端不写入任何内容，用户的提问留在气泡里，可直接重试。`Retry-After` 只是提示，服务端与前端都不会自动重试。状态事件的 started 表示获准准备，不能当作模型首 token。Meter `OpenAgent.Admission` 已接入宿主现有 OpenTelemetry：`openagent_admission_active`、`openagent_admission_waiting`、`openagent_admission_rejected`、`openagent_admission_queue_duration` 与 `openagent_admission_execution_duration`，时长单位秒；无租户/会话标签，避免指标基数和身份泄漏。进程数/CPU/RSS 由容量夹具在测试进程及其子进程树采样，TTFT 从 HTTP 请求发出到首个正文事件，另保留原有 OpenCode 分段日志。

### 验证与容量基线（2026-10-29）

本分支默认后端 1002 通过、27 项环境门控跳过、0 失败；前端 168 通过且构建通过；架构门禁未放宽。全解决方案构建成功，干净编译保留已有 SkiaSharp 过时 API 与 RuntimeBoundaryTests nullable 告警，增量构建可为 0 警告。非 root Linux 容器真实 Runtime 套件 89 通过、1 项 Windows 用例跳过，真实 Host SSE 1 通过。

默认验证覆盖：租户限额/FIFO/跳过饱和租户、Host 与租户队列满、零队列、排队超时、排队取消、取消/释放竞态、授权先于准入、准备/进程不提前启动、执行取消与超时、feature/会话锁回收、HTTP 错误与流内 error/done、前端等待展示和状态清除。真实 OpenCode 与环境范围另列，默认门控跳过不计通过。

复现入口为 `OpenCodeCapacityTests`，显式设置 `OPENAGENT_TEST_OPENCODE`、`OPENAGENT_RUN_CAPACITY=1` 与可写的 `OPENAGENT_CAPACITY_OUTPUT` JSON 路径；只支持 macOS/Linux 的 ps 采样。容器可用显式目标复现（常规发布目标不运行压测，也不增加 procps）：

```sh
docker build -f Backend/src/OpenAgent.Engine.Host/Dockerfile --target capacity-tests --build-arg OPENCODE_VERSION=1.19.3 -t openagent-capacity:local .
docker run --init --name openagent-capacity-check --network none openagent-capacity:local
docker cp openagent-capacity-check:/tmp/openagent-capacity.json /tmp/openagent-capacity.json
docker rm openagent-capacity-check
```

必须在 N02 干净服务身份/一次性非 root 容器下运行，不能把个人账户试跑当生产容量。固定 OpenCode 1.19.3、保活 0，Host/租户/驱动活跃上限同步按 1/2/4/8 提高；每阶同时提交两倍于活跃上限的独立会话，故同时覆盖排队与执行。确定性本地模型每次响应等待 100ms，先调用原生 bash 执行 Node/Python JSON 文件读写再返回正文；显式工具 read/edit/write/bash，真实模型和外部 MCP 不参与。采样每约 250ms 一次，进程树 CPU 超过 600%（单核=100%）连续三次或 RSS 超过 3GiB 时取消本阶并停止后续阶梯；阈值是本机保护线，不是生产 SLO。小样本 P95 仅供本机比较，不作容量承诺。

本机 Apple M5（10 个逻辑核、16GiB）、macOS 26.5 / Docker Linux arm64（Linux 6.12.76-linuxkit，10 vCPU、约 7.75GiB VM 内存），非 root UID 1654，网络关闭且无个人目录挂载；SDK 10.0.403、Node v22.23.4、Python 3.12.3、OpenCode 1.19.3。最终容量实测使用仓库显式 capacity-tests 目标，单独运行以避开其他测试负载。样本为冷进程，每轮均经过原生代码执行。CPU/RSS 是 testhost 及后代总和，ps 的 CPU 百分比为进程历史平均采样，不是 cgroup 瞬时 CPU；RSS 含共享页重复计数，不是独占物理内存。

| 活跃上限 / 样本数 | 完成 P50/P95 ms | HTTP TTFT P50/P95 ms | 排队 P95 ms | 峰值 CPU / RSS MiB | 峰值活跃/等待/进程 | 结果 |
|---|---|---|---:|---|---|---|
| 1 / 2 | 2757 / 4482 | 2702 / 4456 | 2696 | 225.2% / 825.1 | 1 / 1 / 1 | 0/2 错误 |
| 2 / 4 | 4138 / 7130 | 4057 / 7062 | 4131 | 471.6% / 1533.8 | 2 / 2 / 2 | 0/4 错误 |
| 4 / 8 | 保护性取消，不计成功分位数 | 无正文 | — | 662.7% / 1346.5 | 4 / 4 / 4 | 8/8 取消，非模型失败 |
| 8 | 未执行：4 并发已触发停止阈值 | — | — | — | — | 无容量结论 |

每阶结束后活跃/等待/进程均为 0，轮次与进程目录清空。4 并发取消后约 450ms 收敛，15 秒上限未触及；前两阶在采样前已完成回收。testhost RSS 基线约 96.8MiB，结束各阶约 145.5/154.0/158.9MiB；托管运行时堆与宿主缓存仍驻留，不能声称宿主内存逐字节回到启动值。首次容器试跑用固定 500ms 检查过早，曾观察到清理中的进程；最终夹具等待指标/进程有界收敛并保留耗时，不放宽回收条件。个人账户上的更早最小工具试跑只作诊断，不列入该容量表。

首次评审时的默认是总活跃 2、单租户 1、总等待 8、单租户等待 4，为该环境的保守起点；2026-11-27 变基后按压测数据调整为总活跃 8、单租户 8、等待 16/16、排队超时 120 秒，依据见下一小节。该次仅 6 个成功请求，不足以确认稳态错误率、长上下文/大附件/Skill/MCP 负载或生产 SLO。外部真实服务商、Windows 原生、互不信任多租户 OS 隔离、长时间 soak、生产发布均未验收。

### 变基后的验证与默认值依据（2026-11-27）

变基到 `dev@3ce714a9` 后，后端全量 1317 通过、0 失败、57 跳过（含架构门禁，未放宽）；前端 224 通过且构建通过；Linux 非 root 容器真实 OpenCode 套件通过；Router 集成测试确认 429、`Retry-After` 与问题详情原样到达客户端。新增用例覆盖默认队列（8 个在跑、16 个排队，第 25 个被拒绝）、随镜像发布的 `appsettings.json` 与代码默认值一致、前端在 429 与排队超时时给出提示并保留重试。

默认值在隔离压测栈上测定（WSL2，20 vCPU、15.46 GB，Engine 容器内存上限 9.5 GiB；单租户单用户，直连 Engine，保活关闭；模型桩每轮约 1 秒，慢轮次另加每轮约 20 秒的一组）。40 个新会话同时到达：

| 配置 | 立即 429 | 放行 | 完成 | 排队超时 | 完成者整轮 p50 / 最长 |
|---|---:|---:|---:|---:|---|
| 原默认：并发 2、单租户 1、排队超时 30 秒 | 23 | 17 | 10 | 7 | 17.5 / 31.2 秒 |
| 只把排队超时放宽到 120 秒 | 23 | 17 | 17 | 0 | 28.4 / 53.4 秒 |
| 只把单租户并发提到 2 | 22 | 18 | 18 | 0 | 17.5 / 30.9 秒 |
| 最终默认，快轮次 | 16 | 24 | 24 | 0 | 12.3 / 18.1 秒 |
| 最终默认，慢轮次 | 16 | 24 | 24 | 0 | 53.6 / 80.4 秒 |

429 在 100–160 毫秒内返回。并发上限对吞吐的影响（60 秒内完成的轮次，与 `dev` 的评分卡对照）：

| 场景 | 原默认（并发 2 / 单租户 1） | 最终默认（8 / 8） | `dev`，无准入 |
|---|---|---|---|
| 新会话 8 并发 | 27 轮，p50 24.4 秒 | 95 轮，p50 5.3 秒 | 86–88 轮，p50 5.7 秒 |
| 追问 4 并发 | 41 轮，p50 5.6 秒 | 160 轮，p50 1.4 秒 | 160 轮，p50 1.45 秒 |

原默认下单租户一次只执行一轮，队列排不完，放行的 17 个里有 7 个超时，吞吐比 `dev` 低 3.6–3.9 倍；所以并发上限与运行时默认对齐，排队超时放宽到 120 秒，让 16 个排队名额在每轮 60 秒以内的回答下都能轮到。饱和时（30 并发持续 45 秒）直连与经 Router 的探测请求都得到 429，`Retry-After` 保留；该轮共 48,824 个 429、72 轮全部完成。数值只代表这台主机。

### N03 回退

降低 Host/租户/驱动活跃限额，保持数值相容；或将两级排队上限设为 0，超额请求立即返回 429。旧客户端继续忽略 execution_status，可回退 UI 提示；不能回到无限队列或无限等待。回退代码不涉及数据库 schema、消息格式迁移或部署操作。
