# FileAssets

`openagent.file_assets` 是用户文件资产元数据的唯一事实源，由 EF Core migration 建立。每条记录包含租户、所有者、文件名、MIME、长度、SHA-256、实际 S3 `ObjectKey`、来源和 `Pending`/`Ready`/`Failed` 状态。`FileId` 是应用层资产主键；S3 不存在与它等价的独立 ID。

`RuntimeOutputPath` 记录 OpenCode 成品的相对路径，用于恢复当前会话中该路径最近保存的版本。其他来源文件以及已有历史资产可以没有此字段。

资产独立于会话创建；用户可为已有会话显式建立文件引用，也可在首条消息发送时建立会话引用。消息引用在消息持久化时写入。删除、分享、复用和未来权限治理都应以资产所有权与引用表为边界，而不是以对象键或临时聊天请求为边界。跨系统分享使用平台自身的分享链接（见 [FileShareLinks.md](FileShareLinks.md)），不生成对象存储预签名 URL；`ObjectKey` 不作为第三方授权凭据。

## 本人文件中心

- `GET /api/v1/agent/files/catalog?source=uploads&keyword=&skip=0&take=20` 支持 uploads、outputs（Agent 和 Skill）和 shares，按创建时间和唯一 ID 倒序。可搜索名称、MIME 或 ID。返回 `{ items, nextSkip }`，最多 100 条，无下一页时 nextSkip 为空。消息位置取本人未删除会话内最早的一条可见消息引用，没有可靠引用时省略位置。
- `GET /api/v1/agent/files/catalog/{fileId}/content` 对本人就绪文件按需下载，含未发到任何会话的上传。文本预览传 `?preview=true`，本地文件和 S3 最多读取前 512 KiB。图片预览和完整下载省略该参数。列表和引用不返回对象存储键。现有会话内容接口仍要求会话引用。
- `POST /api/v1/agent/files/{fileId}/reference` 接受 `{"conversationId":"目标会话 ID"}`，核对文件所有者、状态、对象租户分区及目标会话后幂等写引用，保留源关联。新会话传 null，服务端先校验文件并返回原 fileId，首发时由 FileAssetRequestResolver 绑定实际会话。此操作不会发送消息。

## 容量与保留盘点

应用侧用 `openagent.files.stored.assets`、`openagent.files.stored.bytes` 监测写入增量，用 `openagent.files.restore.duration` 监测续聊恢复耗时。当前占用以对象存储的桶或前缀容量指标为准。以下只读查询按引用类别统计数据库中的就绪资产及逻辑字节数，可用于核对容量和确定保留策略。单独核对对象存储中的孤立对象和历史版本。

```sql
WITH classified AS (
    SELECT asset."Length", CASE
        WHEN EXISTS (SELECT 1 FROM openagent.message_file_references ref
                     WHERE ref."FileId" = asset."FileId") THEN 'message'
        WHEN EXISTS (SELECT 1 FROM openagent.file_share_links share
                     WHERE share."FileId" = asset."FileId"
                       AND share."ExpiresAt" > CURRENT_TIMESTAMP
                       AND (share."MaxDownloads" IS NULL OR share."DownloadCount" < share."MaxDownloads")) THEN 'active_share'
        WHEN EXISTS (SELECT 1 FROM openagent.conversation_file_references ref
                     WHERE ref."FileId" = asset."FileId") THEN 'conversation'
        WHEN asset."Source" = 1 AND asset."RuntimeOutputPath" IS NOT NULL THEN 'unreferenced_output'
        ELSE 'other'
    END AS retention_class
    FROM openagent.file_assets asset
    WHERE asset."State" = 1
)
SELECT retention_class, COUNT(*) AS assets, SUM("Length") AS logical_bytes
FROM classified
GROUP BY retention_class
ORDER BY retention_class;
```

`message`、`active_share` 和 `conversation` 分别保护消息附件、有效分享和续聊素材。`unreferenced_output` 用于估算可能回收的容量。清理前由运营和运维确认保留期限与规则，并在执行时重新检查引用及对象所有权。

### 环境管理员只读报表

用 `PGSERVICE` 或 libpq 环境变量选择目标环境的只读 PostgreSQL 账号，使用该管理员有权查询的数据库或受行级权限限制的视图。报表展示此账号可见的全部未删除会话。MinIO 的 mc alias 指向同一环境使用的存储服务。需要 Python 3、支持 CSV 输出的 psql 和 mc。

```bash
PGSERVICE=openagent-staging python scripts/session-file-report.py --environment staging --alias staging --bucket openagent-files --dedicated-bucket
```

独占桶包含该环境全部会话文件时选 `--dedicated-bucket`。共享桶必须改用 `--prefix 环境的文件前缀`。报表按字节显示存储侧所有对象版本的用量、桶配额余量，以及共享集群的可用总容量和剩余容量。共享桶的配额属于整个桶。无读取权限的指标显示“无法获取”，MinIO 明确返回无配额时显示“未设配额”。会话排行合并消息和会话两种引用，同一文件在每个会话只计一次。
