# Load test

It answers two questions: is the data still right when many people work at once, and how fast are the answers. It is run by hand, because the speed of shared CI machines varies from run to run (specification §8, phase 4).

One arrival is one sales order through its whole flow, about 8 requests: create, add a line, release, ship, invoice, with the reads in between; every tenth invoice is printed. One order in five asks for the same item, so their releases compete for one balance. Half of the orders belong to each of two tenants, and the work is done by their Sales, Warehouse and Finance users.

Arrivals start by the clock and do not wait for the earlier ones. If they did, the test would send less exactly when the system slows down, and the numbers would look better than they are. The columns `finished/s`, `not started` and `latest start` show whether the rate was really reached.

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

`locust` fails when a request got a 5xx, no answer or an unexpected status. A 409 or 412 is an answer to a competing change; it is counted under `conflicts`, and that order goes no further. `verify` fails when the data breaks one of its rules. On Linux the containers reach the API only when it listens on more than `localhost` (`ASPNETCORE_URLS`); this was not tried.

## First run, 2026-12-31, before the protection of phase 4

The API, PostgreSQL, Keycloak, the simulator and Locust on one computer: AMD Ryzen 5 5600 (6 cores, 12 threads), 32 GB of memory, Windows 11, Docker Desktop. One run each; the numbers say how this computer does, not how a server would.

| Orders per second | Requests per second | p50 | p95 | p99 | 5xx |
|---|---|---|---|---|---|
| 20 | 162 | 16 ms | 36 ms | 55 ms | 0 |
| 40 | 324 | 16 ms | 30 ms | 34 ms | 0 |
| 60 | 486 | 371 ms | 1,531 ms | 2,097 ms | 0 |
| 80 | 648 | 1,213 ms | 2,244 ms | 2,669 ms | 0 |
| **40, for a minute** | 324 | 17 ms | 51 ms | 96 ms | 0 |

p95 is the time within which 95 of 100 requests were answered. After 7,000 orders all checks of the data passed.

What it showed:

- **Without a limit on the connections, requests failed.** With the default of 100, PostgreSQL refused connections at 80 orders a second, and 283 requests got a 5xx or no answer. The API now opens at most 30.
- **More connections are not faster.** At 80 orders a second, two runs each, the p99 was 1.0 and 1.3 s with 30 connections and 3.4 and 3.6 s with 80. With 20, one run, it was 2.7 s.
- **Invoices of one tenant are the queue.** Their numbers have no gaps, so they are posted one after another ([ADR-0009](../docs/adr/0009-document-numbering.md)); a look at the database under load found most connections waiting for that number. Between 40 and 60 orders a second, 20 to 30 invoices a second for each tenant, the queue begins to grow.
- **Releases of one item are not.** They took about as long as the others ([ADR-0008](../docs/adr/0008-stock-reservation-concurrency.md)).
- **E-invoices leave far more slowly than invoices are posted**: about 3 a second, because the dispatcher handles one message after another ([ADR-0019](../docs/adr/0019-outbox-messages-are-leased.md)) and the simulator takes 0.2 s to answer. After the run 6,501 were still waiting. None was lost: they leave later.
