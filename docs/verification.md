# B2 verification

Windows, SDK 11.0.101, Docker 29.9.3, PostgreSQL 18 and RabbitMQ 4. Ran the AGENTS.md checks on 15 December 2026. Locked restore, Release build and format passed. Roslynk and build reported zero errors and warnings. 13 passed, 0 failed, 0 skipped. B1 demo returned 10 accepted, 1 payment, 1 event, Requested, 01a276a7-49c9-7997-87ee-8095ed19bf4a.

Each test migrated a pending initial-schema payment and killed a separate worker at a stdout barrier. The results below include recovery. Each ended Posted with one successful Charge and one posting debiting demo-A and crediting settlement 1250 USD cents each.

| Stop | Deliveries | Gateway attempts | Entries before restart |
|---|---:|---:|---:|
| Before publish | 1 | 1 | 0 |
| After confirmation | 2 | 1 | 0 |
| After gateway commit | 2 | 2 | 0 |
| Before acknowledgement | 2 | 1 | 2 |

Additional checks covered a returned mandatory publish, decline, timeout after success, conflicting payload and concurrent duplicate deliveries under identical and distinct event IDs.

## B3 verification

[B2 checkpoint ee6d2bb](https://github.com/MFarooqTahir/outbox-ledger/commit/ee6d2bb) passed [Actions](https://github.com/MFarooqTahir/outbox-ledger/actions/runs/49408092917). On the same Windows toolchain the expanded suite passed 19 tests with zero failures or skips. Build and Roslynk reported zero errors and warnings. Roslynk reported analyzer load notices during initial solution load, so also check the SDK build and formatting independently.

~~~powershell
dotnet tool restore
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet format --verify-no-changes --no-restore
dotnet test -c Release --no-build
pwsh -File ./demo.ps1
pwsh -File ./scripts/demo-recovery.ps1
~~~

B1 produced 10 accepted, 1 payment, 1 event, Requested. The [recording](recovery.cast) captures the synthetic 1250-cent payment 01a278a8-db79-7a1b-83aa-c0dfb937206e. After the process kill the gateway held one success and the ledger held zero entries. Restart posted one debit and one credit. Replay returned No change. Both reversal requests returned 01a278a9-0e96-72a8-8a6e-a33c38f7ed81. The [final snapshot](reconciliation-sample.json) shows one charge, one reversal, four entries and zero per account. Injecting an extra balanced pair produced one mismatch and exit 1. A fresh report returned exit 0.

Tests also exercise a final-attempt timeout, durable exhaustion across a worker restart, one audited replay, invalid messages, ten competing reversal requests, a reversal crash, swapped sides, wrong amount, orphan and missing entry. The scheduler tests use an injected clock. See the [Actions history](https://github.com/MFarooqTahir/outbox-ledger/actions/workflows/ci.yml) for independent Linux checks by commit.
