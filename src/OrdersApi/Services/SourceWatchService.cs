using System.Text.Json;
using OrdersApi.Models;

namespace OrdersApi.Services;

public sealed record RuleWatchSettings(string Country, string? TimeZoneId);
public sealed record RuleFreshnessWarning(string Country, string RuleCheckedOn, string SourceLastChanged, string TimeZoneId, string Message);

public sealed class SourceWatchService
{
    private readonly string _watchLatestPath;
    private readonly ICountryRuleService _countryRules;

    public SourceWatchService(ICountryRuleService? countryRules = null, string? watchLatestPath = null)
    {
        _countryRules = countryRules ?? new CountryRuleService();
        _watchLatestPath = watchLatestPath ?? Path.Combine(ResolveRepoRoot(), "watch", "latest.json");
    }

    public static TimeZoneInfo ResolveTimeZone(string? configuredTimeZoneId)
    {
        if (string.IsNullOrWhiteSpace(configuredTimeZoneId))
            return TimeZoneInfo.Local;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(configuredTimeZoneId.Trim());
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.Local;
        }
    }

    public RuleFreshnessWarning? CheckFreshness(RuleWatchSettings settings)
    {
        var country = string.IsNullOrWhiteSpace(settings.Country) ? "global" : settings.Country.Trim().ToLowerInvariant();
        var tz = ResolveTimeZone(settings.TimeZoneId);
        if (!File.Exists(_watchLatestPath))
            return null;

        using var doc = JsonDocument.Parse(File.ReadAllText(_watchLatestPath));
        if (!doc.RootElement.TryGetProperty("countries", out var countries) || !countries.TryGetProperty(country, out var entry))
            return null;
        if (!entry.TryGetProperty("last_changed", out var changedEl))
            return null;

        var lastChangedRaw = changedEl.GetString();
        if (!DateOnly.TryParse(lastChangedRaw, out var sourceChangedDate))
            return null;

        CountryRulePack pack = _countryRules.GetPack(country);
        var oldestRuleDate = pack.Rules
            .Select(r => DateOnly.TryParse(r.CheckedOn, out var d) ? d : (DateOnly?)null)
            .Where(d => d.HasValue)
            .Select(d => d!.Value)
            .DefaultIfEmpty(DateOnly.MinValue)
            .Min();

        if (oldestRuleDate >= sourceChangedDate)
            return null;

        var changedId = entry.TryGetProperty("changed_id", out var idEl) ? idEl.GetString() : country;
        var msg = $"Rules for '{country}' (checked {oldestRuleDate:yyyy-MM-dd}) are older than source change '{changedId}' on {sourceChangedDate:yyyy-MM-dd} (tz: {tz.Id}). Review watch/{country}/{sourceChangedDate:yyyy-MM-dd}.json before updating.";
        return new RuleFreshnessWarning(country, oldestRuleDate.ToString("yyyy-MM-dd"), sourceChangedDate.ToString("yyyy-MM-dd"), tz.Id, msg);
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        for (var i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "sources.lock.json")))
                return dir.FullName;
        return Directory.GetCurrentDirectory();
    }
}
