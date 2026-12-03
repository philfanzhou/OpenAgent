# MCP Server Integration

OpenAgent 维护外部 MCP Server 的配置目录与 Agent 绑定关系；聊天中的连接与工具调用由
harness（OpenCode）经 ACP `session/new` 原生完成。设置页另提供短生命周期的连接诊断，
仅握手和读取工具目录，不参与聊天执行。透传模型与安全取舍见 [OpenCode 运行时](opencode-runtime.md)，配置解析见 [MCP Client](../modules/capabilities.md)。

## Core Capabilities
| Capability | Description |
|-----------|-------------|
| 配置目录 | MCP Server 在独立配置页维护，持久化到 PostgreSQL `openagent.mcp_configurations`，按 `(TenantId, Name)` 唯一 |
| Agent 绑定 | Agent 只保存 `EnabledServerIds`；运行时按 ID 从租户注册表解析定义，内联 `Mcp.Servers` 仅作存量兼容 |
| 名称规则 | 保存时名称限定为 1–32 个字母、数字、`_` 或 `-`，且不得是 `openagent` 或以 `openagent_`、`openagent-` 开头；harness 直接用名称拼工具名，见 [名称规则](#名称规则) |
| 运行时透传 | `McpFeatureFactory` 解析、去重并逐 server 授权后，名称按 harness 规则归一，定义随 ACP `session/new` 交给 harness 原生连接 |
| 授权边界 | 平台只做 server 级可用性授权；透传 server 的凭据与限流由 harness 持有，工具调用不经平台桥 |
| 故障隔离 | 解析失败或未授权的 server 被跳过，不影响其余 server 透传；每个被跳过的 server 记录带原因的告警（EventId 2311） |
| 设置页诊断 | 测试已保存或编辑中的 HTTP/SSE 定义，显示连接结果、服务端信息与工具 Schema，不保存配置、不执行工具 |

## Architecture
```text
MCP 配置页 → PostgreSQL openagent.mcp_configurations（IMcpConfigRepository）
        │
AgentConfig.Mcp.EnabledServerIds
        │
        ▼
McpFeatureFactory → RuntimeMcpServer[]（租户过滤、去重、逐 server 授权）
        │ 随 ACP session/new 透传
        ▼
harness（OpenCode）原生连接外部 MCP server
```

## 名称规则

harness 用服务器名拼工具名：OpenCode 是 `{server}_{tool}`，Pi 是 `mcp__{server}__{tool}`。两者都只保留 `[A-Za-z0-9_-]`，把其他字符逐个替换成 `_`（`mcp.server`、`my server` 都变成 `mcp_server`，`天气服务` 变成 `____`）。因此保存入口 `PUT /api/v1/admin/mcp/{id}` 要求名称：

- 只含字母、数字、`_`、`-`，长度 1–32。上限为工具名留出空间：模型服务商限制工具名总长 64，OpenCode 不截断，Pi 截断后追加哈希后缀。
- 不得是 `openagent`，也不得以 `openagent_` 或 `openagent-` 开头（不区分大小写）。`openagent` 是平台工具桥自己的 server 名：同名的外部 server 在 OpenCode 下会顶掉整座桥，模型看不到任何平台工具，其工具还会被事件映射标成平台工具。

不合规返回 400 与上述要求。规则实现在 `Backend/src/OpenAgent.Contracts/Configuration/McpServerName.cs`。

规则生效前保存的名称不做迁移，运行时由 `Backend/src/OpenAgent.Runtime/AcpSessionMcp.cs` 按同一规则归一：

- ACP 条目与 OpenCode 的 `permission` 放行通配使用同一个归一名称。此前通配直接用原始名称，这类 server 连接成功，但工具被默认 deny 过滤，没有任何报错。
- 归一后重名只保留首次出现的一个：OpenCode 取后者且不连接前者，Pi 给后者加 `_2`。保留名直接不透传。两种情况各记一条告警（EventId 4508）。

存量不合规名称用下面的查询列出。保存入口对它们同样返回 400，包括只改 URL 或类型的编辑；名称是主键，改名等于新建 server 并重新绑定 Agent：

```sql
SELECT "TenantId", "Name" FROM openagent.mcp_configurations
WHERE "Name" !~ '^[A-Za-z0-9_-]+$' OR "Name" ~* '^openagent([_-]|$)';
```

## Current Status
**Implemented** — 配置目录、绑定解析、ACP 透传和设置页连接诊断。聊天执行不保留平台侧 MCP 客户端池（McpClientPool）、McpToolFactory、
`read_mcp_resource` 与 `mcp__{server}__{tool}` 工具名；外部工具由 harness 以原生命名暴露。

## 设置页连接测试

在设置 → MCP 配置中点击某行的“测试连接”，或在编辑窗口中测试当前草稿。测试不要求先保存，也不改变 Agent 绑定。

- 接口：`POST /api/v1/admin/mcp/test-connection`，请求体沿用 `McpServerConfig`，管理端点的环境与认证限制不变。
- 使用官方 MCP SDK，按配置选择 Streamable HTTP 或 Legacy SSE，完成 `initialize` 后读取完整 `tools/list` 目录；不发起 `tools/call`。
- `protocolVersion` 留空时自动协商；指定时诊断要求服务端返回完全相同的版本，否则握手失败。此字段不改变聊天中 OpenCode 自身的协议协商。
- 返回 `success`、`connected`、`latencyMs`、服务端名称/版本、协商的协议版本、工具名称/标题/说明及输入/输出 JSON Schema。`connected` 表示握手成功，`success` 还要求工具目录读取成功；零工具属于成功，不等同于连接失败。
- 单次诊断最多等待 15 秒，结束后释放客户端；失败返回诊断错误，不回显上游异常、响应体或 URL 中的凭据。
- 诊断从 Engine 宿主发起，只证明该宿主当前能握手并读取目录，不保证工具可执行，也不替代 OpenCode 原生运行链路验收；现有配置仍不支持自定义鉴权头。

### 本地验证

2026-11-10：Engine 测试 259 通过、1 项既有 OpenCode 环境门控跳过；前端 `pnpm check` 的 195 项测试、类型检查与生产构建通过，包含设置重置时关闭编辑窗口、清除 MCP 诊断的回归。`ConfigurationEndpointTests.Mcp.cs` 使用真实 Kestrel 与官方 MCP SDK，覆盖 HTTP/SSE、目录分页、完整 Schema、空目录、握手/目录失败、错误脱敏、协议版本、认证、超时与取消。

实际浏览器使用隔离 PostgreSQL 和本地 MCP 服务验证了草稿测试不保存、已保存配置行测试、分页工具及输入/输出 Schema、零工具成功、HTTP 503 与目录读取失败；375px 下长工具名换行且无诊断窗口横向溢出。服务端记录只有握手通知与 `tools/list`，没有 `tools/call`。该验证不包含生产 MCP 或 OpenCode 聊天调用。

2026-12-03（名称规则与运行时归一）：Windows 本机，OpenCode 2.4.3 临时安装。单元与端点测试覆盖规则边界（32/33 字符、保留名、归一结果）、ACP 条目与 `permission` 通配同名、归一后重名只留首个并告警、保留名不透传，以及保存入口拒绝会被 harness 改写的名称。真实进程接回环 MCP 桩验证：名为 `verification`、`verification.tools`、`天气服务` 的 server，模型看到的工具名分别是 `verification_verify`、`verification_tools_verify`、`_____verify`，调用到达 server；名为 `openagent` 的 server 不透传，平台工具 `openagent_fixture_echo` 照常可见可调用。Pi 的行为取自适配器 0.1.8 的源码与探针，`PiRuntimeTests` 未回归 [待确认]；Linux 容器的 `runtime-tests` 与存量不合规名称的真实数据未验证 [待确认]。

## Limits
- 当前 server 定义仅 URL/类型，鉴权头为后续项；凭据由 harness 进程直接持有
- 逐调用授权、工具超时与结果预算只覆盖平台自有工具，不覆盖透传 server 的工具
- harness 与 server 之间的网络路径不受平台管控（见 OpenCode 运行时「MCP 透传」）
- 仅远程 HTTP/SSE server；本地 Stdio 进程不在本集成范围

## Source
- Contracts: `Backend/src/OpenAgent.Contracts/Configuration/IMcpConfigRepository.cs`、名称规则 `McpServerName.cs`
- Framework: `Backend/src/OpenAgent.Framework/Configuration/McpConfigRepository.cs`
- Application: `Backend/src/OpenAgent.Application/Capabilities/Mcp/McpFeatureFactory.cs`
- Runtime: `Backend/src/OpenAgent.Runtime/AcpSessionMcp.cs`（名称归一、去重与保留名剔除，OpenCode 与 Pi 共用）
- 设置页诊断：`Backend/src/OpenAgent.Engine.Host/Endpoints/Admin/Mcp/`
- 前端：[OpenAgent.Chat 的 MCP 模块](https://github.com/philfanzhou/OpenAgent.Chat/tree/main/src/features/mcp)
