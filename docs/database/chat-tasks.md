# Chat task history (PC09)

Migration `20261214054355_AddChatTasks` adds durable per-user task history and pagination.
Run one Engine against the database. Task cancellation uses the live Engine registry and requires
the exact tenant, user, conversation and turn; it never uses a trace ID or delivers a stop to a new turn.
There are no instance leases, periodic lease writes, or cross-instance stop requests.

At startup after migrations and every five minutes, the Engine marks unfinished tasks older than
26 hours as interrupted and clears their approval references. This allows one hour in the queue,
24 hours of execution and one hour of cleanup. Tasks missing from the local registry may appear
interrupted before that cutoff. Recovery never replays tools or approvals.
The task index stores display titles, not tool input/output or approval payloads.
When rolling back app binaries keep the table for a later upgrade; reversing this migration
drops task history and should be done only after a database backup if discarding history is intended.
