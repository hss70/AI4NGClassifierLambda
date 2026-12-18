using AI4NGClassifierLambda.Interfaces;
using AI4NGClassifierLambda.Models;
using Amazon.DynamoDBv2;
using Microsoft.AspNetCore.Mvc;

namespace AI4NGClassifierLambda.Controllers;

[ApiController]
[Route("api/classifiers/mvep")]
public sealed class MvepClassifiersController : ControllerBase
{
    private readonly IMvepClassifierService _service;
    private readonly ILogger<MvepClassifiersController> _logger;

    public MvepClassifiersController(
        IMvepClassifierService service, ILogger<MvepClassifiersController> logger)
    {
        _service = service;
        _logger = logger;
    }

    /// <summary>List the authenticated user's completed MVEP classifiers, newest first.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<MvepClassifier>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetAll(CancellationToken cancellationToken) =>
        ExecuteAsync(async userId => Ok(await _service.GetAllAsync(userId, cancellationToken)));

    /// <summary>Retrieve a completed MVEP classifier by its numeric ID.</summary>
    [HttpGet("{classifierId:long}")]
    [ProducesResponseType(typeof(MvepClassifier), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetById(long classifierId, CancellationToken cancellationToken) =>
        ExecuteAsync(async userId =>
        {
            var classifier = await _service.GetByIdAsync(userId, classifierId, cancellationToken);
            return classifier is null ? NotFound() : Ok(classifier);
        });

    /// <summary>Retrieve the latest completed MVEP classifier for the user's session.</summary>
    [HttpGet("session/{sessionId:long}")]
    [ProducesResponseType(typeof(MvepClassifier), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetBySession(long sessionId, CancellationToken cancellationToken) =>
        ExecuteAsync(async userId =>
        {
            var classifier = await _service.GetBySessionAsync(userId, sessionId, cancellationToken);
            return classifier is null ? NotFound() : Ok(classifier);
        });

    private async Task<IActionResult> ExecuteAsync(Func<string, Task<IActionResult>> action)
    {
        // API Gateway JWT authorizers populate these claims. Match the existing
        // upload and MI API identity convention; never take identity from input.
        var userId = User.FindFirst("cognito:username")?.Value
            ?? User.FindFirst("username")?.Value
            ?? User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized();

        try
        {
            return await action(userId);
        }
        catch (ArgumentException)
        {
            return BadRequest("ID is outside the supported numeric range.");
        }
        catch (UnauthorizedAccessException)
        {
            return Unauthorized();
        }
        catch (AmazonDynamoDBException ex)
        {
            _logger.LogWarning("MVEP DynamoDB request failed ({ErrorCode}).", ex.ErrorCode);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "Database temporarily unavailable");
        }
        catch (InvalidDataException)
        {
            // Avoid returning malformed coefficients or logging participant data.
            _logger.LogError("Stored MVEP classifier has an invalid or unsupported schema.");
            return StatusCode(StatusCodes.Status500InternalServerError, "Stored classifier is invalid");
        }
    }
}
