# 0025. Databases come and go

- Status: accepted
- Date: 2026-12-30
- Deciders: maintainer

## Context

Until now every database was listed in the settings, and adding one meant restarting everything. The controller
(design section 5) has to add and remove them while tickets are sold. This decides where the list is, how the running
programs learn of a change, and what has to be true before a database is deleted.

## Decision

1. **The control database lists the shards** in a `Shards` table, with the state of each: provisioning, ready, active,
   draining, empty, archived or removed. A row is never deleted, so a name is never used twice.
2. **The table holds no address and no password.** `ShardPool:ConnectionPattern` is a connection string with `{name}` in
   it. Shards that the settings list one by one keep working, and join the table.
3. **Every process reads the list every 5 seconds**, and at once when an event is on a shard it has not heard of. If the
   control database is down, they go on with the shards they know. The worker starts and stops its jobs per shard.
4. **A shard is ready before anybody sees it.** It has its tables, its login, the venues and channels, and its first copy
   in the reporting database, because reports refuse to answer while a shard is missing there. It gets events 15 seconds
   later, after the venues and channels were copied once more.
5. **Only active shards get events**, new or moved. The control database checks that in the statement that places them,
   under a lock, so a process with an old list cannot get it wrong.
6. **An empty shard is archived when nothing would be lost or left undone:** no old copies of moved events, no rows of
   an event in any table, nothing waiting to be sent, no open findings of the daily check, and the reporting database has
   its last changes. Then it is backed up, and the backup is restored and compared, table by table.
7. **A person allows each deletion**, by name. Right before deleting, the control database confirms the approval, the
   backup, and that no event is there or on its way.
8. **`IShardServers` hides how a database is made.** The version for development makes one more database in the same SQL
   Server. Kubernetes gets another.

## Consequences

- Whoever creates shards needs administrator rights on them. The API and the worker do not, and must not:
  `ShardPool:SellerPattern` names the login they use, which is created with the rights to read, write and run functions.
- A shard stays for at least 7 days after its last event left, because the old copies are kept that long.
- What belongs to no event stays behind when a shard is emptied: scans of unknown tickets, and the totals and findings of
  the daily check. They are in the final backup, and in the reporting database.
- The backup of the development version is on the same server as the database. It protects against a mistake, not
  against losing the server.

## Alternatives

- **A list in a Kubernetes ConfigMap.** It would need another way for development, and could disagree with the directory
  of events, which is in the control database.
- **Restart everything when a shard is added.** Simple, but it closes every connection just before a sales opening.
