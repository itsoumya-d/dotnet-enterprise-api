using System.Net;
using System.Net.Http.Json;
using OrdersApi.Models;
using OrdersApi.Services;
using Xunit;

namespace OrdersApi.Tests;

public class CountryPackTests : IDisposable
{
    private readonly OrdersApiFactory _factory = new();
    private readonly HttpClient _client;
    private readonly CountryRuleService _service = new();

    public CountryPackTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public void Test_CountryPack_Austria_StandardVat_Calculates20Percent()
    {
        // Authority: Bundesministerium für Finanzen (BMF)
        // Source: https://www.bmf.gv.at/themen/steuern/umsatzsteuer/steuersaetze.html
        var result = _service.EvaluateOrder("at", 100.0m, "ATU12345678");

        Assert.True(result.IsCompliant);
        Assert.Equal("at", result.CountryCode);
        Assert.Equal(0.20m, result.TaxRate);
        Assert.Equal(20.00m, result.TaxAmount);
        Assert.Equal(120.00m, result.GrossAmount);
        Assert.Contains("AT-USTG-1994-VAT-STANDARD", result.AppliedRules);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Austria_InvoiceOver400_RejectsMissingUid()
    {
        // Authority: Wirtschaftskammer Österreich (WKO) UStG 1994 § 11 Rechnungsmerkmale
        // Source: https://www.wko.at/steuern/rechnungsmerkmale-leitfaden
        // Net 350 + 20% VAT = 420 EUR gross (> 400 EUR threshold)
        var result = _service.EvaluateOrder("at", 350.0m, uidNumber: null);

        Assert.False(result.IsCompliant);
        Assert.Equal(420.00m, result.GrossAmount);
        Assert.Single(result.Violations);
        Assert.Contains("exceeds small-invoice threshold EUR 400.00", result.Violations[0]);
    }

    [Fact]
    public void Test_CountryPack_Austria_InvoiceUnder400_PermitsSmallInvoiceWithoutUid()
    {
        // Authority: Wirtschaftskammer Österreich (WKO) Kleinbetragsrechnungen bis 400 EUR
        // Source: https://www.wko.at/steuern/rechnungsmerkmale-leitfaden
        // Net 200 + 20% VAT = 240 EUR gross (<= 400 EUR threshold)
        var result = _service.EvaluateOrder("at", 200.0m, uidNumber: null);

        Assert.True(result.IsCompliant);
        Assert.Equal(240.00m, result.GrossAmount);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_UnknownCountry_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() => _service.GetPack("zz"));
        Assert.Contains("Unsupported country code 'zz'", ex.Message);
        Assert.Contains("global, at", ex.Message);
    }

    [Fact]
    public void Test_CountryPack_GlobalDefault_PreservesBaselineBehavior()
    {
        var result = _service.EvaluateOrder("global", 500.0m, uidNumber: null);

        Assert.True(result.IsCompliant);
        Assert.Equal("global", result.CountryCode);
        Assert.Equal(0.0m, result.TaxRate);
        Assert.Equal(0.0m, result.TaxAmount);
        Assert.Equal(500.0m, result.GrossAmount);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public async Task Test_CountryPack_HttpEndpoint_EvaluateOrder_Austria()
    {
        var request = new OrderComplianceRequest("at", 500.0m, "ATU99999999");
        var response = await _client.PostAsJsonAsync("/api/countryrules/evaluate", request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<RuleEvaluationResult>();
        Assert.NotNull(result);
        Assert.True(result.IsCompliant);
        Assert.Equal(600.00m, result.GrossAmount);
    }
}
