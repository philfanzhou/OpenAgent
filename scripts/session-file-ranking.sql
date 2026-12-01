WITH refs AS (
    SELECT r."ConversationId", r."FileId" FROM openagent.conversation_file_references r
    UNION
    SELECT m."ConversationId", r."FileId"
    FROM openagent.message_file_references r
    JOIN openagent.conversation_messages m ON m."MessageId" = r."MessageId"
)
SELECT c."TenantId" AS tenant, c."ConversationId" AS conversation,
       CASE WHEN c."UpdatedAt" > c."LastMessageAt" THEN c."UpdatedAt"
            ELSE c."LastMessageAt" END AS last_activity,
       COUNT(f."FileId") AS file_count, COALESCE(SUM(f."Length"), 0) AS file_bytes
FROM openagent.conversations c
LEFT JOIN refs r ON r."ConversationId" = c."ConversationId"
LEFT JOIN openagent.file_assets f ON f."FileId" = r."FileId" AND f."TenantId" = c."TenantId"
WHERE NOT c."IsDeletedByUser"
GROUP BY c."TenantId", c."ConversationId", c."UpdatedAt", c."LastMessageAt"
ORDER BY file_bytes DESC, tenant, conversation;
