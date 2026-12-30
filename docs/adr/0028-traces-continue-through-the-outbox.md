# ADR-0028: Traces continue through the outbox, and metrics carry no tenant

**Status:** Proposed · **Date:** 2026-12-30

## Context
A trace shows one piece of work as a tree of spans: the request, its database commands, its calls to other services. .NET passes a trace on by itself inside a process and in the headers of an HTTP request. It does not pass it on through a table: the posting of an invoice ends when it has saved a message in the outbox ([ADR-0005](0005-transactional-outbox.md)), and the dispatcher sends the invoice later, outside of any request. Without more, the posting and the submission are two traces that nothing connects, and the simulator exports nothing at all.

Telemetry also has to say which tenant it is about. Logs, traces and metrics differ in what that costs: a metric keeps a separate series of numbers for every value of a label.

## Decision
- **A message keeps the span that left it** (`OutboxMessage.TraceParent`, in the W3C format of the `traceparent` header). Every attempt is a span of its own in that trace, a child of the request, with the number of the attempt. An attempt that failed, or whose end could not be saved, is an error; one that was postponed, or lost its message to another dispatcher after its lease ran out, is not.
- **Work that is planned for later begins a trace of its own.** The daily reading of the buyers' decisions leaves a message for the next day ([ADR-0024](0024-buyer-decisions-are-read-once-a-day.md)); if that continued the trace, one trace per company would grow for ever. If such work is repeated, every attempt is a trace of its own, and the id of the message connects them.
- **Database commands outside of a request or a message are not traced.** The dispatcher looks for messages every 5 seconds, which would be 720 traces an hour that say nothing. Opened connections are never spans, because Npgsql cannot filter them.
- **The simulator exports its own logs and traces**, with its own registration: it shares no code with mini-erp ([ADR-0020](0020-e-invoice-simulator.md)).
- **Logs and the spans of requests and attempts carry the tenant id, metrics do not.**
- **Proof:** `One_trace_connects_the_posting_of_an_invoice_with_the_request_at_the_simulator` (the simulator listens on a real port, because the header is added only by the real HTTP handler of .NET), `OutboxTraceTests` and `TelemetryIdentityTests`; for the metrics `MetricsTests` and `How_long_a_submission_took_is_measured_from_the_posting_over_all_attempts`.

## Alternatives considered
- **A new trace for every attempt, with a link to the request**: what the conventions of OpenTelemetry suggest for messages that are processed in batches. Here every message comes from one request and is processed alone, and a reader would have to follow the link by hand.
- **No trace in the message, search the logs by the invoice's id**: no new column, but it shows neither the order nor the durations, and the logs of the simulator do not know that id.
- **The tenant on metrics too**: an operator would see at once that only one company's invoices are late. Every company adds a series to every metric: 1,000 companies and 10 metrics are at least 10,000 series. The same question is answered by the logs and traces.

## Consequences
- A trace can last as long as the attempts do: about 20 minutes, and longer during an outage or when a person restarts a failed message. A tool that keeps only recent spans shows such a trace in parts.
- The `traceparent` header is sent to SEF with every request. It holds two random ids and nothing about the company.
- A command that runs outside of a request and of a message is invisible in the traces, also when it is slow. Its log entry is still there.
- The time a request spends on opening a connection to PostgreSQL is not a span of its own; it shows only as a gap before the first command.
- Whoever adds another way to run work in the background has to start a span there, or its database commands are not traced.
- Which company a number in a metric comes from cannot be read from the metric.
