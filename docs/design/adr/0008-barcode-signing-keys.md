# 0008. Per-organization barcode signing keys, wrapped by a configured master key

- Status: accepted
- Date: 2026-12-21
- Deciders: maintainer

## Context

Spec section 10 requires the QR payload to be "signed with the organization's ECDSA P-256 key",
so that "scanners holding the public key can verify a ticket with no network connection". It says
nothing about where that private key lives, how a scanner gets the public one, or what happens
when a key has to be replaced.

Those gaps matter more than they look:

- The signature is what makes **offline** validation possible at all. A gate with no network
  trusts the signature and its downloaded manifest, and nothing else.
- A private key that leaks lets anyone mint a payload that verifies. Combined with offline gates,
  which cannot consult the inbox or the manifest for a ticket they have never heard of, a leaked
  key is admission to anything until every scanner is updated.
- Keys outlive tickets. A ticket issued today may be scanned in eighteen months, so "replace the
  key" cannot mean "invalidate everything signed with the old one".

## Decision

Each organization gets its own P-256 key pair, stored in a new `OrganizationSigningKeys` table:

```
Id, OrganizationId, KeyId,
PublicKey         -- SPKI DER, stored plainly; it is meant to be handed out
PrivateKeyWrapped -- AES-GCM, wrapped with Signing:MasterKey from configuration
Nonce, Tag        -- AES-GCM parameters, per row
CreatedAt, RetiredAt
```

- **The master key comes from configuration**, so `dotnet user-secrets` locally and the
  environment in production, exactly as the Stripe keys do. It is never in `appsettings*.json`
  and never committed.
- **The payload carries `KeyId`**, so a scanner picks the right public key and a rotation does
  not invalidate tickets already in circulation. Retiring a key stops it signing while leaving it
  able to verify.
- **Public keys are served** to scanners, which is why they are stored unwrapped: they are not a
  secret, and making them one would mean decrypting on every manifest download.

## Consequences

Per-organization rather than one service key, which was the cheaper option:

- One tenant's compromise does not become every tenant's. With a single key, a leak at one
  customer lets someone mint admissions for every other customer in the deployment — including
  organizations that share nothing with them but a database.
- It matches what the spec actually says, rather than deferring the multi-tenant part to a
  Phase 2 that would then have to migrate issued tickets.

The costs, stated plainly:

- **The master key is now a single point of failure for every tenant's private keys.** Wrapping
  shifts the problem rather than removing it: losing the master key means no organization can
  sign, and leaking it plus a database copy means all of them are compromised. A KMS or HSM is
  the real answer and is out of scope for Phase 1; this is deliberately the arrangement that can
  be migrated *to* one, because the wrapping lives behind a port.
- Key generation is per organization, so provisioning gains a step. It happens lazily on first
  issuance rather than in the provisioning path, so an organization created before this change
  needs no migration.
- Rotation is modelled but not automated. Nothing yet schedules it or re-signs anything; the
  schema simply makes it possible without invalidating tickets.

## Alternatives considered

**One service-level key from configuration.** Simplest, no key storage to secure, no wrapping.
Rejected for the blast radius above: it makes every tenant's admissions forgeable from one
secret, which is a poor trade for the small amount of code it saves.

**Private keys in configuration, one entry per organization.** Avoids the wrapping entirely, but
configuration is not a place that grows per tenant — onboarding a customer should not need a
deployment, and secrets stores are not built to be enumerated by tenant.

**Asymmetric keys held only in a KMS.** The right destination. Out of scope for Phase 1, and
nothing here blocks it: `ISigningKeyStore` is the seam a KMS implementation would replace.
