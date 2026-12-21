# Portfolio Rebalancer

![CI](https://github.com/coreystevensdev/portfolio-rebalancer/actions/workflows/ci.yml/badge.svg)
![56 tests](https://img.shields.io/badge/tests-56-brightgreen)

Portfolio Rebalancer is a C# REST API for tracking investment holdings, measuring allocation drift and generating proposed rebalancing orders. It uses ASP.NET Core, MediatR and PostgreSQL, with financial calculations isolated from the web framework.

[Live demo](https://rebalancer.coreystevens.dev/) · [Swagger API](https://rebalancer.coreystevens.dev/swagger)

## Engineering highlights

- Store target allocations, drift tolerances and purchase lots.
- Calculate position weights and drift using supplied prices.
- Generate proposed buy and sell orders and retain rebalancing history.
- Scope portfolio access to the authenticated user through JWT claims.
- Create isolated demo sessions with seeded holdings and static prices; demo tokens cannot create portfolios or holdings.
- Use decimal arithmetic and PostgreSQL numeric columns for financial values.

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

All drift calculation and order generation is pure domain logic with no framework dependencies. Handlers load data, invoke domain logic, persist results where needed and return DTOs.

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

For an authenticated create/holdings/drift/rebalance example and sample response, see the [engineering reference](README-engineering-reference.md#example-create-and-rebalance). To try the seeded portfolio, open the demo or call `POST /api/demo/session` for a token and portfolio ID.

## Getting Started

```bash
cp .env.example .env
# Edit .env with a JWT_SECRET (32+ chars)
docker compose up
```

Swagger UI: `http://localhost:8080/swagger`

For local testing, set `JWT_SECRET` in your shell to the same value as `.env`. Generate a non-demo test token:
```bash
# Using jwt-cli (brew install mike-engel/jwt-cli/jwt)
jwt encode --secret "$JWT_SECRET" --sub "user-id-1"
```

## Testing

Run with Docker available for PostgreSQL Testcontainers:

```bash
dotnet test
```

The [December 7, 2026 CI run](https://github.com/coreystevensdev/portfolio-rebalancer/actions/runs/47893413061) passed 56 tests (24 domain unit tests, 32 API integration tests) with 98.61% line and 78.88% branch coverage. CI enforces floors of 98% line and 78% branch coverage and uploads a Cobertura report. These are historical results, not a guarantee for later commits.

## Domain calculations

- Drift percentage: `(actual_weight - target_weight) * 100`.
- Shares to trade: `abs(target_value - actual_value) / price`.
- Target weights must sum to 1.0 within a tolerance of 0.001.
- PostgreSQL stores weights as `numeric(8,6)`.
- Sells are sequenced before buys; additional cash may still be required.

## Deployment

Successful CI on `main` triggers the [AWS deployment workflow](.github/workflows/deploy.yml), using OIDC, ECR and SSM. The service shares an EC2 instance with other demos behind Caddy. The [infrastructure notes](infra/README.md) describe an alternative Terraform/Helm setup, not the live deployment.

## Known limitations

- Prices are supplied by callers; there is no live market data integration.
- Orders are proposals and are not executed by the application.
- Only positions outside the drift tolerance are traded, so plans may require additional cash.
- FIFO lot assignment and per-IP rate limiting are not implemented. Drift calculations consider target tickers only.
- Demo tokens expire after two hours; session creation cleans up expired rows and checks a configurable 500-user default cap (not a per-IP throttle).
- The API and database run on a single instance without redundancy.

## Documentation

- [Detailed engineering reference](README-engineering-reference.md)
- [MediatR over controllers](docs/adr/ADR-001-mediatr-over-controllers.md)
- [Testcontainers over SQLite](docs/adr/ADR-002-testcontainers-over-sqlite.md)
- [Numeric precision](docs/adr/ADR-003-numeric-precision-for-financial-values.md)
