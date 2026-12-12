using System.Diagnostics;
using System.Text.Json;
using OrdersApi.Models;

namespace OrdersApi.Services;

/// <summary>Injected AI model contract: one prompt in, one text answer out.</summary>
public interface IAiTriageModel
{
    Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken);
}

public sealed record AiTriageOptions
{
    public int MaxBatchSize { get; init; } = 20;
    public double MinConfidence { get; init; } = 0.6;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// AI-assisted triage of dead-lettered integration events.
///
/// One model call per event, bounded by <see cref="AiTriageOptions.Timeout"/>.
/// Model output is untrusted: it is parsed strictly and anything unusable
/// (bad JSON, unknown category, confidence outside 0..1, blank rationale)
/// is counted as rejected and downgraded to a deterministic fallback, so a
/// slow, broken or hallucinating model never blocks the batch and every
/// request gets exactly one suggestion.
/// </summary>
public sealed class AiTriageService(IAiTriageModel model, AiTriageOptions? options = null)
{
    private readonly IAiTriageModel _model = model;
    private readonly AiTriageOptions _options = options ?? new AiTriageOptions();

    private const int MaxRationaleLength = 500;

    public async Task<AiTriageBatchReport> TriageDeadLettersAsync(
        IReadOnlyList<AiTriageRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count > _options.MaxBatchSize)
        {
            throw new ArgumentException(
                $"Batch of {requests.Count} exceeds the limit of {_options.MaxBatchSize}. " +
                "Next: split the batch or raise AiTriageOptions.MaxBatchSize.");
        }
        foreach (var request in requests)
        {
            if (string.IsNullOrWhiteSpace(request.EventId))
            {
                throw new ArgumentException("EventId is required for every triage request. Next: pass the dead-letter event id.");
            }
            if (request.AttemptCount < 0)
            {
                throw new ArgumentException($"AttemptCount must be >= 0 (got {request.AttemptCount}). Next: pass the recorded attempt count.");
            }
        }

        var suggestions = new List<AiTriageSuggestion>(requests.Count);
        var triaged = 0;
        var fallback = 0;
        var rejected = 0;

        foreach (var request in requests)
        {
            var stopwatch = Stopwatch.StartNew();
            AiTriageSuggestion suggestion;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(_options.Timeout);
                var answer = await _model.CompleteAsync(Prompt(request), timeout.Token);
                stopwatch.Stop();
                suggestion = Interpret(request, answer, stopwatch.ElapsedMilliseconds, ref rejected);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                stopwatch.Stop();
                suggestion = Fallback(request, "model timed out", stopwatch.ElapsedMilliseconds);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                stopwatch.Stop();
                suggestion = Fallback(request, $"model failed: {error.Message}", stopwatch.ElapsedMilliseconds);
            }

            if (suggestion.Source == "model") triaged++;
            else fallback++;
            suggestions.Add(suggestion);
        }

        return new AiTriageBatchReport(requests.Count, triaged, fallback, rejected, suggestions);
    }

    private AiTriageSuggestion Interpret(AiTriageRequest request, string answer, long latencyMs, ref int rejected)
    {
        try
        {
            using var document = JsonDocument.Parse(answer);
            var root = document.RootElement;
            var categoryText = root.GetProperty("category").GetString();
            var confidence = root.GetProperty("confidence").GetDouble();
            var rationale = root.GetProperty("rationale").GetString();

            if (!Enum.TryParse<TriageCategory>(categoryText, ignoreCase: true, out var category)
                || !Enum.IsDefined(category)
                || !double.IsFinite(confidence) || confidence < 0 || confidence > 1
                || string.IsNullOrWhiteSpace(rationale))
            {
                rejected++;
                return RejectedFallback(request, "model answer failed validation", latencyMs);
            }

            var finalCategory = confidence < _options.MinConfidence ? TriageCategory.ManualReview : category;
            var finalRationale = confidence < _options.MinConfidence
                ? $"Low confidence ({confidence:0.00}) - needs a human. Model said: {Trim(rationale)}"
                : Trim(rationale);
            return new AiTriageSuggestion(request.EventId, finalCategory, confidence, finalRationale, "model", latencyMs);
        }
        catch (Exception)
        {
            rejected++;
            return RejectedFallback(request, "model answer was not valid JSON", latencyMs);
        }
    }

    // Rejected model output is never trusted for a category: a human reviews it.
    private static AiTriageSuggestion RejectedFallback(AiTriageRequest request, string reason, long latencyMs) =>
        new(request.EventId, TriageCategory.ManualReview, 0,
            Trim($"Fallback ({reason}) - needs a human. Next: review the event by hand."), "fallback", latencyMs);

    private static AiTriageSuggestion Fallback(AiTriageRequest request, string reason, long latencyMs)
    {
        var error = request.LastError ?? string.Empty;
        var category = error.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            ? TriageCategory.RetryNow
            : error.Contains("payload", StringComparison.OrdinalIgnoreCase) || error.Contains("json", StringComparison.OrdinalIgnoreCase) || error.Contains("schema", StringComparison.OrdinalIgnoreCase)
                ? TriageCategory.FixPayload
                : error.Contains("401", StringComparison.Ordinal) || error.Contains("403", StringComparison.Ordinal) || error.Contains("auth", StringComparison.OrdinalIgnoreCase)
                    ? TriageCategory.ContactTenant
                    : error.Contains("exhaust", StringComparison.OrdinalIgnoreCase) || error.Contains("dead letter", StringComparison.OrdinalIgnoreCase)
                        ? TriageCategory.Escalate
                        : TriageCategory.ManualReview;
        var rationale = Trim($"Fallback ({reason}) from last error '{error}'. Next: {NextStep(category)}.");
        return new AiTriageSuggestion(request.EventId, category, 0, rationale, "fallback", latencyMs);
    }

    private static string NextStep(TriageCategory category) => category switch
    {
        TriageCategory.RetryNow => "retry the event now",
        TriageCategory.FixPayload => "fix the tenant payload, then replay",
        TriageCategory.ContactTenant => "ask the tenant to rotate credentials",
        TriageCategory.Escalate => "escalate to the integration owner",
        _ => "review the event by hand",
    };

    private static string Trim(string text) =>
        text.Length <= MaxRationaleLength ? text : text[..(MaxRationaleLength - 3)] + "...";

    private static string Prompt(AiTriageRequest request) =>
        "You triage dead-lettered enterprise integration events. Answer with ONE strict JSON object " +
        "{\"category\": one of RetryNow|FixPayload|ContactTenant|Escalate|ManualReview, \"confidence\": 0..1, \"rationale\": short text}. " +
        $"Event: id={request.EventId} tenant={request.TenantId} type={request.EventType} attempts={request.AttemptCount} lastError={request.LastError}";
}
