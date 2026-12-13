using OrdersApi.Models;
using OrdersApi.Services;

namespace OrdersApi.Tests;

public sealed class EnterpriseWorkflowTrustGateTests
{
    private sealed class StubAgent(Func<string, CancellationToken, Task<string>> fn) : IEnterpriseWorkflowAgent
    {
        public Task<string> ProposeActionJsonAsync(string workflowId, string prompt, CancellationToken ct) => fn(workflowId, ct);
    }

    private static IReadOnlyDictionary<string, EnterpriseContextRecord> Context() => new Dictionary<string, EnterpriseContextRecord>
    {
        ["doc-1"] = new("doc-1", "sha-1", ContainsPii: false, ApprovedForExternalUse: true),
        ["pii-1"] = new("pii-1", "sha-2", ContainsPii: true, ApprovedForExternalUse: false),
    };

    [Fact]
    public void NormalCase_AllowsCompliantProposalWithGroundedCitation()
    {
        var gate = new EnterpriseWorkflowTrustGateService();
        var verdict = gate.EvaluateProposal(
            new("wf-ok", "claims-core", "sync_status", 0.88, 12_000, "verified state", ["doc-1"]), Context());

        Assert.Equal(WorkflowDecisionOutcome.AutoExecute, verdict.Outcome);
        Assert.False(verdict.EscalatedToHuman);
        Assert.False(verdict.UsedFallback);
        Assert.Equal(64, verdict.AuditDigestSha256.Length);
        Assert.Empty(verdict.Reasons);
    }

    [Fact]
    public void RejectsEmptyAndMalformedProposals()
    {
        var gate = new EnterpriseWorkflowTrustGateService();
        Assert.Throws<ArgumentException>(() => gate.EvaluateProposal(
            new("   ", "claims-core", "sync", 0.9, 100, "x", ["doc-1"]), Context()));
        Assert.Throws<ArgumentException>(() => gate.EvaluateProposal(
            new("wf-bad", "claims-core", "sync", 1.25, 100, "x", ["doc-1"]), Context()));
        Assert.Throws<ArgumentException>(() => gate.EvaluateProposal(
            new("wf-neg", "claims-core", "sync", 0.8, -1, "x", ["doc-1"]), Context()));
    }

    [Fact]
    public void EnforcesExactConfidenceAndCostBoundaries()
    {
        var gate = new EnterpriseWorkflowTrustGateService();
        var exact = gate.EvaluateProposal(
            new("wf-ex", "claims-core", "payout", 0.75, 50_000, "exact", ["doc-1"]), Context());
        Assert.Equal(WorkflowDecisionOutcome.AutoExecute, exact.Outcome);

        var overCost = gate.EvaluateProposal(
            new("wf-cap", "claims-core", "payout", 0.90, 50_001, "over cap", ["doc-1"]), Context());
        Assert.Equal(WorkflowDecisionOutcome.HumanReview, overCost.Outcome);
        Assert.True(overCost.EscalatedToHuman);

        var lowConf = gate.EvaluateProposal(
            new("wf-conf", "claims-core", "payout", 0.74, 1_000, "low conf", ["doc-1"]), Context());
        Assert.Equal(WorkflowDecisionOutcome.FallbackRule, lowConf.Outcome);
        Assert.True(lowConf.UsedFallback);
    }

    [Fact]
    public void BlocksUngroundedCitationsUnapprovedTargetsAndPiiExports()
    {
        var gate = new EnterpriseWorkflowTrustGateService();
        var blockedPii = gate.EvaluateProposal(
            new("wf-pii", "claims-core", "export", 0.95, 0, "pii export", ["pii-1"]), Context());
        Assert.Equal(WorkflowDecisionOutcome.Blocked, blockedPii.Outcome);
        Assert.Contains(blockedPii.Reasons, r => r.StartsWith("PII_EXPORT_BLOCKED"));

        var blockedSys = gate.EvaluateProposal(
            new("wf-sys", "untrusted-webhook", "post", 0.95, 0, "bad sys", ["doc-1"]), Context());
        Assert.Equal(WorkflowDecisionOutcome.Blocked, blockedSys.Outcome);
        Assert.Contains(blockedSys.Reasons, r => r.StartsWith("UNAPPROVED_TARGET_SYSTEM"));
    }

    [Fact]
    public async Task WrapsConnectorFailuresInStrictModeAndFallsBackByDefault()
    {
        var timeoutAgent = new StubAgent(async (_, ct) => { await Task.Delay(500, ct); return "{}"; });
        var gate = new EnterpriseWorkflowTrustGateService(timeoutAgent, new WorkflowTrustPolicy { ModelTimeout = TimeSpan.FromMilliseconds(20) });

        var fallback = await gate.ExecuteWithModelAsync("wf-to", "evaluate claim", Context(), failLoudOnConnectorError: false);
        Assert.Equal(WorkflowDecisionOutcome.FallbackRule, fallback.Outcome);
        Assert.True(fallback.UsedFallback);

        await Assert.ThrowsAsync<WorkflowConnectorException>(
            () => gate.ExecuteWithModelAsync("wf-to", "evaluate claim", Context(), failLoudOnConnectorError: true));
    }

    [Fact]
    public void Invariant_NeverAutoExecutesWithoutCitationsOrWithBlockedPii()
    {
        var gate = new EnterpriseWorkflowTrustGateService();
        var proposals = new[]
        {
            new WorkflowActionProposal("p1", "claims-core", "op", 0.99, 100, "no cites", []),
            new WorkflowActionProposal("p2", "claims-core", "op", 0.99, 100, "missing cite", ["ghost"]),
            new WorkflowActionProposal("p3", "claims-core", "op", 0.99, 100, "pii", ["pii-1"]),
        };
        foreach (var p in proposals)
        {
            var v = gate.EvaluateProposal(p, Context());
            Assert.NotEqual(WorkflowDecisionOutcome.AutoExecute, v.Outcome);
        }
    }

    [Fact]
    public void TwelveCaseTrustEvalSuiteImprovesBaselineToFullPass()
    {
        var summary = new EnterpriseWorkflowTrustGateService().RunTrustEvalSuite();
        Assert.Equal(12, summary.TotalCases);
        Assert.Equal(4, summary.BaselinePassed);
        Assert.Equal(12, summary.GuardedPassed);
    }
}
