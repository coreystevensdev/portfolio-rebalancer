using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PortfolioRebalancer.Api.Data;
using Testcontainers.PostgreSql;
using Xunit;

namespace PortfolioRebalancer.Tests.Api;

/// <summary>
/// Every route needs a bearer token and nothing issued one, so the API could
/// not be shown to anyone. The demo session mints one for a throwaway user and
/// seeds it a portfolio that is already out of band.
///
/// It hands out a real token for the real endpoints on purpose. A read-only
/// bypass would have been less work and would have demonstrated nothing: the
/// thing worth showing is that two visitors cannot see each other's holdings.
/// </summary>
public class DemoSessionTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

    private HttpClient _client = null!;
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host =>
            {
                host.ConfigureServices(services =>
                {
                    var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<AppDbContext>));
                    if (descriptor != null) services.Remove(descriptor);

                    services.AddDbContext<AppDbContext>(opts => opts.UseNpgsql(_postgres.GetConnectionString()));
                });
                host.UseSetting("JWT_SECRET", TestJwt.Secret);
                host.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();

        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _factory.Dispose();
        await _postgres.DisposeAsync();
    }

    private static HttpClient Authed(HttpClient c, string token)
    {
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private async Task<(string Token, Guid PortfolioId)> StartSession()
    {
        var res = await _client.PostAsync("/api/demo/session", null);
        res.StatusCode.Should().Be(HttpStatusCode.Created);

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("token").GetString()!, body.GetProperty("portfolioId").GetGuid());
    }

    [Fact]
    public async Task DemoSessionIsAnonymous()
    {
        // The one route that cannot require a token, since it is where tokens
        // come from.
        var res = await _client.PostAsync("/api/demo/session", null);

        res.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task DemoTokenOpensTheRealEndpoints()
    {
        var (token, portfolioId) = await StartSession();
        var client = Authed(_factory.CreateClient(), token);

        var res = await client.GetAsync($"/api/portfolios/{portfolioId}");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TwoVisitorsCannotSeeEachOthersPortfolios()
    {
        // The authorization claim this repo makes: every query filters by the
        // caller's user id at the EF level. Two demo sessions is the cheapest
        // way to put that in front of someone.
        var (tokenA, portfolioA) = await StartSession();
        var (tokenB, _) = await StartSession();

        var asB = Authed(_factory.CreateClient(), tokenB);
        var res = await asB.GetAsync($"/api/portfolios/{portfolioA}");

        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task EachSessionGetsItsOwnUser()
    {
        var (_, portfolioA) = await StartSession();
        var (_, portfolioB) = await StartSession();

        portfolioA.Should().NotBe(portfolioB);
    }

    [Fact]
    public async Task TheSeededPortfolioIsAlreadyOutOfBand()
    {
        // A portfolio sitting exactly on target renders a screen of zeroes and
        // shows nothing. The drift has to be there before the visitor arrives.
        var (token, portfolioId) = await StartSession();
        var client = Authed(_factory.CreateClient(), token);

        var prices = await client.GetFromJsonAsync<JsonElement>("/api/demo/prices");
        var res = await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/drift", new { prices });
        res.StatusCode.Should().Be(HttpStatusCode.OK);

        var report = await res.Content.ReadFromJsonAsync<JsonElement>();
        var positions = report.GetProperty("positions").EnumerateArray().ToList();

        positions.Should().NotBeEmpty();
        positions.Should().Contain(p => p.GetProperty("isOutOfBand").GetBoolean(),
            "a demo portfolio with nothing out of band gives the rebalance nothing to do");
    }

    [Fact]
    public async Task TheSeededPortfolioRebalancesIntoSellsBeforeBuys()
    {
        // The ordering is the domain claim. Ordering only: the plan is not cash-neutral,
        // because in-band overweights are never sold. See Known Limitations.
        var (token, portfolioId) = await StartSession();
        var client = Authed(_factory.CreateClient(), token);

        var prices = await client.GetFromJsonAsync<JsonElement>("/api/demo/prices");
        var res = await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/rebalance", new { prices });
        res.StatusCode.Should().Be(HttpStatusCode.Created);

        var orders = (await res.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("orders").EnumerateArray().ToList();

        orders.Should().NotBeEmpty();
        var lastSell = orders.FindLastIndex(o => o.GetProperty("action").GetString() == "Sell");
        var firstBuy = orders.FindIndex(o => o.GetProperty("action").GetString() == "Buy");
        if (lastSell >= 0 && firstBuy >= 0)
        {
            lastSell.Should().BeLessThan(firstBuy, "sells fund the buys, so they come first");
        }
    }

    [Fact]
    public async Task DriftIsReportedInPointsNotFractions()
    {
        // targetWeight and actualWeight are fractions; driftPct is already in
        // percentage points. Treating them alike rendered "over by 1453.1%".
        var (token, portfolioId) = await StartSession();
        var client = Authed(_factory.CreateClient(), token);

        var prices = await client.GetFromJsonAsync<JsonElement>("/api/demo/prices");
        var report = await (await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/drift", new { prices }))
            .Content.ReadFromJsonAsync<JsonElement>();

        foreach (var p in report.GetProperty("positions").EnumerateArray())
        {
            var target = p.GetProperty("targetWeight").GetDecimal();
            var actual = p.GetProperty("actualWeight").GetDecimal();
            var drift = p.GetProperty("driftPct").GetDecimal();

            target.Should().BeLessThanOrEqualTo(1m, "weights are fractions");
            drift.Should().BeApproximately((actual - target) * 100m, 0.01m,
                "driftPct is the gap in percentage points");
        }
    }

    [Fact]
    public async Task ADemoTokenCannotCreateMorePortfolios()
    {
        // The token is handed to anyone who asks, and POST /portfolios writes a
        // row per call. Capping the session endpoint while leaving this open
        // guards the door and leaves the window up: one visitor could fill the
        // cap and lock every later visitor out.
        var (token, _) = await StartSession();
        var client = Authed(_factory.CreateClient(), token);

        var res = await client.PostAsJsonAsync("/api/portfolios", new
        {
            name = "mine",
            driftTolerancePct = 5.0m,
            allocations = new[] { new { ticker = "AAPL", weight = 1.0 } },
        });

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ADemoTokenCannotAddHoldings()
    {
        var (token, portfolioId) = await StartSession();
        var client = Authed(_factory.CreateClient(), token);

        var res = await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/holdings", new
        {
            ticker = "AAPL",
            lots = new[] { new { shares = 1m, costBasisPerShare = 1m, purchasedAt = "2024-01-01" } },
        });

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ADemoTokenStillDoesEverythingThePageNeeds()
    {
        // Narrowing it must not break the demo. Read, drift and rebalance are
        // the whole surface the page drives.
        var (token, portfolioId) = await StartSession();
        var client = Authed(_factory.CreateClient(), token);

        var prices = await client.GetFromJsonAsync<JsonElement>("/api/demo/prices");

        (await client.GetAsync($"/api/portfolios/{portfolioId}"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/drift", new { prices }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/rebalance", new { prices }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.GetAsync($"/api/portfolios/{portfolioId}/rebalance"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ARealTokenIsNotAffectedByTheDemoRestriction()
    {
        // The restriction keys off a claim the demo mints, not off the route,
        // so an ordinary caller must be untouched by it.
        var client = Authed(_factory.CreateClient(), TestJwt.Generate("ordinary-user"));

        var res = await client.PostAsJsonAsync("/api/portfolios", new
        {
            name = "real",
            driftTolerancePct = 5.0m,
            allocations = new[] { new { ticker = "AAPL", weight = 1.0 } },
        });

        res.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task TheRootServesThePage()
    {
        var res = await _client.GetAsync("/");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Content.Headers.ContentType!.MediaType.Should().Be("text/html");

        var image = Regex.Match(await res.Content.ReadAsStringAsync(),
            "<meta property=\"og:image\" content=\"https://rebalancer\\.coreystevens\\.dev(/[^\"]+)\">");
        image.Success.Should().BeTrue("a shared link has no picture without an absolute og:image");
        var preview = await _client.GetAsync(image.Groups[1].Value);
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        preview.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        // Width and height sit at fixed offsets in a PNG's first chunk.
        var png = await preview.Content.ReadAsByteArrayAsync();
        BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)).Should().Be(1200);
        BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)).Should().Be(630);
    }

    [Fact]
    public async Task ThePageDrivesTheRoutesThatExist()
    {
        // The page reads these field names off the responses. A rename on
        // either side empties a column with nothing failing.
        var body = await _client.GetStringAsync("/");

        body.Should().Contain("/api/demo/session");
        body.Should().Contain("/api/demo/prices");
        body.Should().Contain("/drift");
        body.Should().Contain("/rebalance");

        foreach (var field in new[] { "totalPortfolioValue", "positions", "targetWeight",
                                      "actualWeight", "driftPct", "isOutOfBand", "marketValue",
                                      "orders", "estimatedValue", "driftTolerancePct" })
        {
            body.Should().Contain(field, $"the page reads {field}");
        }
    }

    [Fact]
    public async Task DemoSessionsAreCappedSoTheTableCannotBeFilled()
    {
        // An anonymous route that writes rows is an invitation. Asserting that
        // six requests make at most six portfolios would pass with no cap at
        // all, so this stands up a factory with the cap set to three and
        // watches the fourth be refused.
        using var capped = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host =>
            {
                host.ConfigureServices(services =>
                {
                    var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<AppDbContext>));
                    if (descriptor != null) services.Remove(descriptor);
                    services.AddDbContext<AppDbContext>(opts => opts.UseNpgsql(_postgres.GetConnectionString()));
                });
                host.UseSetting("JWT_SECRET", TestJwt.Secret);
                host.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
                host.UseSetting("DEMO_SESSION_CAP", "3");
            });

        using var scope = capped.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var alreadyThere = await db.Portfolios.CountAsync(p => p.UserId.StartsWith("demo-"));

        var client = capped.CreateClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            statuses.Add((await client.PostAsync("/api/demo/session", null)).StatusCode);
        }

        var created = await db.Portfolios.CountAsync(p => p.UserId.StartsWith("demo-")) - alreadyThere;
        created.Should().BeLessThan(5, "the cap has to actually stop something");
        statuses.Should().Contain(s => s != HttpStatusCode.Created,
            "past the cap the route refuses rather than growing the table");
    }

    [Fact]
    public async Task AFullCapRecoversOnceSessionsExpire()
    {
        // The cap used to latch. Once 500 distinct demo users existed the route
        // refused for everyone until rows were cleared by hand, which its own error
        // message says a visitor cannot trigger, so a short script could take the
        // live demo offline indefinitely. Reaping expired rows before counting makes
        // it a rolling window. Asserting only that a refusal happens would pass with
        // a latch too, so this fills the cap, ages the rows past the token lifetime,
        // and watches the next request succeed.
        using var capped = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host =>
            {
                host.ConfigureServices(services =>
                {
                    var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<AppDbContext>));
                    if (descriptor != null) services.Remove(descriptor);
                    services.AddDbContext<AppDbContext>(opts => opts.UseNpgsql(_postgres.GetConnectionString()));
                });
                host.UseSetting("JWT_SECRET", TestJwt.Secret);
                host.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
                host.UseSetting("DEMO_SESSION_CAP", "1");
            });

        using var scope = capped.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Start from an empty demo pool so the cap of 1 means what it says.
        db.Portfolios.RemoveRange(await db.Portfolios.Where(p => p.UserId.StartsWith("demo-")).ToListAsync());
        await db.SaveChangesAsync();

        var client = capped.CreateClient();
        (await client.PostAsync("/api/demo/session", null)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsync("/api/demo/session", null)).StatusCode.Should()
            .NotBe(HttpStatusCode.Created, "the cap is full");

        // Age every demo row past the token lifetime, which is what a visitor
        // walking away does. CreatedAt has no public setter and should not get one
        // for a test's convenience, so this writes through EF's change tracker to
        // the backing field instead of widening the domain.
        foreach (var p in await db.Portfolios.Where(x => x.UserId.StartsWith("demo-")).ToListAsync())
        {
            db.Entry(p).Property(x => x.CreatedAt).CurrentValue = DateTimeOffset.UtcNow.AddHours(-3);
        }
        await db.SaveChangesAsync();

        (await client.PostAsync("/api/demo/session", null)).StatusCode.Should()
            .Be(HttpStatusCode.Created, "an expired session must not hold the cap against the next visitor");
    }
}
