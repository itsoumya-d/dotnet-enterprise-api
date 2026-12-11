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

    [Fact]
    public void Test_CountryPack_Singapore_StandardGst_9PercentExample()
    {
        // Authority: Inland Revenue Authority of Singapore (IRAS) — $100.00 excl. GST + 9% GST = $109.00 incl. GST
        // Source: https://www.iras.gov.sg/taxes/goods-services-tax-(gst)/basics-of-gst/current-gst-rates
        // Source: https://www.iras.gov.sg/taxes/goods-services-tax-(gst)/basics-of-gst/invoicing-price-display-and-record-keeping/invoicing-customers
        var result = _service.EvaluateOrder("sg", 100.00m, "123456789A");

        Assert.True(result.IsCompliant);
        Assert.Equal("sg", result.CountryCode);
        Assert.Equal(0.09m, result.TaxRate);
        Assert.Equal(9.00m, result.TaxAmount);
        Assert.Equal(109.00m, result.GrossAmount);
        Assert.Contains("SG-IRAS-GST-STANDARD-RATE", result.AppliedRules);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Singapore_SubtotalMethod_3PensExample()
    {
        // Authority: Inland Revenue Authority of Singapore (IRAS) — Subtotal method: 3 pens x $1.28 = $3.84 -> 9% GST $0.35 -> $4.19
        // Source: https://www.iras.gov.sg/taxes/goods-services-tax-(gst)/basics-of-gst/invoicing-price-display-and-record-keeping/invoicing-customers
        var result = _service.EvaluateOrder("sg", 3.84m, "M21234567K");

        Assert.True(result.IsCompliant);
        Assert.Equal(0.09m, result.TaxRate);
        Assert.Equal(0.35m, result.TaxAmount);
        Assert.Equal(4.19m, result.GrossAmount);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Singapore_InvoiceOver1000_RejectsMissingGstRegNumber()
    {
        // Authority: Inland Revenue Authority of Singapore (IRAS) — Full Tax Invoice required above SGD 1,000 incl. GST with supplier GST reg no.
        // Source: https://www.iras.gov.sg/taxes/goods-services-tax-(gst)/basics-of-gst/invoicing-price-display-and-record-keeping/invoicing-customers
        var result = _service.EvaluateOrder("sg", 1000.00m, uidNumber: null);

        Assert.False(result.IsCompliant);
        Assert.Equal(90.00m, result.TaxAmount);
        Assert.Equal(1090.00m, result.GrossAmount);
        Assert.Single(result.Violations);
        Assert.Contains("SGD 1000.00", result.Violations[0]);
    }

    [Fact]
    public void Test_CountryPack_Singapore_RegistrationThresholdAndInvariants()
    {
        // Authority: Inland Revenue Authority of Singapore (IRAS) — Compulsory GST registration > SGD 1,000,000 taxable turnover
        // Source: https://www.iras.gov.sg/taxes/goods-services-tax-(gst)/gst-registration-deregistration/do-i-need-to-register-for-gst
        var pack = _service.GetPack("sg");
        var regRule = pack.Rules.Single(r => r.Id == "SG-IRAS-GST-REGISTRATION-THRESHOLD");
        Assert.Equal(1000000.0, double.Parse(regRule.Values["compulsory_registration_threshold_sgd"].ToString()!));

        // 100 deterministic operations verify Net + Tax == Gross invariant and evaluation idempotency
        var rng = new Random(20261203);
        for (int i = 0; i < 100; i++)
        {
            var net = Math.Round((decimal)(rng.Next(100, 200000)) / 100m, 2);
            var first = _service.EvaluateOrder("sg", net, "123456789A");
            var second = _service.EvaluateOrder("sg", net, "123456789A");
            Assert.Equal(first.NetAmount + first.TaxAmount, first.GrossAmount);
            Assert.Equal(first.TaxAmount, second.TaxAmount);
            Assert.Equal(first.GrossAmount, second.GrossAmount);
        }
    }

    [Fact]
    public async Task Test_CountryPack_HttpEndpoint_EvaluateOrder_Singapore()
    {
        // Authority: Inland Revenue Authority of Singapore (IRAS)
        // Source: https://www.iras.gov.sg/taxes/goods-services-tax-(gst)/basics-of-gst/current-gst-rates
        var request = new OrderComplianceRequest("sg", 100.0m, "123456789A", "SGD");
        var response = await _client.PostAsJsonAsync("/api/countryrules/evaluate", request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<RuleEvaluationResult>();
        Assert.NotNull(result);
        Assert.True(result.IsCompliant);
        Assert.Equal("sg", result.CountryCode);
        Assert.Equal(109.00m, result.GrossAmount);
    }

    [Fact]
    public void Test_CountryPack_NewZealand_StandardGst_15PercentExample()
    {
        // Authority: Inland Revenue (Te Tari Taake) — $100 plus GST (15%) for a total of $115
        // Source: https://www.ird.govt.nz/gst/charging-gst
        var result = _service.EvaluateOrder("nz", 100.00m, "123-456-789");

        Assert.True(result.IsCompliant);
        Assert.Equal("nz", result.CountryCode);
        Assert.Equal(0.15m, result.TaxRate);
        Assert.Equal(15.00m, result.TaxAmount);
        Assert.Equal(115.00m, result.GrossAmount);
        Assert.Contains("NZ-IRD-GST-STANDARD-RATE", result.AppliedRules);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_NewZealand_TaxableSupply_UnderVsOver200()
    {
        // Authority: Inland Revenue (Te Tari Taake) — Seller GST number not required for supplies <= NZD 200.00, required above NZD 200.00
        // Source: https://www.ird.govt.nz/gst/tax-invoices-for-gst/how-taxable-supply-information-for-gst-works
        var atBoundary = _service.EvaluateOrder("nz", 173.91m, uidNumber: null);
        Assert.True(atBoundary.IsCompliant);
        Assert.Equal(26.09m, atBoundary.TaxAmount);
        Assert.Equal(200.00m, atBoundary.GrossAmount);
        Assert.Empty(atBoundary.Violations);

        var over = _service.EvaluateOrder("nz", 200.00m, uidNumber: null);
        Assert.False(over.IsCompliant);
        Assert.Equal(30.00m, over.TaxAmount);
        Assert.Equal(230.00m, over.GrossAmount);
        Assert.Single(over.Violations);
        Assert.Contains("NZD 200.00", over.Violations[0]);
    }

    [Fact]
    public void Test_CountryPack_NewZealand_RegistrationThresholdAndInvariants()
    {
        // Authority: Inland Revenue (Te Tari Taake) — Compulsory GST registration at NZD 60,000 annual taxable activity turnover
        // Source: https://www.ird.govt.nz/gst/registering-for-gst
        var pack = _service.GetPack("nz");
        var regRule = pack.Rules.Single(r => r.Id == "NZ-IRD-GST-REGISTRATION-THRESHOLD");
        Assert.Equal(60000.0, double.Parse(regRule.Values["compulsory_registration_threshold_nzd"].ToString()!));

        var rng = new Random(20261205);
        for (int i = 0; i < 100; i++)
        {
            var net = Math.Round((decimal)(rng.Next(100, 200000)) / 100m, 2);
            var first = _service.EvaluateOrder("nz", net, "123-456-789");
            var second = _service.EvaluateOrder("nz", net, "123-456-789");
            Assert.Equal(first.NetAmount + first.TaxAmount, first.GrossAmount);
            Assert.Equal(first.TaxAmount, second.TaxAmount);
            Assert.Equal(first.GrossAmount, second.GrossAmount);
        }
    }

    [Fact]
    public void Test_CountryPack_NewZealand_CountryChosenNeverAssumed()
    {
        // Authority: Inland Revenue (Te Tari Taake)
        // Source: https://www.ird.govt.nz/gst/charging-gst
        var ex = Assert.Throws<ArgumentException>(() => _service.EvaluateOrder("nz", 100.00m, "123-456-789", "XX"));
        Assert.Contains("Unsupported region code 'XX'", ex.Message);

        var globalResult = _service.EvaluateOrder("global", 100.00m, null);
        Assert.Equal(0.0m, globalResult.TaxRate);
        Assert.Equal(100.00m, globalResult.GrossAmount);
    }

    [Fact]
    public async Task Test_CountryPack_HttpEndpoint_EvaluateOrder_NewZealand()
    {
        // Authority: Inland Revenue (Te Tari Taake)
        // Source: https://www.ird.govt.nz/gst/charging-gst
        var request = new OrderComplianceRequest("nz", 100.0m, "123-456-789", "NZD");
        var response = await _client.PostAsJsonAsync("/api/countryrules/evaluate", request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<RuleEvaluationResult>();
        Assert.NotNull(result);
        Assert.True(result.IsCompliant);
        Assert.Equal("nz", result.CountryCode);
        Assert.Equal(115.00m, result.GrossAmount);
    }

    [Fact]
    public void Test_CountryPack_Germany_StandardVat_Calculates19Percent()
    {
        // Authority: Bundesministerium der Justiz (UStG § 12 Abs. 1 - 19% standard rate)
        // Source: https://www.gesetze-im-internet.de/ustg_1980/__12.html
        var result = _service.EvaluateOrder("de", 100.0m, "DE123456789");

        Assert.True(result.IsCompliant);
        Assert.Equal("de", result.CountryCode);
        Assert.Equal(0.19m, result.TaxRate);
        Assert.Equal(19.00m, result.TaxAmount);
        Assert.Equal(119.00m, result.GrossAmount);
        Assert.Contains("DE-USTG-1980-VAT-STANDARD", result.AppliedRules);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Germany_SmallInvoice250Boundary_PermitsWithoutUid()
    {
        // Authority: Bundesministerium der Justiz (UStDV § 33 Rechnungen über Kleinbeträge <= EUR 250.00 gross)
        // Source: https://www.gesetze-im-internet.de/ustdv_1980/__33.html
        // Net 210.08 + 19% VAT (39.92) = EUR 250.00 gross (<= EUR 250.00 threshold)
        var result = _service.EvaluateOrder("de", 210.08m, uidNumber: null);

        Assert.True(result.IsCompliant);
        Assert.Equal(39.92m, result.TaxAmount);
        Assert.Equal(250.00m, result.GrossAmount);
        Assert.Empty(result.Violations);
    }

    [Fact]
    public void Test_CountryPack_Germany_InvoiceOver250_RejectsMissingUid()
    {
        // Authority: Bundesministerium der Justiz (UStG § 14 / UStDV § 33 > EUR 250.00 gross)
        // Sources: https://www.gesetze-im-internet.de/ustdv_1980/__33.html and https://www.gesetze-im-internet.de/ustg_1980/__14.html
        // Net 220.00 + 19% VAT (41.80) = EUR 261.80 gross (> EUR 250.00 threshold)
        var result = _service.EvaluateOrder("de", 220.00m, uidNumber: null);

        Assert.False(result.IsCompliant);
        Assert.Equal(261.80m, result.GrossAmount);
        Assert.Single(result.Violations);
        Assert.Contains("EUR 250.00", result.Violations[0]);
        Assert.Contains("UStDV § 33", result.Violations[0]);
    }

    [Fact]
    public async Task Test_CountryPack_HttpEndpoint_EvaluateOrder_Germany()
    {
        // Authority: Bundesministerium der Justiz (UStG § 12 Abs. 1)
        // Source: https://www.gesetze-im-internet.de/ustg_1980/__12.html
        var request = new OrderComplianceRequest("de", 100.0m, "DE123456789");
        var response = await _client.PostAsJsonAsync("/api/countryrules/evaluate", request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<RuleEvaluationResult>();
        Assert.NotNull(result);
        Assert.True(result.IsCompliant);
        Assert.Equal("de", result.CountryCode);
        Assert.Equal(119.00m, result.GrossAmount);
    }
}
