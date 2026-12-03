using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PortfolioRebalancer.Api.Data;
using Testcontainers.PostgreSql;
using Xunit;

namespace PortfolioRebalancer.Tests.Api;

/// <summary>
/// The add-holding endpoint had one test, and it asserted a demo token is
/// refused. That returns 403 before the handler runs, so the code that
/// actually adds a holding had never executed: not the owner scoping on the
/// portfolio lookup, not the duplicate-ticker guard, not the success path.
/// </summary>
public class AddHoldingTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(host =>
            {
                host.ConfigureServices(services =>
                {
                    var descriptor = services.SingleOrDefault(
                        d => d.ServiceType == typeof(DbContextOptions<AppDbContext>));
                    if (descriptor != null) services.Remove(descriptor);

                    services.AddDbContext<AppDbContext>(opts =>
                        opts.UseNpgsql(_postgres.GetConnectionString()));
                });

                host.UseSetting("JWT_SECRET", TestJwt.Secret);
                host.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            });

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        _factory.Dispose();
        await _postgres.DisposeAsync();
    }

    private HttpClient ClientFor(string userId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestJwt.Generate(userId));
        return client;
    }

    private static async Task<Guid> CreatePortfolio(HttpClient client, string name = "Tech Heavy")
    {
        var res = await client.PostAsJsonAsync("/api/portfolios", new
        {
            name,
            driftTolerancePct = 5.0m,
            allocations = new[]
            {
                new { ticker = "AAPL", weight = 0.6 },
                new { ticker = "MSFT", weight = 0.4 },
            },
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("id").GetGuid();
    }

    private static object Lots(decimal shares = 10m, decimal cost = 150m, string on = "2024-01-15")
        => new[] { new { shares, costBasisPerShare = cost, purchasedAt = on } };

    [Fact]
    public async Task AddingAHoldingPersistsItAndSumsTheLots()
    {
        var client = ClientFor("owner-1");
        var portfolioId = await CreatePortfolio(client);

        var res = await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/holdings", new
        {
            ticker = "AAPL",
            lots = new[]
            {
                new { shares = 10m, costBasisPerShare = 150m, purchasedAt = "2024-01-15" },
                new { shares = 5m, costBasisPerShare = 180m, purchasedAt = "2024-06-01" },
            },
        });

        res.IsSuccessStatusCode.Should().BeTrue();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("holdingId").GetGuid().Should().NotBeEmpty();
        // TotalShares comes off the persisted lots, so a response that echoed
        // the request would pass while the lots went nowhere.
        body.GetProperty("totalShares").GetDecimal().Should().Be(15m);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Holdings.Include(h => h.Lots)
            .SingleAsync(h => h.PortfolioId == portfolioId);
        stored.Lots.Should().HaveCount(2);
    }

    [Fact]
    public async Task TheTickerIsStoredUppercased()
    {
        var client = ClientFor("owner-2");
        var portfolioId = await CreatePortfolio(client);

        var res = await client.PostAsJsonAsync(
            $"/api/portfolios/{portfolioId}/holdings", new { ticker = "aapl", lots = Lots() });

        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        // Holding.Create owns the normalisation, and the response reports what
        // was stored rather than what was sent.
        body.GetProperty("ticker").GetString().Should().Be("AAPL");
    }

    [Fact]
    public async Task AnotherUsersPortfolioIsNotFoundRatherThanForbidden()
    {
        var ownerPortfolio = await CreatePortfolio(ClientFor("owner-3"));
        var intruder = ClientFor("someone-else");

        var res = await intruder.PostAsJsonAsync(
            $"/api/portfolios/{ownerPortfolio}/holdings", new { ticker = "AAPL", lots = Lots() });

        // The lookup filters on UserId in the same query as the id, so a
        // portfolio belonging to someone else is indistinguishable from one
        // that does not exist. Dropping that filter would let any authenticated
        // caller write into any portfolio, and nothing else here would notice.
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Be("Portfolio not found.");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Holdings.CountAsync(h => h.PortfolioId == ownerPortfolio)).Should().Be(0);
    }

    [Fact]
    public async Task AnUnknownPortfolioIsRefused()
    {
        var client = ClientFor("owner-4");

        var res = await client.PostAsJsonAsync(
            $"/api/portfolios/{Guid.NewGuid()}/holdings", new { ticker = "AAPL", lots = Lots() });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ASecondHoldingForTheSameTickerIsRefused()
    {
        var client = ClientFor("owner-5");
        var portfolioId = await CreatePortfolio(client);

        var first = await client.PostAsJsonAsync(
            $"/api/portfolios/{portfolioId}/holdings", new { ticker = "AAPL", lots = Lots() });
        first.IsSuccessStatusCode.Should().BeTrue();

        var second = await client.PostAsJsonAsync(
            $"/api/portfolios/{portfolioId}/holdings", new { ticker = "AAPL", lots = Lots() });

        // Two holdings for one ticker make DriftCalculator's ToDictionary
        // throw, so this guard is the difference between a 400 that tells the
        // caller what to do and a 500 on every later drift request.
        second.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await second.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("error").GetString().Should().Contain("Add lots to it instead");
    }

    [Fact]
    public async Task TheDuplicateCheckComparesTheNormalisedTicker()
    {
        var client = ClientFor("owner-6");
        var portfolioId = await CreatePortfolio(client);

        await client.PostAsJsonAsync(
            $"/api/portfolios/{portfolioId}/holdings", new { ticker = "AAPL", lots = Lots() });

        var lower = await client.PostAsJsonAsync(
            $"/api/portfolios/{portfolioId}/holdings", new { ticker = "aapl", lots = Lots() });

        // Compared against Holding.Create's output rather than the raw input,
        // so "aapl" collides with "AAPL". Comparing the raw string would let a
        // caller create the exact duplicate the guard exists to stop.
        lower.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AHoldingWithNoLotsIsRefused()
    {
        var client = ClientFor("owner-7");
        var portfolioId = await CreatePortfolio(client);

        var res = await client.PostAsJsonAsync($"/api/portfolios/{portfolioId}/holdings", new
        {
            ticker = "AAPL",
            lots = Array.Empty<object>(),
        });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AHoldingWithABlankTickerIsRefused()
    {
        var client = ClientFor("owner-8");
        var portfolioId = await CreatePortfolio(client);

        var res = await client.PostAsJsonAsync(
            $"/api/portfolios/{portfolioId}/holdings", new { ticker = "   ", lots = Lots() });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
