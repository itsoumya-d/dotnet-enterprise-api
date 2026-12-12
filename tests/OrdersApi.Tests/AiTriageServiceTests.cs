using OrdersApi.Models;
using OrdersApi.Services;

namespace OrdersApi.Tests;

public sealed class ScriptedAiTriageModel : IAiTriageModel
{
    private readonly Func<string, CancellationToken, Task<string>> _respond;

    public ScriptedAiTriageModel(Func<string, CancellationToken, Task<string>> respond) => _respond = respond;

    public int Calls { get; private set; }

    public Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken)
    {
        Calls++;
        return _respond(prompt, cancellationToken);
    }
}

public sealed class AiTriageServiceTests
{
    private static AiTriageRequest Request(string eventId = "evt-1", int attempts = 1, string lastError = "timeout") =>
        new(eventId, "tenant-a", "invoice.created", attempts, lastError);

    private static string ValidJson(string category = "RetryNow", double confidence = 0.9, string rationale = "transient downstream timeout") =>
        $"{{\"category\":\"{category}\",\"confidence\":{confidence},\"rationale\":\"{rationale}\"}}";

    private static AiTriageService Service(
        ScriptedAiTriageModel model,
        int maxBatchSize = 20,
        double minConfidence = 0.6,
        TimeSpan? timeout = null) =>
        new(model, new AiTriageOptions
        {
            MaxBatchSize = maxBatchSize,
            MinConfidence = minConfidence,
            Timeout = timeout ?? TimeSpan.FromSeconds(5),
        });

    // 1 normal case
    [Fact]
    public async Task NormalCase_TwoValidRequests_GetModelSuggestions()
    {
        var model = new ScriptedAiTriageModel((_, _) => Task.FromResult(ValidJson()));
        var report = await Service(model).TriageDeadLettersAsync([Request("a"), Request("b")]);

        Assert.Equal(2, report.Requested);
        Assert.Equal(2, report.Triaged);
        Assert.Equal(0, report.Fallback);
        Assert.Equal(0, report.Rejected);
        Assert.Equal(2, report.Suggestions.Count);
        Assert.All(report.Suggestions, suggestion =>
        {
            Assert.Equal("model", suggestion.Source);
            Assert.Equal(TriageCategory.RetryNow, suggestion.Category);
        });
        Assert.Equal(2, model.Calls);
    }

    // 2 empty input
    [Fact]
    public async Task EmptyInput_ReturnsZeroedReport_WithoutCallingModel()
    {
        var model = new ScriptedAiTriageModel((_, _) => Task.FromResult(ValidJson()));
        var report = await Service(model).TriageDeadLettersAsync([]);

        Assert.Equal(0, report.Requested);
        Assert.Empty(report.Suggestions);
        Assert.Equal(0, model.Calls);
    }

    // 3 malformed input
    [Fact]
    public async Task MalformedRequests_ThrowWithNextStep()
    {
        var model = new ScriptedAiTriageModel((_, _) => Task.FromResult(ValidJson()));
        var blankId = await Assert.ThrowsAsync<ArgumentException>(() => Service(model).TriageDeadLettersAsync([Request(eventId: " ")]));
        Assert.Contains("EventId", blankId.Message);
        var negativeAttempts = await Assert.ThrowsAsync<ArgumentException>(() => Service(model).TriageDeadLettersAsync([Request(attempts: -1)]));
        Assert.Contains("AttemptCount", negativeAttempts.Message);
        Assert.Equal(0, model.Calls);
    }

    // 4 boundary values
    [Fact]
    public async Task Boundaries_BatchLimitAndMinimumConfidence()
    {
        var model = new ScriptedAiTriageModel((_, _) => Task.FromResult(ValidJson(confidence: 0.6)));
        var requests = Enumerable.Range(1, 3).Select(i => Request($"e{i}")).ToArray();

        var atLimit = await Service(model, maxBatchSize: 3).TriageDeadLettersAsync(requests);
        Assert.Equal(3, atLimit.Triaged);

        await Assert.ThrowsAsync<ArgumentException>(() => Service(model, maxBatchSize: 3).TriageDeadLettersAsync(
            Enumerable.Range(1, 4).Select(i => Request($"e{i}")).ToArray()));

        Assert.Equal(TriageCategory.RetryNow, atLimit.Suggestions[0].Category);
        var downgraded = await Service(model, minConfidence: 0.61).TriageDeadLettersAsync([Request()]);
        Assert.Equal(TriageCategory.ManualReview, downgraded.Suggestions[0].Category);
    }

    // 5 dependency failure
    [Fact]
    public async Task DependencyFailure_ModelThrows_AllFallBackWithoutThrowing()
    {
        var model = new ScriptedAiTriageModel((_, _) => throw new HttpRequestException("model gateway 502"));
        var report = await Service(model).TriageDeadLettersAsync([Request("a"), Request("b")]);

        Assert.Equal(2, report.Requested);
        Assert.Equal(0, report.Triaged);
        Assert.Equal(2, report.Fallback);
        Assert.All(report.Suggestions, suggestion => Assert.Equal("fallback", suggestion.Source));
    }

    // 6 garbage model output
    [Fact]
    public async Task GarbageModelOutput_IsRejectedAndDowngraded()
    {
        var outputs = new Queue<string>(["not json", ValidJson(category: "Bogus"), ValidJson(confidence: 1.5)]);
        var model = new ScriptedAiTriageModel((_, _) => Task.FromResult(outputs.Dequeue()));
        var report = await Service(model).TriageDeadLettersAsync([Request("a"), Request("b"), Request("c")]);

        Assert.Equal(3, report.Rejected);
        Assert.Equal(3, report.Fallback);
        Assert.All(report.Suggestions, suggestion => Assert.Equal(TriageCategory.ManualReview, suggestion.Category));
    }

    // 7 the thing it depends on failing slowly
    [Fact]
    public async Task Timeout_SlowModel_FallsBackPromptly()
    {
        var model = new ScriptedAiTriageModel(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return ValidJson();
        });
        var started = DateTime.UtcNow;
        var report = await Service(model, timeout: TimeSpan.FromMilliseconds(50)).TriageDeadLettersAsync([Request()]);
        var elapsed = DateTime.UtcNow - started;

        Assert.Equal(1, report.Fallback);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"took {elapsed}");
    }

    // 8 deterministic fallback mapping
    [Fact]
    public async Task Fallback_MapsLastErrorToActionableCategory()
    {
        var model = new ScriptedAiTriageModel((_, _) => throw new HttpRequestException("down"));
        var report = await Service(model).TriageDeadLettersAsync([
            Request("t", lastError: "upstream timeout"),
            Request("a", lastError: "401 unauthorized"),
            Request("p", lastError: "invalid json payload"),
        ]);

        Assert.Equal(TriageCategory.RetryNow, report.Suggestions[0].Category);
        Assert.Equal(TriageCategory.ContactTenant, report.Suggestions[1].Category);
        Assert.Equal(TriageCategory.FixPayload, report.Suggestions[2].Category);
    }

    // 9 property that must always hold
    [Fact]
    public async Task Property_OneSuggestionPerRequest_AndCountsConserve()
    {
        var random = new Random(7);
        var categories = Enum.GetNames<TriageCategory>();
        var model = new ScriptedAiTriageModel((_, _) =>
        {
            var roll = random.Next(4);
            return Task.FromResult(roll switch
            {
                0 => ValidJson(categories[random.Next(categories.Length)], random.NextDouble()),
                1 => ValidJson(confidence: random.NextDouble()),
                2 => "garbage",
                _ => throw new InvalidOperationException("model error"),
            });
        });
        var requests = Enumerable.Range(0, 25)
            .Select(i => Request($"e{i}", attempts: random.Next(0, 10), lastError: random.Next(2) == 0 ? "timeout" : "payload"))
            .ToArray();

        var report = await Service(model, maxBatchSize: 25).TriageDeadLettersAsync(requests);

        Assert.Equal(25, report.Requested);
        Assert.Equal(25, report.Suggestions.Count);
        Assert.Equal(report.Requested, report.Triaged + report.Fallback);
        Assert.Equal(report.Requested, report.Suggestions.Select(s => s.EventId).Distinct().Count());
        Assert.All(report.Suggestions, suggestion =>
        {
            Assert.False(string.IsNullOrWhiteSpace(suggestion.Rationale));
            Assert.True(suggestion.Rationale.Length <= 500);
            Assert.InRange(suggestion.Confidence, 0, 1);
        });
    }
}
