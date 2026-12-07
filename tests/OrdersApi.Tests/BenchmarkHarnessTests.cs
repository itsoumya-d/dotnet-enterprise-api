using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OrdersApi.Tests;

public class BenchmarkHarnessTests : IDisposable
{
    private readonly OrdersApiFactory _factory = new();
    private readonly HttpClient _client;

    public BenchmarkHarnessTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task FixedBenchmarkWorkload_CompletesAllEndpointsUnderBudget()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        Assert.True(File.Exists(Path.Combine(repoRoot, "bench", "run_bench.py")));

        var auth = new AuthenticationHeaderValue("Bearer", "dev-token");
        using var consentReq = new HttpRequestMessage(HttpMethod.Post, "/openbanking/v1/consents")
        {
            Content = JsonContent.Create(new { accountId = "customer_demo", permissions = new[] { "ReadAccounts", "WritePayments" } })
        };
        consentReq.Headers.Authorization = auth;
        var consentResp = await _client.SendAsync(consentReq);
        Assert.Equal(HttpStatusCode.Created, consentResp.StatusCode);
        var consentJson = await consentResp.Content.ReadFromJsonAsync<JsonElement>();
        var consentId = consentJson.GetProperty("id").GetString();

        var sw = Stopwatch.StartNew();
        const int runs = 10;
        for (var i = 0; i < runs; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/healthz")).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await _client.PostAsJsonAsync("/api/orders",
                new { customerName = "BenchCo", items = new[] { new { productName = "Node", quantity = 1, unitPrice = 10.0m } } })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await _client.PostAsJsonAsync("/api/countryrules/evaluate",
                new { countryCode = "at", netAmount = 100.0m, uidNumber = "ATU12345678" })).StatusCode);

            using var payReq = new HttpRequestMessage(HttpMethod.Post, "/openbanking/v1/payments")
            {
                Content = JsonContent.Create(new { consentId, accountId = "customer_demo", amountCents = 10, currency = "USD" })
            };
            payReq.Headers.Authorization = auth;
            payReq.Headers.Add("Idempotency-Key", $"xunit-bench-{i}");
            Assert.Equal(HttpStatusCode.Created, (await _client.SendAsync(payReq)).StatusCode);
        }
        sw.Stop();
        Assert.True(sw.Elapsed.TotalSeconds < 10.0, $"Expected 40 endpoint calls < 10s, took {sw.Elapsed.TotalSeconds:F2}s");
    }
}
