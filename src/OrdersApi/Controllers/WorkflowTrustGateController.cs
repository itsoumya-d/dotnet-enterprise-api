using Microsoft.AspNetCore.Mvc;
using OrdersApi.Models;
using OrdersApi.Services;

namespace OrdersApi.Controllers;

[ApiController]
[Route("api/workflow-trust")]
public sealed class WorkflowTrustGateController(EnterpriseWorkflowTrustGateService gate) : ControllerBase
{
    public sealed record EvaluateRequest(
        WorkflowActionProposal Proposal,
        IReadOnlyDictionary<string, EnterpriseContextRecord> ContextIndex);

    [HttpPost("evaluate")]
    public ActionResult<WorkflowTrustVerdict> Evaluate([FromBody] EvaluateRequest request)
    {
        if (request?.Proposal is null || request.ContextIndex is null)
            return BadRequest("Proposal and ContextIndex are required.");
        return Ok(gate.EvaluateProposal(request.Proposal, request.ContextIndex));
    }

    [HttpGet("eval")]
    public ActionResult<WorkflowTrustEvalSummary> Eval() => Ok(gate.RunTrustEvalSuite());
}
