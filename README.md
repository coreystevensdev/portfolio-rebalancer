# Portfolio Rebalancer

[![CI](https://github.com/coreystevensdev/portfolio-rebalancer/actions/workflows/ci.yml/badge.svg)](https://github.com/coreystevensdev/portfolio-rebalancer/actions/workflows/ci.yml)
![56 tests](https://img.shields.io/badge/tests-56-brightgreen)

Shows when an investment portfolio has drifted away from its plan, and lists trades that would move it back.

**[Try the live demo](https://rebalancer.coreystevens.dev/)**

Built with C#, ASP.NET Core, PostgreSQL, Docker and AWS EC2.

![The demo portfolio, worth $78,750.75. A bar for each of four funds shows how far it is from its target: one is 14.5 points over and two are under by more than 5. Below them are three suggested orders, one sale and then two purchases.](docs/demo.png)

> [!NOTE]
> The demo uses fixed sample prices and gives each visitor a separate practice portfolio. Nothing is bought or sold, and it is not investment advice.

## Problem

An investor might plan to keep 60% in stocks and 40% in bonds. Prices move, so the split moves too. After a good year for stocks, the portfolio carries more risk than the plan allows. Working out by hand what to sell and what to buy is slow and easy to get wrong.

## Solution

Each fund gets a target share, and one limit says how far any of them may stray. Portfolio Rebalancer compares the targets with today's values and flags every fund past the limit. Then it sizes an order to move each of those back toward its target, sales first. Each person can only see their own portfolios.

## Architecture

```mermaid
---
config:
  flowchart:
    wrappingWidth: 280
---
flowchart TB
    C["Web page or another program"] --> A["API checks who is asking"]
    A --> H["One handler per request"]
    H --> D["Drift and order rules<br/>in plain C#"]
    H --> P[("PostgreSQL<br/>portfolios and history")]
```

The rules that measure drift and size the orders contain no web or database code, so they can be tested on their own.

## Tech stack

| Layer | Technology | Why |
| --- | --- | --- |
| API | ASP.NET Core 10 | Routes are declared in one place, with no controller classes to maintain |
| Structure | MediatR | Each request has its own handler, so changing one leaves the others alone |
| Database | PostgreSQL and EF Core | Stores money as exact decimals, which avoids floating-point errors |
| Access | Signed tokens (JWT) | Every portfolio query also filters by the signed-in user, so someone else's ID never shows their data |
| Tests | xUnit and Testcontainers | Runs against real PostgreSQL. SQLite stores decimals as floating point, which would hide rounding bugs |
| Deploys | GitHub Actions with OIDC | Each deploy gets short-lived AWS access, so no AWS keys are stored in GitHub |

Three of these have a [decision record](docs/adr/) with the option that was turned down.

## Getting started

```bash
git clone https://github.com/coreystevensdev/portfolio-rebalancer.git
cd portfolio-rebalancer
docker compose up --build   # then open http://localhost:8080
```

The API routes are listed at `http://localhost:8080/swagger`, or on the [live demo](https://rebalancer.coreystevens.dev/swagger).

## Testing

56 tests: 24 check the plan, drift and order rules, and 32 call the API with a real PostgreSQL database. CI requires at least 98% line and 78% branch coverage.

```bash
dotnet test   # needs Docker running
```

## Known limitations

- Prices come from whoever makes the request, and orders are only suggested, never placed.
- Orders may not balance. Only funds past the limit are traded, so a plan can need extra cash ($508.67 in the picture) or leave some unspent.
- A fund with no target is left out of the totals, and nothing warns about it.
- There is no sign-up. The web page shows one sample portfolio, and creating your own goes through the API with a token you sign yourself.
- The service and its database share one server. Losing it would lose both.

[The full list](README-engineering-reference.md#known-limitations) has the details behind each one.

## Documentation

- [Engineering reference](README-engineering-reference.md): routes, formulas, demo design and deployment
- [Decision records](docs/adr/): MediatR, Testcontainers and exact decimals

## License

[MIT](LICENSE)
