using System.Text.Json;
using OrdersApi.Models;

namespace OrdersApi.Services;

public interface ICountryRuleService
{
    CountryRulePack GetPack(string countryCode);
    RuleEvaluationResult EvaluateOrder(string countryCode, decimal netAmount, string? uidNumber = null);
    IReadOnlyList<string> GetSupportedCountries();
}

public class CountryRuleService : ICountryRuleService
{
    private static readonly string[] Supported = ["global", "at"];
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
    {
        var pack = GetPack(countryCode);
        decimal taxRate = 0m;
        decimal smallInvoiceThreshold = 0m;
        bool requireUidAboveThreshold = false;
        var appliedRules = new List<string>();
        var violations = new List<string>();

        foreach (var rule in pack.Rules)
        {
            appliedRules.Add(rule.Id);
            if (rule.Values.TryGetValue("standard_rate", out var rVal))
            {
                if (rVal is JsonElement je && je.TryGetDecimal(out var d))
                    taxRate = d;
                else if (decimal.TryParse(rVal?.ToString(), out var parsedRate))
                    taxRate = parsedRate;
            }

            if (rule.Values.TryGetValue("small_invoice_max_eur", out var threshVal))
            {
                if (threshVal is JsonElement jethresh && jethresh.TryGetDecimal(out var t))
                    smallInvoiceThreshold = t;
                else if (decimal.TryParse(threshVal?.ToString(), out var parsedThresh))
                    smallInvoiceThreshold = parsedThresh;
            }

            if (rule.Values.TryGetValue("require_uid", out var uidReq))
            {
                if (uidReq is JsonElement jeuid && (jeuid.ValueKind == JsonValueKind.True || jeuid.ValueKind == JsonValueKind.False))
                    requireUidAboveThreshold = jeuid.GetBoolean();
                else if (bool.TryParse(uidReq?.ToString(), out var parsedUid))
                    requireUidAboveThreshold = parsedUid;
            }
        }

        var taxAmount = Math.Round(netAmount * taxRate, 2);
        var grossAmount = netAmount + taxAmount;

        if (requireUidAboveThreshold && grossAmount > smallInvoiceThreshold)
        {
            if (string.IsNullOrWhiteSpace(uidNumber))
            {
                violations.Add($"Gross order amount EUR {grossAmount:F2} exceeds small-invoice threshold EUR {smallInvoiceThreshold:F2} pursuant to UStG 1994 § 11; Austrian UID number is required.");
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
