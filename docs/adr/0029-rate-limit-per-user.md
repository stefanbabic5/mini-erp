# ADR-0029: The number of requests is limited per user

**Status:** Accepted · **Date:** 2026-12-31

## Context
One copy of the API serves every company, and its connections to the database are limited to 30. A script that never stops, or a program with an error in a loop, can keep them busy without end, and everybody else waits. The API has to refuse such a sender without hurting the others.

A person who opens a screen sends several requests at once and then nothing for a while. A limit that counts evenly would refuse that person and still let a slow script through.

## Decision
- **Every user has a limit of their own**, found by the `sub` claim of the token, so a new token is no way around it.
- **A bucket of tokens:** a request takes one token, and the bucket fills up at a steady rate. A user may send 100 requests at once and 20 a second for as long as they like. Both numbers are settings (`RateLimiting:Burst`, `RateLimiting:RequestsPerSecond`).
- **A request over the limit gets `429`** with the code `platform.too_many_requests` and the header `Retry-After`. It is refused at once and does not wait in a queue, because a waiting request holds its connection.
- **Requests without a valid token share the limit of their network address.** They cannot use up the limit of a user.
- **The limit is checked after the authentication, which tells who is asking, and before the authorization**, so requests refused for a missing permission count too.
- **Health probes have no limit**: a refused probe would look like a broken API.
- The limiter is the one built into ASP.NET Core.
- **Proof:** `RateLimitTests`.

## Alternatives considered
- **A limit per company**: one company could not slow down the others, but a script of one user would block all their colleagues, who did nothing wrong.
- **Both, per user and per company**: covers both cases. It is one more number to set, and a user can again be refused because of a colleague. It becomes the better choice when companies differ much in size.
- **A fixed number per minute**: simpler to explain, but a user can send twice the number around the turn of the minute, and whoever used it up waits for the rest of the minute.
- **A limit in a gateway in front of the API**: refuses before the API does any work, but it is one more program to run, and it would have to read the token to know the user.

## Consequences
- A company with 50 users may send 50 times as much as a company with one.
- The count is in the memory of one copy of the API: two copies allow twice as much, and a restart forgets it. A shared count would need a shared store, asked on every request.
- Behind a proxy, all requests without a token come from the address of the proxy and share one limit, until the API is told to trust the proxy's headers.
- It counts requests, not how many run at once: 100 slow requests of one user, sent together, are within the limit and can hold all 30 connections until they end.
- `/health/ready` asks the database and is never refused, so it should be reachable only from inside the network.
- The limit does not protect against a flood from many addresses, which one sender with an IPv6 network has too. That is the work of the network in front of the API.
- A program that sends many documents for one user has to obey `Retry-After`. The same `Idempotency-Key` can be used again: a refused request did nothing.
