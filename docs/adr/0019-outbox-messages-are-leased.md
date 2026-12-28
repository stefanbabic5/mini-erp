# ADR-0019: Outbox messages are leased, and one class reads them for every tenant

**Status:** Accepted · **Date:** 2026-12-28

## Context
[ADR-0005](0005-transactional-outbox.md) decides that work for after a commit is saved as a message in the same transaction, and that a dispatcher takes messages with `FOR UPDATE SKIP LOCKED`, repeats failed ones and gives up after a limit. It leaves three things open:

- **What holds a message while it is processed.** The handler will call an external service that may need many seconds to answer, or never answer.
- **How the dispatcher sees the messages of every tenant.** It has no access token, and every table of a tenant is hidden behind a query filter ([ADR-0003](0003-multi-tenancy.md)).
- **When a message is given up, and what happens then.**

## Decision
- **A message is leased, not locked.** A short transaction counts the attempt and moves `NextAttemptAt` to the end of the lease; it is committed before the handler starts. The handler works with no transaction open. A second short transaction saves how the attempt ended, and compares the row version of the lease: an attempt that ends after its message was taken again changes nothing.
- **The lease is twice the time an attempt may take** (30 seconds, then the handler is cancelled), so another dispatcher takes a message again only when the first one has died. The attempt of a dispatcher that died counts; one that is interrupted because the API is stopping does not, and its message is due again at once.
- **`OutboxMessage` is tenant-owned like every other table.** One class, `OutboxProcessor`, reaches past the filter with `IgnoreQueryFilters()`, in two statements: taking the next message, and deleting old ones. The handler, and what is saved after it, runs with the message's `TenantId` as the current tenant. In a request the tenant still comes only from the token.
- **Eight attempts**, with pauses of 10 seconds, 20, 40 and so on, each up to a fifth longer at random: about 20 minutes. Then the message is failed. The number of attempts, the time limit and the polling interval (5 seconds) are settings.
- **A failed message is restarted by a person**: `Finance` or `Admin` sees the tenant's failed messages with the last error and gives one all its attempts again (BR-24).
- Processed messages are deleted after 30 days, failed ones never.
- A message whose type has no handler in this instance is left alone, for a newer version that has one.
- **Proof:** `OutboxTests`: 12 dispatchers empty an outbox of 60 messages at the same time and each message is processed once; a message whose dispatcher died is taken again after the lease and not before; a message that kills every dispatcher fails after eight attempts; a late attempt does not overwrite the next one.

## Alternatives considered
- **Hold the row lock until the handler ends**: after a crash the message is free at once, and no lease has to be chosen. But every call to a slow service holds a transaction and a connection of the pool for as long as it takes, and an attempt that kills the process is rolled back with its count, so such a message would kill the process for ever.
- **An outbox without a tenant filter**: the dispatcher needs no exception. But the list of failed messages would then show every tenant's messages if one condition were forgotten, which is the mistake the filter exists to prevent.
- **Attempts for about 24 hours** (pauses up to an hour): survives a long outage of the external service without anyone's help, but an error that will never pass is seen only the next day. The setting reaches a day with 14 attempts, but the last pause alone is then more than 11 hours; an upper limit for the pause needs a change of the code.
- **Restart by `Admin` only, or per kind of document**: the work belongs to finance, and one list serves every type of message.

## Consequences
- An outage of the external service longer than about 20 minutes leaves failed messages that someone has to restart one by one.
- After a crash of the API, a message that was being processed waits up to a minute.
- Handlers must be idempotent and must obey their cancellation token. One that ignores it holds its dispatcher until it ends, and with one instance of the API that stops the background work of every tenant; with more instances, it can still run when another takes its message again.
- One dispatcher processes one message at a time, so a slow service slows down every tenant. More instances of the API add dispatchers.
- Messages are not processed in a guaranteed order.
- The last error is the text of the exception, shown to the tenant's finance: a handler must not put secrets into it.
