"""Load test of mini-erp (load/README.md).

One arrival is one sales order taken through its whole flow: create, add a line, release, ship, invoice, with the reads
a person makes on the way. Arrivals start by the clock, whether or not the earlier ones have ended. Locust's usual users
wait for an answer before they go on, so they would send less exactly when the system slows down, and hide it.

RATES is a list of arrivals per second, each held for STEP_SECONDS: "5,10,20,40" looks for the limit, "15" measures at one rate.
"""

import itertools
import os
import random
import time
import traceback
import uuid

import gevent
import gevent.pool
import requests
from locust import FastHttpUser, events, task

RATES = [float(rate) for rate in os.environ["RATES"].split(",")]
STEP_SECONDS = int(os.environ["STEP_SECONDS"])
WARM_UP_SECONDS = 10
MAX_OPEN = 1000  # arrivals under way at once; more than this and the system is far beyond its limit
HOT_SHARE = 0.2  # of the orders ask for the same item, so their releases compete for one balance (ADR-0008)
PRINT_SHARE = 0.1
KEYCLOAK = "http://host.docker.internal:8180/realms/mini-erp/protocol/openid-connect/token"


class Tenant:
    """A tenant with one user per role. A token lives 5 minutes, so it is renewed on the way."""

    def __init__(self, name):
        self.name = name
        self.tokens = {}
        self.items = []
        self.hot_item = None
        self.customers = []
        self.warehouse = None

    def headers(self, role, **more):
        token, renew_at = self.tokens.get(role, (None, 0))
        if time.time() > renew_at:
            self.tokens[role] = (token, time.time() + 30)  # the others go on with the old one meanwhile
            answer = requests.post(
                KEYCLOAK,
                # The address in the token must be the one the API trusts.
                headers={"Host": "localhost:8180"},
                data={"grant_type": "password", "client_id": "mini-erp-dev", "username": f"{self.name}.{role}", "password": "dev-password"},
                timeout=20,
            )
            answer.raise_for_status()
            token = answer.json()["access_token"]
            self.tokens[role] = (token, time.time() + 200)
        return {"Authorization": f"Bearer {token}", **more}


class Step:
    """What was measured while one rate was held."""

    def __init__(self, rate):
        self.rate = rate
        self.ends_at = 0.0
        self.finished = self.requests = 0  # until ends_at: what the system managed while the rate was held
        self.not_started = self.never_ended = 0
        self.worst_delay = 0.0
        self.durations = []  # of requests, in ms
        self.by_name = {}
        self.server_errors = self.other_errors = self.conflicts = self.lost = 0

    @property
    def faults(self):
        return self.server_errors + self.other_errors + self.lost + self.never_ended + self.not_started


steps = []
warm_ups = []  # not in the table, but an order that fails there fails the run too


class Failed(Exception):
    """The rest of an arrival makes no sense after a failed request. It is counted already."""


class Orders(FastHttpUser):
    concurrency = 2 * MAX_OPEN  # connections, so that no request waits for one here

    def prepare(self):
        self.tenants = [Tenant("alfa"), Tenant("beta")]
        for tenant in self.tenants:
            base = self.host
            for role in ("admin", "sales", "warehouse", "finance"):
                tenant.headers(role)
            # Encrypted by the API, so it cannot be a part of the history. Without it no invoice would be submitted.
            key = requests.put(f"{base}/api/invoicing/e-invoicing-key", json={"apiKey": "load-test"}, headers=tenant.headers("admin"), timeout=20)
            if key.status_code not in (200, 201, 204, 428):  # 428: there is one from an earlier run
                raise RuntimeError(f"The API key was not accepted: {key.status_code} {key.text}")

            def read(path):
                answer = requests.get(base + path, headers=tenant.headers("admin"), timeout=20)
                answer.raise_for_status()
                return answer.json()

            for skip in (0, 100, 200):
                tenant.items += read(f"/api/catalog/items?skip={skip}&take=100")["items"]
            tenant.hot_item = next(item["id"] for item in tenant.items if item["sku"] == "HOT")
            tenant.items = [item["id"] for item in tenant.items if item["sku"] != "HOT"]
            tenant.customers = [customer["id"] for customer in read("/api/sales/customers?take=100")["customers"]]
            tenant.warehouse = read("/api/inventory/warehouses")["warehouses"][0]["id"]

    @task
    def measure(self):
        try:
            self.prepare()
            self.send_arrivals()
        except Exception:
            traceback.print_exc()
            self.environment.process_exit_code = 1
        finally:
            self.environment.runner.quit()  # Locust would start the task again

    def send_arrivals(self):
        tenants = itertools.cycle(self.tenants)
        open_arrivals = gevent.pool.Pool(MAX_OPEN)
        # The first requests wait for code to be compiled and connections to be opened, so they do not count.
        warm_up = Step(RATES[0])
        steps.extend(Step(rate) for rate in RATES)
        warm_ups.append(warm_up)
        for step, seconds in [(warm_up, WARM_UP_SECONDS), *((step, STEP_SECONDS) for step in steps)]:
            rate = step.rate
            began = time.perf_counter()
            step.ends_at = began + seconds
            for number in range(round(rate * seconds)):
                due = began + number / rate
                gevent.sleep(max(0, due - time.perf_counter()))
                step.worst_delay = max(step.worst_delay, time.perf_counter() - due)
                if open_arrivals.free_count() == 0:
                    step.not_started += 1
                    continue
                open_arrivals.spawn(self.arrive, next(tenants), step)
            gevent.sleep(max(0, step.ends_at - time.perf_counter()))
            # What is still under way must not slow down the next step.
            open_arrivals.join(timeout=60)
            step.never_ended = len(open_arrivals)
            open_arrivals.kill()

    def call(self, step, method, path, name, headers, expected, **more):
        """One request. 409 and 412 are answers of the business rules to competing changes, not faults of the system."""
        with self.client.request(method, path, name=name, headers=headers, catch_response=True, **more) as answer:
            duration = answer.request_meta["response_time"]
            step.durations.append(duration)
            step.requests += time.perf_counter() <= step.ends_at
            step.by_name.setdefault(name, []).append(duration)
            if answer.status_code == expected:
                answer.success()
                return answer
            if answer.status_code in (409, 412):
                step.conflicts += 1
                answer.success()
            else:
                if answer.status_code >= 500 or answer.status_code == 0:
                    step.server_errors += 1
                else:
                    step.other_errors += 1
                answer.failure(f"{answer.status_code} {(answer.text or '')[:200]}")
            raise Failed

    def arrive(self, tenant, step):
        try:
            self.order(tenant, step)
            step.finished += time.perf_counter() <= step.ends_at
        except Failed:
            pass
        except Exception:  # e.g. no token: without this the order would be missing and nobody would know
            step.lost += 1
            traceback.print_exc()

    def order(self, tenant, step):
        def key():
            return {"Idempotency-Key": str(uuid.uuid4())}

        sales, warehouse, finance = (lambda **more: tenant.headers("sales", **more)), "warehouse", "finance"
        hot = random.random() < HOT_SHARE
        item = tenant.hot_item if hot else random.choice(tenant.items)
        quantity = random.randint(1, 5)

        self.call(step, "GET", "/api/sales/orders?limit=50", "list orders", sales(), 200)
        created = self.call(step, "POST", "/api/sales/orders", "create order", sales(**key()), 201,
                            json={"customerId": random.choice(tenant.customers), "warehouseId": tenant.warehouse})
        order = f"/api/sales/orders/{created.json()['id']}"
        line = self.call(step, "POST", f"{order}/lines", "add line", sales(**key(), **{"If-Match": created.headers["ETag"]}), 201,
                         json={"itemId": item, "quantity": quantity})
        self.call(step, "POST", f"{order}/release", "release order (one item)" if hot else "release order",
                  sales(**key(), **{"If-Match": line.headers["ETag"]}), 200)
        released = self.call(step, "GET", order, "read order", sales(), 200)
        lines = {"lines": [{"salesOrderLineId": released.json()["lines"][0]["id"], "quantity": quantity}]}
        self.call(step, "POST", f"{order}/shipments", "post shipment", tenant.headers(warehouse, **key(), **{"If-Match": released.headers["ETag"]}), 201, json=lines)
        shipped = self.call(step, "GET", order, "read order", sales(), 200)
        invoice = self.call(step, "POST", f"{order}/invoices", "post invoice", tenant.headers(finance, **key(), **{"If-Match": shipped.headers["ETag"]}), 201, json=lines)
        if random.random() < PRINT_SHARE:
            self.call(step, "GET", f"/api/invoicing/invoices/{invoice.json()['id']}/pdf", "print invoice", tenant.headers(finance), 200)


def percentile(values, share):
    return sorted(values)[min(len(values) - 1, int(len(values) * share))] if values else float("nan")


@events.quitting.add_listener
def report(environment, **_):
    if not steps:
        return
    print("\norders/s  finished/s  requests/s   p50 ms   p95 ms   p99 ms   max ms  conflicts  5xx or none  other  lost  never ended  not started  latest start")
    for step in steps:
        print(f"{step.rate:8.1f}  {step.finished / STEP_SECONDS:10.1f}  {step.requests / STEP_SECONDS:10.0f}"
              + "".join(f"  {percentile(step.durations, share):7.0f}" for share in (0.5, 0.95, 0.99, 1))
              + f"  {step.conflicts:9}  {step.server_errors:11}  {step.other_errors:5}  {step.lost:4}  {step.never_ended:11}  {step.not_started:11}  {step.worst_delay * 1000:9.0f} ms")
    last = steps[-1]
    print(f"\nAt {last.rate:g} orders/s:             p50 ms   p95 ms   p99 ms  requests")
    for name, durations in sorted(last.by_name.items()):
        print(f"  {name:28}" + "".join(f"  {percentile(durations, share):7.0f}" for share in (0.5, 0.95, 0.99)) + f"  {len(durations):8}")
    for step in warm_ups:
        if step.faults:
            print(f"\nIn the warm-up {step.faults} requests or orders failed, were lost, not started or never ended.")
    if any(step.faults for step in warm_ups + steps):
        environment.process_exit_code = 1
