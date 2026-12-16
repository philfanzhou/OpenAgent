# 原生压缩与上下文窗口

复用 PC02 的 `contextWindow` 快照。它出现在 done 和对应 assistant 的 metadata 中，模型来自该消息的 modelId。占用不进入计费 usage。每轮驱动仅关联本次 prompt、原生会话和执行模型的有序 ACP 更新。开始前的相邻 usage_update 为前值，成功后首次相邻更新为后值，大小必须一致。摘要碎片不打断关联，内容、工具、另一压缩、模型选择和新轮次会打断。观测时间为服务端 UTC。OpenCode v1 的事后摘要导出、未报告 usage_update 的 Pi 或缺失窗口上限均无法还原完整变化。

以下为三个精简的 SSE 投影。相同 compressionId 后到的完整快照替换前一个，不能累加。历史 conversation.contextSummaries 存储相同对象。失败、取消和中断没有后值。

```text
event: compaction
data: {"compaction":{"compressionId":"a","traceId":"t","modelId":"m","status":"Succeeded","windowBefore":{"used":12000,"size":32000,"source":"acp.usage_update"},"windowAfter":{"used":4000,"size":32000,"source":"acp.usage_update"},"windowBeforeAt":"2026-12-01T00:00:00Z","windowAfterAt":"2026-12-01T00:00:01Z"}}

event: compaction
data: {"compaction":{"compressionId":"b","traceId":"t","modelId":"m","status":"InProgress","windowBefore":{"used":4000,"size":32000,"source":"acp.usage_update"}}}

event: compaction
data: {"compaction":{"compressionId":"c","status":"Succeeded","summary":"仅摘要"}}
```

历史字段节选

```json
{"contextSummaries":[
  {"compressionId":"a","traceId":"t","modelId":"m","status":"Succeeded","windowBefore":{"used":12000,"size":32000,"source":"acp.usage_update"},"windowAfter":{"used":4000,"size":32000,"source":"acp.usage_update"},"windowBeforeAt":"2026-12-01T00:00:00Z","windowAfterAt":"2026-12-01T00:00:01Z"},
  {"compressionId":"b","traceId":"t","modelId":"m","status":"InProgress","windowBefore":{"used":4000,"size":32000,"source":"acp.usage_update"}},
  {"compressionId":"c","status":"Succeeded","summary":"仅摘要"}
]}
```

沿用原 JSON 列与 compressionId，无数据库迁移。旧记录缺失字段视为未知，旧版读者可忽略新增字段。回滚程序即可，旧程序重写记录时可能丢失新增观测值。显示摘要永不作为运行时恢复投影。
