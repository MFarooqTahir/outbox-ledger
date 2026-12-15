# Outbox Ledger agent handoff

Read README.md first. B1 covers request acceptance and persistence. Preserve the HTTP contract, PostgreSQL integration tests and independent repository. B2 and B3 are implemented. Keep RabbitMQ optional for the baseline.

## Invariants

- Domain normalizes business fields. Keep correlation IDs and timestamps out of retry comparisons. Never use floating point for money.
- Api maps HTTP requests. Persistence owns the transaction and EF migrations. The unique payment key resolves concurrent writers. Keep the conflict lookup in a separate READ COMMITTED statement.
- Insert the payment and pending event on one connection in one transaction. Return 202 only after commit. The test interceptor injects failure between writes. Never expose fault injection over HTTP.
- Preserve event ID, version, operation, correlation ID, payment ID, timestamp and payload. A retry must never generate another event for the same request.
- Use real PostgreSQL, bounded waits and deterministic barriers. A passing HTTP response alone cannot establish database counts.

## Development

Use Roslynk open_solution with the absolute OutboxLedger.slnx path, reuse solutionId for semantic work and finish with get_diagnostics. Consult Microsoft Learn for SDK changes. Keep stable versions in Directory.Packages.props and regenerate affected locks with dotnet restore --force-evaluate. Review the diff before committing.

```bash
dotnet tool restore
dotnet ef migrations add NAME --project Persistence --startup-project Api
```

Generate migrations only for intentional schema changes. The API applies them at startup for this local simulation.

## Verification before handoff

```bash
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet format --verify-no-changes --no-restore
dotnet test -c Release --no-build
pwsh -File ./demo.ps1
```

Report SHA, test counts, actual demo output and CI status separately. Keep secrets and personal data out of commits.

## Delivery

B2 implements RabbitMQ publisher confirmations, a worker, durable fake gateway results independent of consumer rollback, and balanced entries. Test restart before publish, after confirmation, after gateway success and after consumer commit before acknowledgement. Deduplicate both delivery identity and business operation. Expect one gateway charge and one posting pair.

B3 adds bounded retries, quarantine, replay, full reversals and reconciliation that rejects duplicate balanced pairs. Run pwsh -File ./scripts/demo-recovery.ps1 after the baseline. Use -Record only for intentional evidence updates. See docs/verification.md and docs/payment-sequences.md.

Only one worker schedules retries. Never start one against the broker-free demo. TestBarrier is reserved for isolated test processes. The child writes a stage and blocks until killed. Keep the deadlines and check durable state on both sides. Testcontainers owns disposable databases and brokers. The recovery fixture downgrades to the initial migration for each case and must never target a shared database. Reconcile with the duplicate fixture in memory only. A failure must exit 1 and the next genuine report must pass.
