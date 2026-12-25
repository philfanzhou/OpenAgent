# 单轮执行回读

同一流的 `conversation`、进度和正常 `done` 帧带服务端生成的 turnId。原始流的重放始终沿用该 ID。异常终止的通用错误帧归属当前流。排队尚无持久化历史，沿用原准入行为，超时和拒绝均不创建会话。获得名额后记录排队时长。

```text
event: conversation
data: {"conversationId":"c","traceId":"x","turnId":"t"}

event: execution_status
data: {"turnId":"t","traceId":"x","status":"started","queueMilliseconds":42}

event: tool_result
data: {"turnId":"t","traceId":"x","step":{"kind":"tool","id":"a","toolCallId":"a","sequence":1,"name":"search","state":"completed"}}

event: done
data: {"done":true,"conversationId":"c","traceId":"x","turnId":"t"}
```

相应会话详情节选

```json
{"conversationId":"c","messages":[{"messageId":"m","traceId":"x","metadata":{"extensions":{"turnId":"t"}},"fileIds":["f"]}],"turns":[{"id":"t","traceId":"x","state":"completed","queueMilliseconds":42,"operations":[],"steps":[{"kind":"tool","id":"a","toolCallId":"a","sequence":1,"name":"search","state":"completed"}]}]}
```

只在当前租户、用户和会话内按 turnId 关联消息与附件。旧消息仅在 traceId 唯一时回退。每轮按首次出现分配 sequence，同 kind 和 id 原位更新，终态不可回退。plan/current 整体替换，审批以 approvalId 为键。平台工具派发回执 operations 与运行时步骤独立，不能按工具名猜测绑定。面板只使用步骤摘要和回执状态，不展示原始输入输出。审批尚未结束为 waiting_approval，失败仅暴露错误码。已结束或失去写锁的轮次中未收到结果的步骤为 unknown，不能推断外部操作成功或自动重试。

继续使用会话卷的原子 JSON 快照和消息扩展元数据。新增字段可缺失，旧记录不回填，回滚无需迁移。多副本读取同一历史需共享支持文件锁的会话卷。
