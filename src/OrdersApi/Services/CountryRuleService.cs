using System.Text.Json;
using OrdersApi.Models;

namespace OrdersApi.Services;

public interface ICountryRuleService
{
    CountryRulePack GetPack(string countryCode);
    RuleEvaluationResult EvaluateOrder(string countryCode, decimal netAmount, string? uidNumber = null);
    RuleEvaluationResult EvaluateOrder(string countryCode, decimal netAmount, string? uidNumber, string? regionCode);
    IReadOnlyList<string> GetSupportedCountries();
}

public class CountryRuleService : ICountryRuleService
{
    private static readonly string[] Supported = ["global", "at", "ca", "sg", "nz", "de"];
    private readonly string _packsRoot;

    public CountryRuleService()
    {
        _packsRoot = ResolvePacksDirectory();
    }

    public IReadOnlyList<string> GetSupportedCountries() => Supported;

    public CountryRulePack GetPack(string countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            throw new ArgumentException("Country code cannot be empty.", nameof(countryCode));
        }

        var normalized = countryCode.Trim().ToLowerInvariant();
        if (!Supported.Contains(normalized))
        {
            throw new ArgumentException(
                $"Unsupported country code '{countryCode}'. Supported codes are: {string.Join(", ", Supported)}",
                nameof(countryCode)
            );
        }

        var filePath = Path.Combine(_packsRoot, normalized, "rules.json");
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Rule pack file not found for country '{normalized}' at {filePath}");
        }

        var json = File.ReadAllText(filePath);
        var rules = JsonSerializer.Deserialize<List<RuleItem>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? new List<RuleItem>();

        return new CountryRulePack(normalized, rules);
    }

    public RuleEvaluationResult EvaluateOrder(string countryCode, decimal netAmount, string? uidNumber = null)
        => EvaluateOrder(countryCode, netAmount, uidNumber, regionCode: null);

    public RuleEvaluationResult EvaluateOrder(string countryCode, decimal netAmount, string? uidNumber, string? regionCode)
    {
        var pack = GetPack(countryCode);
        decimal taxRate = 0m;
        decimal? smallInvoiceExclusiveMax = null;
        decimal? taxIdRequiredInclusiveMin = null;
        decimal? simplifiedInvoiceMaxSgd = null;
        decimal? taxableSupplyLowValueMaxNzd = null;
        bool requireTaxId = false;
        string currency = "EUR";
        var provincialRates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var appliedRules = new List<string>();
        var violations = new List<string>();

        foreach (var rule in pack.Rules)
        {
            appliedRules.Add(rule.Id);
            if (TryReadDecimal(rule.Values, "standard_rate", out var rate))
                taxRate = rate;

            if (rule.Values.TryGetValue("currency", out var curObj) && curObj != null)
                currency = curObj.ToString() ?? currency;

            if (TryReadDecimal(rule.Values, "small_invoice_max_eur", out var atThresh))
                smallInvoiceExclusiveMax = atThresh;

            if (TryReadDecimal(rule.Values, "require_tax_id_at_or_above_gross", out var caThresh))
                taxIdRequiredInclusiveMin = caThresh;

            if (TryReadDecimal(rule.Values, "simplified_invoice_max_sgd", out var sgThresh))
                simplifiedInvoiceMaxSgd = sgThresh;

            if (TryReadDecimal(rule.Values, "taxable_supply_low_value_max_nzd", out var nzThresh))
                taxableSupplyLowValueMaxNzd = nzThresh;

            if (TryReadBool(rule.Values, "require_uid", out var reqUid))
                requireTaxId = reqUid;

            if (TryReadBool(rule.Values, "require_tax_id", out var reqCaTaxId))
                requireTaxId = reqCaTaxId;

            if (rule.Values.TryGetValue("provincial_hst_rates", out var regionObj) && regionObj is JsonElement je && je.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in je.EnumerateObject())
                {
                    if (prop.Value.TryGetDecimal(out var regRate))
                        provincialRates[prop.Name.ToUpperInvariant()] = regRate;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(regionCode))
        {
            var normalizedRegion = regionCode.Trim().ToUpperInvariant();
            if (provincialRates.Count == 0 || !provincialRates.TryGetValue(normalizedRegion, out taxRate))
            {
                throw new ArgumentException(
                    $"Unsupported region code '{regionCode}' for country '{pack.CountryCode}'.",
                    nameof(regionCode)
                );
            }
        }

        var taxAmount = Math.Round(netAmount * taxRate, 2);
        var grossAmount = netAmount + taxAmount;

        if (requireTaxId && string.IsNullOrWhiteSpace(uidNumber))
        {
            if (smallInvoiceExclusiveMax.HasValue && grossAmount > smallInvoiceExclusiveMax.Value)
            {
                if (string.Equals(pack.CountryCode, "de", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"Gross order amount {currency} {grossAmount:F2} exceeds small-invoice threshold {currency} {smallInvoiceExclusiveMax.Value:F2} pursuant to UStDV § 33 / UStG § 14; German Steuernummer or USt-IdNr. is required.");
                }
                else
                {
                    violations.Add($"Gross order amount {currency} {grossAmount:F2} exceeds small-invoice threshold {currency} {smallInvoiceExclusiveMax.Value:F2} pursuant to UStG 1994 § 11; Austrian UID number is required.");
                }
            }
            else if (taxIdRequiredInclusiveMin.HasValue && grossAmount >= taxIdRequiredInclusiveMin.Value)
            {
                violations.Add($"Gross order amount {currency} {grossAmount:F2} meets or exceeds CRA documentary threshold {currency} {taxIdRequiredInclusiveMin.Value:F2}; supplier GST/HST registration number is required.");
            }
            else if (simplifiedInvoiceMaxSgd.HasValue)
            {
                var docType = grossAmount > simplifiedInvoiceMaxSgd.Value
                    ? $"full Tax Invoice (gross {currency} {grossAmount:F2} exceeds simplified-invoice limit {currency} {simplifiedInvoiceMaxSgd.Value:F2})"
                    : "Simplified Tax Invoice";
                violations.Add($"Supplier GST registration number is required on a Singapore IRAS {docType}.");
            }
            else if (taxableSupplyLowValueMaxNzd.HasValue && grossAmount > taxableSupplyLowValueMaxNzd.Value)
            {
                violations.Add($"Gross order amount {currency} {grossAmount:F2} exceeds taxable supply threshold {currency} {taxableSupplyLowValueMaxNzd.Value:F2}; seller GST registration number is required per Inland Revenue NZ.");
            }
        }

        var isCompliant = violations.Count == 0;
        return new RuleEvaluationResult(
            isCompliant,
            pack.CountryCode,
            netAmount,
            taxRate,
            taxAmount,
            grossAmount,
            appliedRules,
            violations
        );
    }

    private static bool TryReadDecimal(Dictionary<string, object> values, string key, out decimal result)
    {
        result = 0m;
        if (!values.TryGetValue(key, out var raw) || raw == null)
            return false;
        if (raw is JsonElement je && je.TryGetDecimal(out var d))
        {
            result = d;
            return true;
        }
        return decimal.TryParse(raw.ToString(), out result);
    }

    private static bool TryReadBool(Dictionary<string, object> values, string key, out bool result)
    {
        result = false;
        if (!values.TryGetValue(key, out var raw) || raw == null)
            return false;
        if (raw is JsonElement je && (je.ValueKind == JsonValueKind.True || je.ValueKind == JsonValueKind.False))
        {
            result = je.GetBoolean();
            return true;
        }
        return bool.TryParse(raw.ToString(), out result);
    }

    private static string ResolvePacksDirectory()
    {
        var current = new DirectoryInfo(Directory.GetCurrentDirectory());
        for (int i = 0; i < 5 && current != null; i++)
        {
            var candidate = Path.Combine(current.FullName, "packs");
            if (Directory.Exists(candidate))
                return candidate;
            current = current.Parent;
        }

        var baseDir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 6 && baseDir != null; i++)
        {
            var candidate = Path.Combine(baseDir.FullName, "packs");
            if (Directory.Exists(candidate))
                return candidate;
            baseDir = baseDir.Parent;
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "packs");
    }
}
