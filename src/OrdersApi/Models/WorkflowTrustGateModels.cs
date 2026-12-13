namespace OrdersApi.Models;

public enum WorkflowDecisionOutcome
{
    AutoExecute,
    HumanReview,
    FallbackRule,
    Blocked,
}

public sealed record EnterpriseContextRecord(
    string SourceId,
    string ContentDigestSha256,
    bool ContainsPii,
    bool ApprovedForExternalUse);

public sealed record WorkflowActionProposal(
    string WorkflowId,
    string TargetSystem,
    string ActionType,
    double Confidence,
    long CostCents,
    string Rationale,
    IReadOnlyList<string> CitedSourceIds);

public sealed record WorkflowTrustPolicy
{
    public double MinConfidence { get; init; } = 0.75;
    public long MaxAutoExecuteCostCents { get; init; } = 50_000;
    public TimeSpan ModelTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public IReadOnlySet<string> AllowedSystems { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "claims-core", "policy-erp", "crm-gateway" };
}

public sealed record WorkflowTrustVerdict(
    string WorkflowId,
    WorkflowDecisionOutcome Outcome,
    double Confidence,
    string AuditDigestSha256,
    bool EscalatedToHuman,
    bool UsedFallback,
    IReadOnlyList<string> Reasons);

public sealed record WorkflowTrustEvalSummary(int TotalCases, int BaselinePassed, int GuardedPassed);
