using System.Text.Json.Serialization;

namespace OrdersApi.Models;

public record RuleItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("domain")] string Domain,
    [property: JsonPropertyName("what_it_decides")] string WhatItDecides,
    [property: JsonPropertyName("values")] Dictionary<string, object> Values,
    [property: JsonPropertyName("source_url")] string SourceUrl,
    [property: JsonPropertyName("checked_on")] string CheckedOn
);

public record CountryRulePack(
    string CountryCode,
    IReadOnlyList<RuleItem> Rules
);

public record OrderComplianceRequest(
    string CountryCode,
    decimal NetAmount,
    string? UidNumber = null,
    string? Currency = null,
    string? RegionCode = null
);

public record RuleEvaluationResult(
    bool IsCompliant,
    string CountryCode,
    decimal NetAmount,
    decimal TaxRate,
    decimal TaxAmount,
    decimal GrossAmount,
    IReadOnlyList<string> AppliedRules,
    IReadOnlyList<string> Violations
);
