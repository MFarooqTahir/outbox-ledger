# Outbox Ledger

What happens when ten clients submit the same payment at once?

```text
10 accepted | 1 payment | 1 event | Requested | 01a27690-7496-72b8-8b1a-f014b0af39a5
```

Observed locally with a synthetic USD 12.50 request. This first slice accepts a payment and persists a pending event. It never sends money. The optional worker delivers these events and posts simulated charges.

## Run the demo

Install .NET SDK 11.0.101, Docker with Compose v2 and PowerShell 7.2+. Keep loopback ports 55432 and 5158 free. Run from the repository root.

```powershell
pwsh -File ./demo.ps1
```

The script starts PostgreSQL 18, builds and starts the API, waits for a database-backed lookup, submits ten POSTs with one fresh key and checks the responses and SQL counts. It stops the API. Run `docker compose down` to stop PostgreSQL. Add `-v` only to discard this demo's database.

## Try the API manually

```bash
docker compose up -d --wait postgres
dotnet run --project Api --urls http://127.0.0.1:5158
```

From another terminal, repeat this request or change the amount under the same key.

```bash
curl -i http://127.0.0.1:5158/payments \
  -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: sample-1250' \
  -d '{"amountMinor":1250,"currency":"USD","accountId":"demo-buyer"}'
```

| Request | Result |
| --- | --- |
| First valid POST or equivalent retry | 202 with the same ID and Location |
| Different valid account or amount under that key | 409 |
| Missing or blank key, nonpositive or fractional cents, unsupported currency or invalid account | 400 |
| GET the Location | 200 with Requested state, or 404 for an unknown ID |

Use a single case-sensitive key of 1–128 characters. Currency is trimmed and normalized to USD. Account IDs are trimmed, case-sensitive and must begin with `demo-` followed by at least one character, up to 80 characters total.

## Why the database decides

```mermaid
flowchart LR
  A[POST /payments] --> B{Unique key insert}
  B -->|Inserted| C[Write PaymentRequested]
  C --> D[Commit both rows]
  D --> E[202 and payment ID]
  B -->|Existing| F{Same normalized fields?}
  F -->|Yes| E
  F -->|No| G[409]
```

A separate existence check can race with another insert. PostgreSQL arbitrates the key with ON CONFLICT. The losing transaction reads the winner in its next statement. A failure before the event insert rolls back the payment. At higher volume, monitor contention on frequently retried keys and bound client retry rates.

## Verify

Run `dotnet test -c Release` with Docker running. Testcontainers starts isolated PostgreSQL instances independently of Compose. The B1 subset has one normalization test and four integration tests covering concurrency and restart, conflicting amounts, invalid inputs and rollback. See [agent notes](AGENTS.md) for release checks.

This is a single-client local simulation with a global key namespace, local demo credentials and startup migrations. There is no authentication or production deployment. Use synthetic data only. Developed with AI assistance for implementation, tests and documentation.


## Delivery and recovery

Use a separate Compose project on free loopback ports. Stop the B1 demo database first with docker compose down. In PowerShell run

    docker compose -p delivery -f compose.yaml -f compose.worker.yaml up -d --wait
    dotnet run --project Api --urls http://127.0.0.1:5158

In another PowerShell window run

    $env:ConnectionStrings__Ledger = 'Host=localhost;Port=55432;Database=ledger;Username=demo;Password=local-demo'
    $env:Broker = 'amqp://guest:guest@localhost:5672/'
    dotnet run --project Worker

Use one dispatcher and one manual-ack consumer. The API migrates the database. The worker polls pending events, publishes persistent messages with mandatory routing and confirms, then records SentAt. A crash in between repeats the event ID. The gateway commits independently by payment and operation. A payment row lock serializes posting and inbox writes. Only a committed local outcome permits a success acknowledgement. The simulator supports success (default), decline, transient and timeout through the Simulator environment variable. It models durable idempotency, without external settlement or network guarantees.

Stop both processes and run docker compose -p delivery -f compose.yaml -f compose.worker.yaml down before the broker-free demo.
