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

    [Fact]
    public void Test_CountryPack_Canada_FederalGst_ManitobaExample2()
    {
        // Authority: Canada Revenue Agency (CRA) - Example 2 Situation B ($1,000 laptop picked up in Manitoba -> 5% GST)
        // Source: https://www.canada.ca/en/revenue-agency/services/tax/businesses/topics/gst-hst-businesses/charge-collect-which-rate.html
        var result = _service.EvaluateOrder("ca", 1000.0m, "123456789RT0001", "MB");

        Assert.True(result.IsCompliant);
        Assert.Equal("ca", result.CountryCode);
        Assert.Equal(0.05m, result.TaxRate);
        Assert.Equal(50.00m, result.TaxAmount);
        Assert.Equal(1050.00m, result.GrossAmount);
        Assert.Contains("CA-ETA-GST-FEDERAL-RATE", result.AppliedRules);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Canada_OntarioHst_Example1()
    {
        // Authority: Canada Revenue Agency (CRA) - Example 1 (supply delivered in Ontario -> 13% HST)
        // Source: https://www.canada.ca/en/revenue-agency/services/tax/businesses/topics/gst-hst-businesses/charge-collect-which-rate.html
        var result = _service.EvaluateOrder("ca", 100.0m, "123456789RT0001", "ON");

        Assert.True(result.IsCompliant);
        Assert.Equal(0.13m, result.TaxRate);
        Assert.Equal(13.00m, result.TaxAmount);
        Assert.Equal(113.00m, result.GrossAmount);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Canada_NovaScotiaHst_Example2()
    {
        // Authority: Canada Revenue Agency (CRA) - Example 2 Situation A ($1,000 laptop delivered in Nova Scotia -> 14% HST effective April 1, 2025)
        // Source: https://www.canada.ca/en/revenue-agency/services/tax/businesses/topics/gst-hst-businesses/charge-collect-which-rate.html
        var result = _service.EvaluateOrder("ca", 1000.0m, "123456789RT0001", "NS");

        Assert.True(result.IsCompliant);
        Assert.Equal(0.14m, result.TaxRate);
        Assert.Equal(140.00m, result.TaxAmount);
        Assert.Equal(1140.00m, result.GrossAmount);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Canada_ItcThreshold_UnderVsAtOrAbove100()
    {
        // Authority: Canada Revenue Agency (CRA) - Input tax credit documentary requirements
        // Source: https://www.canada.ca/en/revenue-agency/services/tax/businesses/topics/gst-hst-businesses/calculate-prepare-report/input-tax-credit.html#dcmts_rqrd
        // Total sale under CAD 100 (90 + 5% GST = 94.50) does not require supplier GST/HST registration number
        var under = _service.EvaluateOrder("ca", 90.0m, uidNumber: null);
        Assert.True(under.IsCompliant);
        Assert.Equal(94.50m, under.GrossAmount);
        Assert.Empty(under.Violations);

        // Total sale of CAD 100 to 499.99 (100 + 5% GST = 105.00) requires supplier GST/HST registration number
        var over = _service.EvaluateOrder("ca", 100.0m, uidNumber: null);
        Assert.False(over.IsCompliant);
        Assert.Equal(105.00m, over.GrossAmount);
        Assert.Single(over.Violations);
        Assert.Contains("CAD 100.00", over.Violations[0]);
    }

    [Fact]
    public void Test_CountryPack_Canada_UnknownRegion_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() => _service.EvaluateOrder("ca", 100.0m, "123456789RT0001", "XX"));
        Assert.Contains("Unsupported region code 'XX'", ex.Message);
    }

    [Fact]
    public async Task Test_CountryPack_HttpEndpoint_EvaluateOrder_Canada()
    {
        // Authority: Canada Revenue Agency (CRA)
        // Source: https://www.canada.ca/en/revenue-agency/services/tax/businesses/topics/gst-hst-businesses/charge-collect-which-rate.html
        var request = new OrderComplianceRequest("ca", 1000.0m, "123456789RT0001", "CAD", "ON");
        var response = await _client.PostAsJsonAsync("/api/countryrules/evaluate", request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<RuleEvaluationResult>();
        Assert.NotNull(result);
        Assert.True(result.IsCompliant);
        Assert.Equal(1130.00m, result.GrossAmount);
    }
}
