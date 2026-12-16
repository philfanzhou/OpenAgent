# Conversations

### PC12 分支来源

迁移 `20261214054306_ConversationBranchSource` 增加可空 jsonb 列 `ConversationBranchJson`，记录父会话 ID、所选消息 ID、操作类型。旧会话为 NULL，不需回填。先迁移再部署。回退先部署旧应用，导出来源信息后撤销该迁移。分支仍作为普通会话存在，来源列将被删除。

`POST /api/v1/agent/conversations/{conversationId}/branches` 接收 `messageId`、`operation` 和 UUID `requestId`。branch 包含所选消息，edit 从原提问之前分出，regenerate 从所选回答对应的提问之前分出。后两种仅由客户端在首次创建成功后明确发送一次提问。响应含 conversationId、source、fileIds（待发送附件）与 created。相同请求重试只返回已建分支，created 为 false，不得自动发送。详情中 branchSource 持久保留来源，父会话读取需单独鉴权。

会话正文复制用户和助手发言，工具调用、审批及执行回执保留在父会话。附件按租户、所有者、源关联及可用状态校验，目标引用和消息由同一次 SaveChanges 写入。分支不复用运行时会话，不触发模型调用。


`openagent.conversations` 保存会话归属、状态、标题、时间戳和 `Version`。`Version` 是 EF Core 存储实现用于追加和状态变更的乐观并发边界。

`openagent.conversation_messages` 按 `(ConversationId, Sequence)` 唯一排序，保存角色、内容、工具调用信息、时间戳和可扩展 `MetadataJson(jsonb)`。assistant 终态还可保存 `PromptTokens`、`CompletionTokens`、`TotalTokens`、独立细分的 `CachedInputTokens`/`ReasoningTokens` 与 `ModelId`；这些列均可空，用于诚实表示旧历史、失败或 Provider usage 缺失。消息不嵌入会话 JSON，也不保存文件字节。

用户消息携带的 fileIds（请求层概念，非表列）在同一事务内解析为 `conversation_file_references` 与 `message_file_references` 行；前者支持会话级浏览，后者保证工作台能在准确的消息位置预览或下载文件。

### PC07 用户会话目录

迁移 `20261214053648_ConversationDirectory` 为每个归属用户的会话增加 `ManualTitle`（可空，512 字符）以及默认 false 的 `Pinned`、`Favorite`、`Archived`，保留自动标题 `Title`。目录和详情读取优先采用手工标题。先执行 EF 迁移再更新应用，原有行无需回填。回退先部署旧程序，再降级至前一迁移，降级会移除四个字段及新增索引，备份后再操作。软删除仍使用原有删除标记。

Engine 与 Router 使用 `GET /api/v1/agent/conversation-directory`，参数为 keyword、archived、favorite、take（1 到 100）和 cursor。返回 items 与 nextCursor。按置顶、最后消息时间降序及会话 ID 升序翻页，筛选或排序数据改变后应从首页重新查询。

同路径 POST 接收 conversationIds 数组及 title、pinned、favorite、archived 中至少一项，或单独的 delete=true。每批最多 100 条，改名限定单条。返回逐项 conversationId、error。忙碌或运行中的会话返回 busy 或 running，不主动停止。每项独立提交，缓存失效失败记入日志。未授权记录与不存在的记录均返回 not_found。
