# Orders & Integration API — ASP.NET Core reference service

A production-shaped Web API for orders, Open Banking and tenant integration
workflows: **C#, ASP.NET Core, REST, OpenAPI, SQL/EF Core, Azure Service Bus,
Azure Cosmos DB, OpenTelemetry, API-key protection, retries, dead letters,
CI/CD and containerisation**.

The integration module adds tenant connection records and idempotent events
with attempts, exponential backoff, dead-letter handling, retry and API-key
protection. It is the same control loop used when connecting customer systems
across bespoke .NET applications and cloud platforms.

## Stack

| Layer | Choice |
|---|---|
| Language / runtime | C# 14, .NET 10 |
| Web framework | ASP.NET Core controllers |
| API contract | OpenAPI document at `/openapi/v1.json` |
| Data access | EF Core (SQLite for portability; SQL Server/Azure SQL provider swap) |
| Messaging | Azure Service Bus publisher (no-op without a connection string) |
| Audit store | Azure Cosmos DB (in-memory fallback without a connection string) |
| Observability | OpenTelemetry tracing/metrics + `/healthz` |
| Validation | Data annotations + explicit model-state checks |
| Tests | xUnit integration tests via `WebApplicationFactory` |
| CI | GitHub Actions: restore, build, test |
| Container | Multi-stage Dockerfile (`aspnet:10.0` runtime) |

## Endpoints

| Method | Route | Behaviour |
|---|---|---|
| `GET` | `/api/orders` | List orders with items |
| `GET` | `/api/orders/{id}` | Fetch one order, 404 when missing |
| `POST` | `/api/orders` | Create an order with items, 201 + Location |
| `PUT` | `/api/orders/{id}/status` | Move status through Pending → Confirmed → Shipped (or Cancelled) |
| `POST` | `/openbanking/v1/consents` | Create an authorised Open Banking consent |
| `GET` | `/openbanking/v1/consents/{id}` | Read consent status |
| `POST` | `/openbanking/v1/payments` | Idempotent consent-bound payment |
| `GET` | `/openbanking/v1/payments/{id}` | Read payment status |
| `GET` | `/openbanking/v1/accounts/{id}/balance` | Read the account balance |
| `GET` | `/healthz` | Health probe |
| `POST` | `/api/integrations/tenants` | Register a tenant integration (API key) |
| `GET` | `/api/integrations/tenants` | List tenant integrations (API key) |
| `POST` | `/api/integrations/events` | Enqueue an idempotent event (API key) |
| `POST` | `/api/integrations/events/{id}/process` | Dispatch once and record the outcome (API key) |
| `POST` | `/api/integrations/events/{id}/retry` | Reset a dead-letter event (API key) |
| `GET` | `/api/integrations/events/dead-letters` | List dead-letter events (API key) |
| `POST` | `/api/integrations/events/dead-letters/replay` | Batch-requeue dead-letter events per tenant or globally (API key) |
| `GET` | `/api/integrations/tenants/{id}/summary` | Return per-tenant event counts, `lastSyncedAt` and health status (API key) |
| `GET` | `/api/integrations/audit` | Query integration lifecycle audit trail (`processed`, `dead_letter`, `replayed`) (API key) |
| `POST` | `/api/erp/business-central/orders/sync` | Idempotent Dynamics 365 Business Central order ledger sync |
| `POST` | `/api/erp/business-central/inventory/reconcile` | Multi-warehouse inventory reconciliation against ERP ledger |
| `GET` | `/api/erp/business-central/reconciliations/{id}` | Read reconciliation batch report and discrepancy actions |
| `POST` | `/api/erp/business-central/dead-letter/recover` | Azure Service Bus dead-letter batch recovery and requeue |

Validation rules: customer name required, at least one item, positive quantity, non-negative unit price, status limited to the allowed set. Open Banking payments require an `Authorization: Bearer` token, an authorised consent with `WritePayments`, and an `Idempotency-Key` header.

## Open Banking and Azure integration

The Open Banking flow is intentionally small but exercises the controls that matter before scale:

- **OAuth2-style bearer token:** the development token is `dev-token` (`OpenBanking:BearerToken`). In production this is replaced by OIDC/JWKS validation; the controller is the seam.
- **Idempotency:** replaying the same `Idempotency-Key` and payload returns the original payment; changing the payload returns `409`.
- **Consent authorisation:** a payment requires an authorised consent that includes `WritePayments`.
- **Audit trail:** every consent and payment emits a typed `AuditEvent`; Cosmos DB persists it when `OpenBanking:CosmosConnectionString` is set.
- **Event publication:** the same event is published to Azure Service Bus when `OpenBanking:AzureServiceBusConnectionString` is set.
- **Azure SQL:** set `ConnectionStrings:Orders` to a `Server=...;Database=...` connection string and the app uses `UseSqlServer`; the default SQLite path stays for local runs.
- **OpenTelemetry:** tracing and metrics are wired; the OTLP exporter activates when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

The local defaults are deliberately safe: no cloud credentials are required, and the Cosmos/Service Bus adapters no-op when unconfigured. This is a reference implementation, not a production payment system.

## AI-Assisted Dead-Letter Triage

`AiTriageService` (`src/OrdersApi/Services/AiTriageService.cs`) routes dead-lettered integration events through an **injected** AI model contract (`IAiTriageModel` - no HTTP client, no key, no hidden network in the service) and returns exactly one validated suggestion per event with the next action.

- Bounded batch (`AiTriageOptions.MaxBatchSize`, default 20) and a per-event timeout (default 5 s) via a linked cancellation token, so a slow model never stalls the batch.
- Model output is untrusted: strict JSON parse, category must be a known `TriageCategory`, confidence must be finite in 0..1, rationale non-blank. Anything else is counted as `Rejected` and downgraded to `ManualReview`; confidence below `MinConfidence` also downgrades to `ManualReview`.
- Transport failures (exception or timeout) fall back deterministically from the last error text (timeout → `RetryNow`, payload/json → `FixPayload`, 401/403/auth → `ContactTenant`, exhausted → `Escalate`, else `ManualReview`), with a rationale that says what to do next.
- Invariant: `Suggestions.Count == Requested` and `Triaged + Fallback == Requested`.

```csharp
var service = new AiTriageService(myModel, new AiTriageOptions { MaxBatchSize = 20, MinConfidence = 0.6 });
var report = await service.TriageDeadLettersAsync([
    new AiTriageRequest("evt-1", "tenant-a", "invoice.created", 3, "upstream timeout"),
]);
Console.WriteLine($"{report.Triaged} triaged, {report.Fallback} fallback, {report.Rejected} rejected");
```

Measured with `dotnet test OrdersApi.slnx --filter AiTriageService`: `0/9` before (the types did not exist) → `9/9` after, covering the normal batch, empty input, malformed requests, the batch and confidence boundaries, a throwing model, garbage model answers, a slow model past its timeout, and a fixed-seed property test over 25 random requests.

### Limits
- Triage only suggests: it never re-dispatches, replays or edits events; the existing integration endpoints do that after a human or workflow acts on the suggestion.
- The prompt is plain text and the answer contract is enforced by validation, not by a structured-output API; model choice stays with the injected implementation.

## Run

```bash
dotnet restore
dotnet run --project src/OrdersApi
```

Then open `http://localhost:5000/openapi/v1.json` for the OpenAPI (Swagger) document.

### Open Banking example

```bash
curl -s -X POST localhost:5000/openbanking/v1/consents \
  -H 'Authorization: Bearer dev-token' \
  -H 'Content-Type: application/json' \
  -d '{"accountId":"customer_demo","permissions":["ReadAccounts","WritePayments"]}'

curl -s -X POST localhost:5000/openbanking/v1/payments \
  -H 'Authorization: Bearer dev-token' \
  -H 'Idempotency-Key: payment-1' \
  -H 'Content-Type: application/json' \
  -d '{"consentId":"<consent id>","accountId":"customer_demo","amountCents":400,"currency":"USD"}'
```

## Test

```bash
dotnet test OrdersApi.slnx
```

## Benchmark (`bench/`)

Fixed-workload latency and throughput across core endpoints (`python3 bench/run_bench.py --iterations 100 --out results/2026-12-07.md`, 15-request warmup, Release build + SQLite, saved in [`results/2026-12-07.md`](results/2026-12-07.md)):

| Endpoint | Requests | Pass | p50 (ms) | p95 (ms) | Throughput (req/s) |
|---|---:|---:|---:|---:|---:|
| `GET /healthz` | 100 | 100/100 | 0.22 | 0.30 | 4052.4 |
| `POST /api/orders` | 100 | 100/100 | 1.00 | 1.30 | 942.4 |
| `POST /api/countryrules/evaluate` | 100 | 100/100 | 0.35 | 0.43 | 2739.3 |
| `POST /openbanking/v1/payments` | 100 | 100/100 | 0.35 | 0.56 | 2569.3 |

Fifteen integration tests cover the orders flow (6), Open Banking (3) and
tenant integrations (6): API-key rejection, tenant creation, idempotent event
enqueue, conflict on changed payload, successful dispatch, and dead-letter
retry after repeated dispatcher failure.

## Why this repo exists

This is a focused sample built to make a specific claim verifiable: a working ASP.NET Core service with a typed domain model, REST and Open Banking endpoints, OpenAPI contract, SQL persistence, Azure messaging/audit seams, OpenTelemetry, validation, integration tests and CI. It mirrors the day-to-day work described in senior .NET technical-lead roles. The SQLite provider is used so the sample runs anywhere; switching to SQL Server/Azure SQL is a connection-string and provider change (`UseSqlServer`), not an architectural rewrite.

## CI

`.github/workflows/ci.yml` runs on every push and pull request: `dotnet restore`, `dotnet build --configuration Release --no-restore`, `dotnet test --no-build --configuration Release`.

## Country Packs & Statutory Invoicing Compliance

OrdersApi supports modular statutory compliance rule packs loaded dynamically by ISO country code (`packs/{country}/rules.json`).

### Covered Countries

| Country Code | Jurisdiction | Standard Tax Rate | Invoice Tax-ID Threshold | Statutory Framework | Rules As Of |
|---|---|---|---|---|---|
| `at` | Austria | 20% VAT | > EUR 400.00 | UStG 1994 § 10, § 11, RKSV | 2026-11-30 |
| `ca` | Canada | 5% GST (13%–15% HST by province) | >= CAD 100.00 | Excise Tax Act (CRA GST/HST & ITC rules) | 2026-12-02 |
| `sg` | Singapore | 9% GST | Simplified <= SGD 1,000.00 (GST reg required) | IRAS GST Rate & Invoicing Rules | 2026-12-03 |
| `nz` | New Zealand | 15% GST | Taxable Supply Info > NZD 200.00 (GST reg required) | Inland Revenue GST & Taxable Supply Information Rules | 2026-12-05 |
| `de` | Germany | 19% VAT (7% reduced) | Kleinbetragsrechnung > EUR 250.00 (USt-IdNr./Steuernummer required) | UStG §§ 12, 14 (EN 16931) & UStDV § 33 | 2026-12-11 |
| `global` | Baseline Global | 0% | None | W3C / ISO 20022 fallback | 2026-11-30 |

*Rules as of 2026-12-11.* *Not legal or tax advice - check the official source.* Canonical government and tax authority sources are locked in `sources.lock.json`.

### Not covered yet

- Provincial sales taxes (BC PST, Manitoba RST, Saskatchewan PST) and Revenu Québec QST rules (published on separate provincial revenue authority portals).
- CRA Quick Method of accounting, Special Quick Method for public service bodies, and sector-specific zero-rated/exempt supply schedules.
- Singapore IRAS GST InvoiceNow transmission rules, Reverse Charge / Overseas Vendor Registration thresholds, Beverage Container Return Scheme (BCRS) deposit exclusions, and zero-rated international service schedules.
- New Zealand IRD buyer-details requirement for taxable supplies over NZD 1,000, zero-rated (0%) supplies, exempt supplies, land/property sales, secondhand goods, imported goods/services, buyer-created taxable supply information, and supply correction information.
- Germany small-business exemption thresholds (§ 19 UStG Kleinunternehmerregelung), § 12(2) Annex 2 reduced-rate product schedules, reverse-charge supplies (§ 13b UStG), and B2B e-invoicing transitional deadlines (§ 27 UStG).

### Endpoints

- `GET /api/countryrules`: List supported country codes.
- `GET /api/countryrules/{country}`: Retrieve full statutory rule pack JSON.
- `POST /api/countryrules/evaluate`: Evaluate order payload against country-specific statutory rules (`countryCode`, `netAmount`, optional `uidNumber` and `regionCode`).

```bash
# Example: Evaluate Austrian order compliance
curl -X POST http://localhost:5000/api/countryrules/evaluate \
  -H "Content-Type: application/json" \
  -d '{"countryCode": "at", "netAmount": 350.0, "uidNumber": "ATU12345678"}'

# Example: Evaluate Canadian order compliance (Ontario 13% HST)
curl -X POST http://localhost:5000/api/countryrules/evaluate \
  -H "Content-Type: application/json" \
  -d '{"countryCode": "ca", "netAmount": 1000.0, "uidNumber": "123456789RT0001", "regionCode": "ON"}'
```

## Enterprise AI Workflow Trust & Governance Gate

After this, engineers integrating LLM proposals with enterprise systems can enforce grounded citation verification, unapproved PII-export blocking, confidence fallback paths, and high-value human review gates from one command (`dotnet test OrdersApi.slnx --filter EnterpriseWorkflowTrustGateTests`) or via `POST /api/workflow-trust/evaluate` and `GET /api/workflow-trust/eval`.

- **Measured Eval Suite (`RunTrustEvalSuite` / `EnterpriseWorkflowTrustGateTests`):** `4/12` unguarded auto-execute baseline -> `12/12` fixed enterprise workflow trust cases passing (`AutoExecute`, `HumanReview`, `FallbackRule`, `Blocked`), with deterministic SHA-256 audit digests.

### Workflow Trust Limits
- Validates proposed actions against caller-supplied `EnterpriseContextRecord` citation indexes and injected `IEnterpriseWorkflowAgent` probes in process without dialing external policy stores or live vector databases directly.

## How it stays current

`scripts/watch.py` checks every official `url` in `sources.lock.json` daily via `.github/workflows/watch.yml` (`0 6 * * *` UTC and `workflow_dispatch`), strips HTML markup, hashes normalized text with SHA-256, and writes `watch/<country>/<YYYY-MM-DD>.json` plus `watch/latest.json` only when a source hash changes.

- **Run locally:** `python3 scripts/watch.py` (always exits `0`; unreachable or slow pages are listed in the JSON run summary and retried tomorrow).
- **Runtime warning:** `SourceWatchService` reads `RuleWatch.Country` and `RuleWatch.TimeZone` (defaulting to the system time zone) from `appsettings.json` and warns when a pack's `checked_on` date is older than the newest source change in `watch/latest.json`.
- **Human approval:** The workflow never edits `packs/*/rules.json` automatically; it commits the dated snapshot and opens a GitHub issue (`Source changed: <country>`) for a human reviewer to approve every rule change.


