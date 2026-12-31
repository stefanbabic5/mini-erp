# Load test

It answers two questions: is the data still right when many people work at once, and how fast are the answers. It is run by hand, because the speed of shared CI machines varies from run to run (specification §8, phase 4).

One arrival is one sales order through its whole flow, about 8 requests: create, add a line, release, ship, invoice, with the reads in between; every tenth invoice is printed. One order in five asks for the same item, so their releases compete for one balance. Half of the orders belong to each of two tenants, and the work is done by their Sales, Warehouse and Finance users.

Arrivals start by the clock and do not wait for the earlier ones. If they did, the test would send less exactly when the system slows down, and the numbers would look better than they are. The column `finished/s` counts only the orders that ended while the rate was held, so it shows whether the system kept up. What is still under way then ends before the next rate begins.

## How to run it

It uses its own database, so the one of development is left alone. The ports are the same, so stop the development containers, the API and the simulator first (`docker compose stop`). In the root of the repository:

```bash
docker compose -f compose.yaml -f load/compose.yaml -p mini-erp-load up -d --wait postgres keycloak
dotnet run -c Release --project src/MiniErp.Migrator
docker compose -f compose.yaml -f load/compose.yaml -p mini-erp-load run --rm history   # 100,000 orders, 1 to 3 minutes
dotnet run -c Release --project src/MiniErp.EInvoiceSimulator --launch-profile load     # in a second terminal
dotnet run -c Release --project src/MiniErp.Api --launch-profile load                   # in a third terminal
docker compose -f compose.yaml -f load/compose.yaml -p mini-erp-load run --rm -e RATES=20,40,60,80 -e STEP_SECONDS=20 locust   # look for the limit
docker compose -f compose.yaml -f load/compose.yaml -p mini-erp-load run --rm -e RATES=40 locust                               # one rate for a minute
docker compose -f compose.yaml -f load/compose.yaml -p mini-erp-load run --rm verify    # is the data still right?
docker compose -f compose.yaml -f load/compose.yaml -p mini-erp-load down -v            # deletes the database of the test
```

`locust` fails when a request got a 5xx, no answer or an unexpected status, and when an order was not started, was lost or did not end within a minute. The profile `load` raises the rate limit of the API ([ADR-0029](../docs/adr/0029-rate-limit-per-user.md)), because six users send everything. A 409 or 412 is an answer to a competing change; it is counted under `conflicts`, and that order goes no further. `verify` fails when the data breaks one of its rules. On Linux the containers reach the API only when it listens on more than `localhost` (`ASPNETCORE_URLS`); this was not tried.

## First run, 2026-12-31, before the protection of phase 4

The API, PostgreSQL, Keycloak, the simulator and Locust on one computer: AMD Ryzen 5 5600 (6 cores, 12 threads), 32 GB of memory, Windows 11, Docker Desktop. The numbers say how this computer does, not how a server would.

| Orders per second | Finished per second | Requests per second | p50 | p95 | p99 | 5xx |
|---|---|---|---|---|---|---|
| 20 | 19.9 | 162 | 17 ms | 52 ms | 76 ms | 0 |
| 40 | 39.8 | 323 | 16 ms | 29 ms | 32 ms | 0 |
| 60 | 59.5 | 484 | 21 ms | 44 ms | 60 ms | 0 |
| 80 | **71.7** | 612 | 109 ms | 389 ms | 624 ms | 0 |
| 40, for a minute, three times | 39.9 | 323 to 324 | 16 to 17 ms | **29 to 51 ms** | 33 to 112 ms | 0 |

p95 is the time within which 95 of 100 requests were answered. The times are of all requests of the orders started at that rate, also of those answered after it ended, so at 80 they include a few from the time when the load was already falling. After 12,600 orders all checks of the data passed.

**The speed limit of the second run, after the protection:** at 40 orders a second, 95% of the requests are answered within 100 ms in each of the three minutes.

What it showed:

- **The limit of this computer is about 70 orders a second.** At 60 it mostly keeps up, but not always: in one of two other runs with the same settings it finished 36 a second, with a p95 of 1.3 s.
- **Without a limit on the connections, requests failed.** With the default of 100, PostgreSQL refused connections at 60 orders a second, and 354 requests got a 5xx or no answer. The API now opens at most 30.
- **More connections are not faster.** At 80 orders a second, two runs each, 68 and 71 orders a second were finished with 30 connections, and 52 and 59 with 80. With 20, one run, it was 63.
- **Invoices of one tenant are the queue.** Their numbers have no gaps, so they are posted one after another ([ADR-0009](../docs/adr/0009-document-numbering.md)); a look at the database under load found most connections waiting for that number. The limit of about 70 orders a second is therefore about 35 invoices a second for each of the two tenants.
- **Releases of one item are not.** They took about as long as the others ([ADR-0008](../docs/adr/0008-stock-reservation-concurrency.md)).
- **PostgreSQL that writes to disk slows everything down.** While it was still writing the history to disk, the p95 at 40 orders a second was 141 and 218 ms. The history now ends with that write.
- **E-invoices leave far more slowly than invoices are posted**: about 3 a second, because the dispatcher handles one message after another ([ADR-0019](../docs/adr/0019-outbox-messages-are-leased.md)) and the simulator takes 0.2 s to answer. After the run 11,405 were still waiting. None was lost: they leave later.

## Second run, 2026-12-31, with the protection of phase 4

The same computer, history and scenario, now with the rate limit per user (raised above the load), the audit trail and row-level security.

| Orders per second | Finished per second | Requests per second | p50 | p95 | p99 | 5xx |
|---|---|---|---|---|---|---|
| 20 | 19.9 | 161 | 18 ms | 33 ms | 42 ms | 0 |
| 40 | 39.7 | 323 | 21 ms | 37 ms | 42 ms | 0 |
| 60 | 59.1 | 482 | 37 ms | 79 ms | 109 ms | 0 |
| 80 | **54.9** | 530 | 327 ms | 1352 ms | 1467 ms | 0 |
| 40, for a minute, three times | 39.2 to 39.9 | 321 to 324 | 22 to 23 ms | **39 to 66 ms** | 57 to 150 ms | 0 |

**The speed limit is kept:** at 40 orders a second, 95% of the requests were answered within 66, 39 and 40 ms, and the limit is 100 ms. No request got a 5xx or was refused by the rate limiting. After these 12,600 orders, and again after 20,400 more, all checks of the data passed.

What is different from the first run:

- **A typical request takes about 6 ms longer** at 40 orders a second: the p50 went from 16 to 17 ms to 22 to 23 ms.
- **Overloaded, this computer finishes less.** When 80 orders a second were sent, it finished 32 to 55 a second in seven runs, and 68 to 72 before. When 60 were sent, it finished 59 in five of seven runs, and 51 and 53 in the other two.
- **Switching row-level security off did not bring the earlier numbers back.** Six of those runs were made in turns with and without the policies, on the same database: at 80 they finished 47, 55 and 32 a second with them, and 55, 55 and 33 without. The runs vary too much to show a smaller cost of the policies.
- **The cause is not proven.** The version without the protection was not run again next to this one, and why the last two runs were the slowest was not looked into. The triggers of the audit trail write about 8 entries for every order ([ADR-0030](../docs/adr/0030-the-database-records-changes.md)); what they cost under this load was not measured on its own.
