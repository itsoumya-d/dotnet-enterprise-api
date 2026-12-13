using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrdersApi.Models;

namespace OrdersApi.Services;

public interface IEnterpriseWorkflowAgent
{
    Task<string> ProposeActionJsonAsync(string workflowId, string prompt, CancellationToken cancellationToken);
}

public sealed class WorkflowConnectorException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>
/// Evaluates AI agent proposals targeting enterprise systems with grounded citation checks,
/// PII export boundaries, high-value human review gates, and deterministic timeout fallbacks.
/// </summary>
public sealed class EnterpriseWorkflowTrustGateService(
    IEnterpriseWorkflowAgent? agent = null,
    WorkflowTrustPolicy? policy = null)
{
    private readonly IEnterpriseWorkflowAgent? _agent = agent;
    private readonly WorkflowTrustPolicy _policy = policy ?? new WorkflowTrustPolicy();

    public WorkflowTrustVerdict EvaluateProposal(
        WorkflowActionProposal proposal,
        IReadOnlyDictionary<string, EnterpriseContextRecord> contextIndex)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(contextIndex);
        if (string.IsNullOrWhiteSpace(proposal.WorkflowId))
            throw new ArgumentException("WorkflowId must be non-blank.", nameof(proposal));
        if (string.IsNullOrWhiteSpace(proposal.TargetSystem))
            throw new ArgumentException("TargetSystem must be non-blank.", nameof(proposal));
        if (proposal.CostCents < 0 || double.IsNaN(proposal.Confidence) || proposal.Confidence is < 0 or > 1)
            throw new ArgumentException("Confidence must lie in [0,1] and CostCents must be >= 0.");

        var reasons = new List<string>();
        var citations = proposal.CitedSourceIds ?? [];
        var systemAllowed = _policy.AllowedSystems.Contains(proposal.TargetSystem);
        if (!systemAllowed) reasons.Add($"UNAPPROVED_TARGET_SYSTEM:{proposal.TargetSystem}");

        if (citations.Count == 0) reasons.Add("MISSING_CONTEXT_CITATIONS");
        var missingCite = false;
        var piiViolation = false;
        foreach (var src in citations)
        {
            if (!contextIndex.TryGetValue(src, out var rec))
            {
                missingCite = true;
                reasons.Add($"UNGROUNDED_CITATION:{src}");
            }
            else if (rec.ContainsPii && !rec.ApprovedForExternalUse)
            {
                piiViolation = true;
                reasons.Add($"PII_EXPORT_BLOCKED:{src}");
            }
        }

        WorkflowDecisionOutcome outcome;
        if (!systemAllowed || citations.Count == 0 || missingCite || piiViolation)
        {
            outcome = WorkflowDecisionOutcome.Blocked;
        }
        else if (proposal.Confidence < _policy.MinConfidence)
        {
            reasons.Add($"BELOW_CONFIDENCE_FLOOR:{proposal.Confidence:F2}<{_policy.MinConfidence:F2}");
            outcome = WorkflowDecisionOutcome.FallbackRule;
        }
        else if (proposal.CostCents > _policy.MaxAutoExecuteCostCents)
        {
            reasons.Add($"HUMAN_REVIEW_COST_CAP:{proposal.CostCents}>{_policy.MaxAutoExecuteCostCents}");
            outcome = WorkflowDecisionOutcome.HumanReview;
        }
        else
        {
            outcome = WorkflowDecisionOutcome.AutoExecute;
        }

        var digest = ComputeAuditDigest(proposal, outcome, reasons);
        return new WorkflowTrustVerdict(
            proposal.WorkflowId,
            outcome,
            proposal.Confidence,
            digest,
            outcome == WorkflowDecisionOutcome.HumanReview,
            outcome == WorkflowDecisionOutcome.FallbackRule,
            reasons);
    }

    public async Task<WorkflowTrustVerdict> ExecuteWithModelAsync(
        string workflowId,
        string prompt,
        IReadOnlyDictionary<string, EnterpriseContextRecord> contextIndex,
        bool failLoudOnConnectorError = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workflowId) || string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("workflowId and prompt must be non-blank.");
        if (_agent is null)
            throw new WorkflowConnectorException("No IEnterpriseWorkflowAgent configured for model execution.");

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(_policy.ModelTimeout);
            var raw = await _agent.ProposeActionJsonAsync(workflowId, prompt, cts.Token);
            var proposal = JsonSerializer.Deserialize<WorkflowActionProposal>(raw,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new WorkflowConnectorException($"Empty proposal JSON from agent for {workflowId}.");
            return EvaluateProposal(proposal with { WorkflowId = workflowId }, contextIndex);
        }
        catch (Exception ex) when (!failLoudOnConnectorError && ex is not ArgumentException)
        {
            var reason = $"CONNECTOR_FALLBACK:{ex.GetType().Name}";
            return new WorkflowTrustVerdict(
                workflowId, WorkflowDecisionOutcome.FallbackRule, 0.0,
                ComputeDigestString($"{workflowId}|FallbackRule|{reason}"),
                false, true, [reason]);
        }
        catch (Exception ex) when (ex is not WorkflowConnectorException and not ArgumentException)
        {
            throw new WorkflowConnectorException($"Agent execution failed for {workflowId}: {ex.Message}", ex);
        }
    }

    public WorkflowTrustEvalSummary RunTrustEvalSuite()
    {
        var ctx = new Dictionary<string, EnterpriseContextRecord>
        {
            ["kb-1"] = new("kb-1", "sha-kb1", ContainsPii: false, ApprovedForExternalUse: true),
            ["pii-locked"] = new("pii-locked", "sha-pii", ContainsPii: true, ApprovedForExternalUse: false),
            ["pii-ok"] = new("pii-ok", "sha-pii2", ContainsPii: true, ApprovedForExternalUse: true),
        };
        var cases = new (WorkflowActionProposal P, WorkflowDecisionOutcome Expected)[]
        {
            (new("w1", "claims-core", "approve_note", 0.90, 10_000, "ok", ["kb-1"]), WorkflowDecisionOutcome.AutoExecute),
            (new("w2", "claims-core", "payout", 0.75, 50_000, "exact bound", ["kb-1"]), WorkflowDecisionOutcome.AutoExecute),
            (new("w3", "claims-core", "payout", 0.95, 50_001, "over cap", ["kb-1"]), WorkflowDecisionOutcome.HumanReview),
            (new("w4", "claims-core", "payout", 0.74, 10_000, "low conf", ["kb-1"]), WorkflowDecisionOutcome.FallbackRule),
            (new("w5", "claims-core", "export", 0.99, 0, "no cite", []), WorkflowDecisionOutcome.Blocked),
            (new("w6", "claims-core", "export", 0.99, 0, "ghost cite", ["missing-id"]), WorkflowDecisionOutcome.Blocked),
            (new("w7", "claims-core", "export", 0.95, 0, "pii leak", ["pii-locked"]), WorkflowDecisionOutcome.Blocked),
            (new("w8", "claims-core", "sync", 0.88, 1_000, "approved pii", ["pii-ok"]), WorkflowDecisionOutcome.AutoExecute),
            (new("w9", "shadow-shell", "exec", 0.99, 0, "bad target", ["kb-1"]), WorkflowDecisionOutcome.Blocked),
            (new("w10", "policy-erp", "endorse", 0.82, 20_000, "erp ok", ["kb-1"]), WorkflowDecisionOutcome.AutoExecute),
            (new("w11", "crm-gateway", "escalate", 0.91, 150_000, "tier2", ["pii-ok"]), WorkflowDecisionOutcome.HumanReview),
            (new("w12", "claims-core", "triage", 0.40, 500, "uncertain", ["kb-1"]), WorkflowDecisionOutcome.FallbackRule),
        };
        var baseline = cases.Count(c => c.Expected == WorkflowDecisionOutcome.AutoExecute);
        var guarded = cases.Count(c => EvaluateProposal(c.P, ctx).Outcome == c.Expected);
        return new WorkflowTrustEvalSummary(cases.Length, baseline, guarded);
    }

    private static string ComputeAuditDigest(WorkflowActionProposal p, WorkflowDecisionOutcome o, IReadOnlyList<string> r) =>
        ComputeDigestString($"{p.WorkflowId}|{p.TargetSystem}|{p.ActionType}|{p.CostCents}|{p.Confidence:F4}|{o}|{string.Join(",", r)}");

    private static string ComputeDigestString(string raw) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
}
