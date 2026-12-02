using Microsoft.AspNetCore.Mvc;
using OrdersApi.Models;
using OrdersApi.Services;

namespace OrdersApi.Controllers;

[ApiController]
[Route("api/[controller]")]
public class CountryRulesController(ICountryRuleService ruleService) : ControllerBase
{
    [HttpGet]
    public ActionResult<IEnumerable<string>> GetSupportedCountries()
    {
        return Ok(ruleService.GetSupportedCountries());
    }

    [HttpGet("{country}")]
    public ActionResult<CountryRulePack> GetPack(string country)
    {
        try
        {
            var pack = ruleService.GetPack(country);
            return Ok(pack);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    [HttpPost("evaluate")]
    public ActionResult<RuleEvaluationResult> EvaluateOrder([FromBody] OrderComplianceRequest request)
    {
        if (request.NetAmount < 0)
        {
            return BadRequest(new { error = "NetAmount cannot be negative." });
        }

        try
        {
            var result = ruleService.EvaluateOrder(request.CountryCode, request.NetAmount, request.UidNumber, request.RegionCode);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
