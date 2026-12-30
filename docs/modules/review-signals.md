# Review dispatch

A submission of normal homework with photos or a returned practice paper queues one initial task in the same transaction. Both homework write orders are supported. Claim binds the live version and previous explicit claims reuse the pending row. Corrections retain their own feedback tickets. Queue listings expose the absolute due time for retry and lease recovery.

PostgreSQL notifies ruoyu_review on task writes and ruoyu_change on practice changes with a hashed student routing key. These are hints without content or credentials. Automation can only consume work via an authorized grant. On reconnection list pending work again. No historical import is performed.

Practice maintenance listens on ruoyu_practice before draining work. Its next wake is the earliest actual due time, including recovery from abandoned leases. Keep a dedicated session available and avoid transaction-pooling LISTEN connections.
