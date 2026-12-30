# 0027. One SQL Server per shard on Kubernetes

- Status: accepted
- Date: 2026-12-30
- Deciders: maintainer

## Context

The controller creates and deletes databases through `IShardServers` ([ADR 0025](0025-databases-come-and-go.md)). The
version for development makes one more database in the same SQL Server, which adds no capacity. On the cluster every
shard needs a SQL Server, with a machine for itself.

## Decision

1. **The controller asks Kubernetes for a StatefulSet and a Service** named `sql-<shard>`, and Kubernetes does the rest:
   it finds a machine, makes the disks and starts the server again when it stops.
2. **The two manifests are files** (`kubernetes/shard`), mounted into the controller. Sizes and settings can be changed
   without a new version of the program.
3. **It calls the Kubernetes API directly,** with server-side apply. That is five requests in one class, so no client
   package is added. The pod's own service account may only touch StatefulSets, Services and disk claims in its
   namespace.
4. **It does not wait for a server.** While one starts, or no machine is free, the shard stays `Provisioning` with a
   note, and the next pass looks again.
5. **The backup has a disk of its own,** which stays when the shard is deleted.

## Consequences

- Kubernetes can only use machines it has. On a cloud, its cluster autoscaler would add one for the waiting pod. On
  FABRIC they have to be reserved beforehand, so a shard is added in minutes only while a free one is there.
- The backup survives the deletion of its shard, but not the loss of the machine: the disks are local. In production it
  belongs in object storage, which SQL Server 2022 can write to directly.
- **Rate a database well below what it can sell** (`ShardPool__RatedOrdersPerSecond`). Rated at 400 orders/s, which it
  can just do, its events moved too late: a move rarely finishes on a database that is already overloaded. Rated at 250,
  ten of eleven moves succeeded the first time ([results](../../../tests/load/README.md)).
- The controller has the administrator's login of every SQL Server, and may delete them. Nothing else may.

## Alternatives

- **The official Kubernetes client package.** It covers the whole API and follows its versions. Worth it when more than
  these five requests are needed.
- **A Kubernetes operator with its own resource type.** The usual way to run databases, and a project of its own.
- **More databases on the same servers.** No new machine needed, and no more capacity either.
