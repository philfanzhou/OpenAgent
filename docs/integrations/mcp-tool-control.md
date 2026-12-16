# MCP 工具管理

仅沿用开发环境的认证管理组。工具标识由租户、注册表 ID 与原始工具名组成。旧的内联配置不参与注册表启停。服务端按配置记录 disabledTools，启动新轮次时直读持久层，正在执行的会话保留原配置。旧 JSON 缺字段即全启用。无需新增列。回退前请先解绑仍需停用工具的服务器，旧版忽略禁用列表。

- GET /api/v1/admin/mcp/{id}/tools 遍历全部发现页，返回参数结构、绑定 Agent 和支持情况。失败返回 502，成功且没有工具返回空数组。
- PUT 同路径提交 name、enabled，重新发现并验证后按原文档条件更新。名称冲突、含通配符、无法保留原拼写或过长时不提供单工具开关。
- POST 同路径下的 /test 提交 name、agentId 和 arguments，获得两分钟有效的 approvalId。再次提交原参数、approvalId 与 confirm，确认后才允许执行。两次请求均检查租户、用户、Agent、MCP 和工具授权。沿用审批表条件更新，重复确认返回 409。远端响应正文不回显，结果只含耗时、成功状态及内容块数量。若请求中断或超时，先核实外部结果。

OpenCode 1.19.6 的 MCP 注册名使用同一冲突分配逻辑，通配放行后再应用精确拒绝。Pi ACP 0.1.8 与 Pi 1.6.0 对 HTTP 使用原生扩展注册 toolExposure.hidden，不再通过 session/new 重复注册受限服务器。Pi 不支持旧 SSE。平台工具桥保持独立。验证可设置 OPENAGENT_TEST_OPENCODE 与 OPENAGENT_TEST_PI_ACP，运行 Runtime.Tests 的 ToolPolicy 用例，连接本地模拟模型与两个同名工具服务，分别检查启用、停用以及重启后恢复。
