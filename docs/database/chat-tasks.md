# 聊天任务索引

部署前运行 EF 迁移 `20261214054355_AddChatTasks`，仅增加 openagent.chat_tasks 及其索引。可使用现有的 Database:ApplyMigrationsOnStartup。索引自部署起覆盖用户聊天 SSE 的已受理轮次，不扫描历史会话卷，未接入索引的旧会话仍可正常读取。同步 API、意图识别、内部轮次与渠道调用不进入任务中心。回滚时先回退应用，再撤销该迁移。撤销只移除索引和停止请求，原会话与工具回执保留。

* GET /api/v1/agent/tasks 支持 state（queued、running、waiting_approval、completed、failed、cancelled、interrupted）、conversationId、take（1 至 100）和 before（上一页 nextCursor）。按数据库自增游标降序，稳定区分同时启动的轮次。pendingCount 为本人全部未过期待审批轮次数。标题来自问题前 100 个 UTF-16 单元，不存文件、密钥配置、工具参数与工具输出。已软删除会话不出现在列表中。
* 以 conversationId 和 turnId 定位会话详情中的 turns[].id 与 messages[].metadata.extensions.turnId。以当前轮次的 approvalId 访问既有审批详情、批准与拒绝接口。审批服务跨实例收敛沿用 PC05，详细步骤读取沿用 PC08，跨实例历史需要共享会话卷。
* POST /api/v1/agent/tasks/{turnId}/stop?conversationId=...&instanceId=... 原子标记停止请求。不存在、跨用户、跨租户及实例不匹配返回 404，租约过期返回 409 instance_unavailable，已完成返回 finished，已接受或重复请求返回 requested。requested 仅表示提交成功。原实例每 2 秒批量续租并接收停止请求，校验实例、用户、租户、会话以及轮次后仅取消捕获的运行对象。终态以实际执行结果为准。停止不会重放任务。
* 进程每次启动生成新实例 ID，30 秒无心跳的未结束任务视为中断，不再接受停止请求。数据库短暂故障期间索引写入有界并记录警告，不影响原推理流程。数据库不可用时可能缺失任务或显示中断，请核对原会话，不应盲目重发。

回归测试可将 OPENAGENT_TEST_TASK_DATABASE 设为已迁移的专属 PostgreSQL 测试库，运行 dotnet test Backend/OpenAgent.sln。测试按随机租户隔离并清除自身数据。
