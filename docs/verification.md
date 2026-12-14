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
