# Portfolio Rebalancer

![CI](https://github.com/coreystevensdev/portfolio-rebalancer/actions/workflows/ci.yml/badge.svg)
![56 tests](https://img.shields.io/badge/tests-56-brightgreen)

Portfolio Rebalancer is a C# REST API for tracking investment holdings, measuring allocation drift and generating proposed rebalancing orders. It uses ASP.NET Core, MediatR and PostgreSQL, with financial calculations isolated from the web framework.

[Live demo](https://rebalancer.coreystevens.dev/) · [Swagger API](https://rebalancer.coreystevens.dev/swagger)

## Features

- Store target allocations, drift tolerances and purchase lots.
- Calculate position weights and drift using supplied prices.
- Generate proposed buy and sell orders and retain rebalancing history.
- Scope portfolio access to the authenticated user through JWT claims.
- Create isolated demo sessions with seeded holdings and static prices.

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

| Layer | Technology |
| --- | --- |
| API | C#, ASP.NET Core 10 |
| Application | MediatR, CQRS, vertical slices |
| Persistence | EF Core 10, Npgsql, PostgreSQL 16 |
| Authentication | JWT HS256 |
| Testing | xUnit, Testcontainers, FluentAssertions |
| Deployment | Docker, AWS EC2, ECR, SSM, Caddy |

## API Reference

Portfolio endpoints require a bearer token. The public demo endpoints provide a scoped token and sample prices.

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

Generate a test token:
```bash
# Using jwt-cli (brew install mike-engel/jwt-cli/jwt)
jwt encode --secret "your-secret" --sub "user-id-1"
```

## Testing

Run with Docker available for PostgreSQL Testcontainers:

```bash
dotnet test
```

The repository reports 56 tests: 24 unit tests and 32 integration tests. CI enforces minimum coverage of 98% for lines and 78% for branches and uploads a Cobertura report. These thresholds are CI requirements, not measured coverage results.

## Domain calculations

- Drift percentage: `(actual_weight - target_weight) * 100`.
- Shares to trade: `abs(target_value - actual_value) / price`.
- Target weights must sum to 1.0 within a tolerance of 0.001.
- PostgreSQL stores weights as `numeric(8,6)`.
- Sells are sequenced before buys; additional cash may still be required.

## Deployment

Pushes to main deploy through GitHub Actions, ECR and SSM using OIDC authentication. The running service shares an EC2 instance with other demos. The dedicated-instance Terraform configuration is documented separately in the [deployment runbook](infra/README.md).

## Known limitations

- Prices are supplied by callers; there is no live market data integration.
- Orders are proposals and are not executed by the application.
- Only positions outside the drift tolerance are traded, so plans may require additional cash.
- FIFO lot assignment and per-IP rate limiting are not implemented.
- Demo sessions share a 500-user capacity limit and expire after two hours.
- The API and database run on a single instance without redundancy.

## Documentation

- [Detailed engineering reference](README-engineering-reference.md)
- [MediatR over controllers](docs/adr/ADR-001-mediatr-over-controllers.md)
- [Testcontainers over SQLite](docs/adr/ADR-002-testcontainers-over-sqlite.md)
- [Numeric precision](docs/adr/ADR-003-numeric-precision-for-financial-values.md)
