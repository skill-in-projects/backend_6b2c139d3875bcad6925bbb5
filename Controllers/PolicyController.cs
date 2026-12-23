using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

[ApiController]
[Route("api/policy")]
public class PolicyController(PolicyService policy) : ControllerBase
{
    [HttpGet("documents")]
    public Task<IActionResult> ListDocuments() => Answer(async () => Ok(await policy.ListDocumentsAsync()));

    [HttpPost("documents")]
    public Task<IActionResult> AddDocument([FromBody] AddDocumentRequest request) => Answer(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Body))
            return BadRequest(new { error = "Give the document a title and some text." });

        var id = await policy.AddDocumentAsync(request.Title.Trim(), request.Body);
        return Ok(new { id });
    });

    [HttpPost("documents/{id:int}/resplit")]
    public Task<IActionResult> Resplit(int id) => Answer(async () =>
    {
        if (!await policy.ResplitAsync(id)) return NotFound();
        return Ok(new { id });
    });

    [HttpPost("practice-data")]
    public Task<IActionResult> AddPracticeData() => Answer(async () =>
    {
        await policy.AddPracticeDataAsync();
        return Ok(new { loaded = true });
    });

    [HttpPost("ask")]
    public Task<IActionResult> Ask([FromBody] SearchRequest request) => Answer(async () =>
    {
        if (string.IsNullOrWhiteSpace(request.Query)) return BadRequest(new { error = "Type a question first." });

        return Ok(await policy.AskAsync(request.Query.Trim()));
    });

    [HttpPost("test-set")]
    public Task<IActionResult> RunTestSet() => Answer(async () => Ok(await policy.RunTestSetAsync()));

    /// <summary>When the embedding service refuses, answer 503 with its code and a message the user can read.</summary>
    private async Task<IActionResult> Answer(Func<Task<IActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PolicyUnavailableException error)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = error.Code, error = error.Message });
        }
    }
}
