# Detailed engineering reference

![CI](https://github.com/coreystevensdev/portfolio-rebalancer/actions/workflows/ci.yml/badge.svg)
![56 tests](https://img.shields.io/badge/tests-56-brightgreen)

A REST API for investment portfolio drift detection and rebalancing order generation. Given a portfolio's target allocation and current market prices, it calculates drift per position and generates buy/sell orders to restore balance.

**[Try it: rebalancer.coreystevens.dev](https://rebalancer.coreystevens.dev/)**: the page holds a real bearer token, so opening a second tab gets a different user who cannot read the first one's holdings. Swagger is at [/swagger](https://rebalancer.coreystevens.dev/swagger).

Deployment follows successful CI on `main` (see [Deployment](#deployment)), or spin up locally with `docker compose up`.

## Engineering at a glance

- ASP.NET Core, MediatR CQRS, EF Core and isolated domain calculations.
- JWT-scoped holdings and PostgreSQL integration tests.
- CI coverage floors: 98% line and 78% branch.
- Proposed orders only; tolerance-based plans are not necessarily cash-neutral.

## Problem

Maintaining a target asset allocation requires periodic rebalancing as market prices shift positions away from their targets. Doing this manually across multiple portfolios is error-prone: it requires computing weighted values, comparing to targets, and sizing orders correctly while selling before buying.

## Solution

A stateful REST API that persists portfolio definitions (target allocations, drift tolerance) and purchase history (lots with cost basis), then computes drift and generates orders on demand. Sells are always sequenced before buys, which is an ordering guarantee and not a funding one: only out-of-band positions trade, so an in-band overweight is never sold and the plan can need outside cash.

## Architecture

```mermaid
flowchart TD
    A[Client] --> B["ASP.NET Core 10 Minimal API\nJWT Bearer auth (HS256)"]
    B --> C["MediatR vertical-slice handlers\none handler per feature"]
    C --> D["DriftCalculator\n(pure domain, no framework deps)"]
    C --> E["RebalancingEngine\n(pure domain, no framework deps)"]
    C --> F["EF Core 10 + Npgsql"]
    F --> G[(PostgreSQL 16)]
```

All drift calculation and order generation is pure domain logic with no framework dependencies. Handlers are thin: load from DB, call domain service, persist result, return DTO.

## Tech Stack

| Layer | Technology | Why |
|---|---|---|
| Runtime | ASP.NET Core 10 (.NET 10 LTS) | Enterprise .NET standard; Minimal API eliminates controller boilerplate |
| Architecture | MediatR 12 (CQRS, vertical slices) | One handler per feature; avoids service-layer sprawl |
| ORM | EF Core 10 + Npgsql | Fluent API config, typed migrations, PostgreSQL-native types |
| Database | PostgreSQL 16 | Reliable, decimal-safe arithmetic (no float rounding in financial math) |
| Auth | JWT HS256 (JwtBearer 10) | Stateless; User identity claim scopes portfolio lookups to the calling user |
| Testing | xUnit + TestContainers.PostgreSql + FluentAssertions | Integration tests hit a real PostgreSQL container, not SQLite or mocks |
| Infra | Docker on EC2, deployed over SSM | Shares one `t3.small` with five other demos behind the same Caddy, which terminates TLS; OIDC GitHub Actions deploy (no stored credentials) |

## API Reference

Everything under `/api` requires `Authorization: Bearer <jwt>` except the two demo routes below, which sit outside the authorized group because one is where a token comes from and the other is the price list the page needs before it has one.

| Method | Path | Auth | Description |
|---|---|---|---|
| GET | `/health` | none | liveness check |
| GET | `/metrics` | none | Prometheus scrape |
| POST | `/api/demo/session` | none | start a demo session, returns a scoped token |
| GET | `/api/demo/prices` | none | static price list for the demo page |
| POST | `/api/portfolios` | bearer | create portfolio with target allocations |
| GET | `/api/portfolios/{id}` | bearer | get portfolio |
| POST | `/api/portfolios/{id}/holdings` | bearer | add a holding with purchase lots |
| POST | `/api/portfolios/{id}/drift` | bearer | calculate drift (body: `{ prices: {...} }`) |
| POST | `/api/portfolios/{id}/rebalance` | bearer | generate and persist rebalancing orders |
| GET | `/api/portfolios/{id}/rebalance` | bearer | rebalancing history |

### Example: Create and rebalance

Use a non-demo JWT (see Getting Started), set `TOKEN` to that token, and replace `{id}` in each URL with the portfolio ID returned by the create request.

```bash
# Create a 60/40 portfolio with 5% drift tolerance
curl -X POST http://localhost:8080/api/portfolios \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{
    "name": "Core Portfolio",
    "driftTolerancePct": 5.0,
    "allocations": [
      { "ticker": "VTI", "weight": 0.6 },
      { "ticker": "BND", "weight": 0.4 }
    ]
  }'

# Add a holding
curl -X POST http://localhost:8080/api/portfolios/{id}/holdings \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{
    "ticker": "VTI",
    "lots": [{ "shares": 100, "costBasisPerShare": 230.00, "purchasedAt": "2024-01-15" }]
  }'

# Check drift with sample prices
curl -X POST http://localhost:8080/api/portfolios/{id}/drift \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{ "prices": { "VTI": 255.40, "BND": 74.20 } }'

# Generate rebalancing orders (persisted to history)
curl -X POST http://localhost:8080/api/portfolios/{id}/rebalance \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{ "prices": { "VTI": 255.40, "BND": 74.20 } }'
```

**Drift response:**
```json
{
  "totalPortfolioValue": 25540.00,
  "anyOutOfBand": true,
  "positions": [
    { "ticker": "VTI", "targetWeight": 0.6, "actualWeight": 1.0, "driftPct": 40.0, "isOutOfBand": true, "shares": 100, "marketValue": 25540.00 },
    { "ticker": "BND", "targetWeight": 0.4, "actualWeight": 0.0, "driftPct": -40.0, "isOutOfBand": true, "shares": 0, "marketValue": 0.00 }
  ]
}
```

## Getting Started

```bash
cp .env.example .env
# Edit .env with a JWT_SECRET (32+ chars)
docker compose up
```

Swagger UI: `http://localhost:8080/swagger`

For local testing, set `JWT_SECRET` in your shell to match `.env`. Generate a non-demo test token:
```bash
# Using jwt-cli (brew install mike-engel/jwt-cli/jwt)
jwt encode --secret "$JWT_SECRET" --sub "user-id-1"
```

## Running Tests

```bash
# Requires Docker (TestContainers spins up postgres:16-alpine)
dotnet test
```

The [December 7, 2026 CI run](https://github.com/coreystevensdev/portfolio-rebalancer/actions/runs/47893413061) passed all 56 tests (24 domain unit tests and 32 API integration tests using PostgreSQL Testcontainers). It measured 98.61% line coverage and 78.88% branch coverage. These are historical measurements; CI checks the README badge against the runner's total and enforces coverage floors of 98% line and 78% branch. The same test run produces the Cobertura artifact; no second test run is required.

Historically, branch coverage was 25 points below line, which is where an untested conditional shows up first, and it was in the Cobertura report all along with nothing gating it. The line floor started at 90, which left six points of slack a real regression could have landed inside. `coverlet.collector` had been declared and never invoked before any of this, so the numbers existed and nothing could see them.

Three decisions have their own records: [MediatR over controllers](docs/adr/ADR-001-mediatr-over-controllers.md), [TestContainers over SQLite](docs/adr/ADR-002-testcontainers-over-sqlite.md), and [per-column numeric scale](docs/adr/ADR-003-numeric-precision-for-financial-values.md).

## Deployment

Successful push-triggered CI on `main` starts the [deployment workflow](.github/workflows/deploy.yml). The workflow builds the image, pushes it to ECR and restarts the container over SSM on the shared instance, then checks health. AWS access uses OIDC.

The Terraform under `infra/terraform/` describes an alternative dedicated instance, not the live topology. The Helm chart is likewise not used for the live service. See [infrastructure notes](infra/README.md) for details; the workflow is the authoritative live deployment path.

## Domain Design Notes

**Drift formula:** `drift_pct = (actual_weight - target_weight) * 100`. A position is out-of-band when `|drift_pct| > drift_tolerance_pct`. Only target tickers are included in the calculations; holdings outside the target allocation are not included in the valuation.

**Order sizing:** `shares_to_trade = |target_value - actual_value| / price`. Sells generated first, so a broker executing in order frees cash before spending it. That is ordering, not sufficiency: see Known Limitations.

**Weight validation:** Target allocations are validated to sum to 1.0 at portfolio creation (tolerance: 0.001). The database stores weights as `numeric(8,6)` to avoid floating-point drift.

**Per-user isolation:** Portfolio handlers scope lookups to the authenticated user ID (mapped from the JWT subject or name identifier claim). A user can only see and modify their own portfolios.

## Demo

The page at `/` runs against the real API. Portfolio operations require a bearer token, which the public demo session endpoint provides.

`POST /api/demo/session` mints a genuine token for a throwaway user and seeds it a portfolio that is already out of band. A read-only bypass would have been less code and would have demonstrated nothing: the point worth showing is that two visitors in two tabs cannot reach each other's holdings, which is what every query filtering by user id at the EF level buys you.

The sample portfolio contains four funds (VTI, VXUS, BND and VNQ): equities have run and bonds have lagged. VNQ is left inside the tolerance band on purpose, because a portfolio where every line is flagged does not show that the band does anything.

| Variable | Default | What it does |
| --- | --- | --- |
| `DEMO_SESSION_CAP` | `500` | An anonymous route that writes rows needs a ceiling. Past it the route refuses until older sessions expire. |

The cap alone would not have held. A demo token is a real token, so a visitor could call `POST /portfolios` directly and write rows until the ceiling locked every later visitor out: a door with a cap on it next to an open window. Demo tokens carry a `principal_kind` claim, and the two create endpoints require its absence. They keep read, drift and rebalance, which is the whole surface the page drives. The cap counts distinct demo users rather than rows, so it measures sessions handed out and not what any one of them managed to write.

Prices are static. A live quote feed would make the demo depend on a vendor, a key and a budget, and the arithmetic being shown is no more convincing for the prices being today's.

## Known Limitations

- Prices are caller-supplied: there is no market data integration. The caller is responsible for providing current prices at drift/rebalance time.
- Per-IP rate limiting is not implemented; the session-creation route is anonymous. `POST /api/demo/session` is declared above the `RequireAuthorization` group so a visitor can mint a token, and it writes a portfolio and holdings. The control is `DEMO_SESSION_CAP`, one global pool of 500 distinct demo users. That pool is a rolling window rather than a latch: each call first deletes demo portfolios older than the two-hour token lifetime, so a full cap recovers on its own instead of refusing every visitor until rows are cleared by hand. There is still no per-IP throttle, so a script can hold the whole pool for two hours at a time. Portfolio routes require a token; demo prices, health, metrics and Swagger remain public.
- The generated plan is not cash-neutral. `RebalancingEngine` trades only positions outside the drift tolerance, which is the point of having a tolerance, so an overweight position that is still in band is never sold. On the seeded demo that is VNQ: $8,383.75 held against a $7,875.08 target, $508.68 of excess left alone, and the plan it produces sells $11,443.70 against $11,952.37 of buys. The $508.67 difference has to come from outside the portfolio. Sells are sequenced first so a broker frees cash before spending it, but that is ordering and not sufficiency. It can also go the other way and leave cash unspent. A 60/10/10/10/10 plan holding 78/5.5/5.5/5.5/5.5 with a 5-point tolerance gets one sale and no buys, because each smaller fund is only 4.5 points under. Cash isn't tracked, so the big fund is still 13 points over the next time drift is checked.
- A holding with no target allocation is accepted and then ignored. `DriftCalculator` totals only the tickers in the plan, so money in an unplanned fund appears in neither the portfolio value nor any drift figure, and nothing warns about it.
- Lot-level FIFO sell assignment (tax-loss harvesting order) is not implemented. Orders specify share counts only.
- The API and its database sit on one instance, and that Postgres container serves two other demos from their own databases. There is no redundancy: losing the box loses the service and the data together.
