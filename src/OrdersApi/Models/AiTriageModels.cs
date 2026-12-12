namespace OrdersApi.Models;

public enum TriageCategory
{
    RetryNow,
    FixPayload,
    ContactTenant,
    Escalate,
    ManualReview,
}

public sealed record AiTriageRequest(
    string EventId,
    string TenantId,
    string EventType,
    int AttemptCount,
    string LastError);

public sealed record AiTriageSuggestion(
    string EventId,
    TriageCategory Category,
    double Confidence,
    string Rationale,
    string Source,
    long ModelLatencyMs);

public sealed record AiTriageBatchReport(
    int Requested,
    int Triaged,
    int Fallback,
    int Rejected,
    IReadOnlyList<AiTriageSuggestion> Suggestions);
