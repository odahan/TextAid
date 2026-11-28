using System.Text.Json;
using OD.AI;
using TextAid.AI;
using TextAid.Core;

namespace TextAid.AI.Tests;

public sealed class OllamaInferenceTests
{
    [Theory]
    [InlineData(ConnectionCategory.ThisDeviceOnly)]
    [InlineData(ConnectionCategory.OnPremises)]
    public async Task Inference_StreamsVisibleTextAndMetricsViaOdAi(ConnectionCategory category)
    {
        await using var provider = new LoopbackProvider(StreamPayload, "application/x-ndjson", TimeSpan.FromMilliseconds(150));
        var factory = new OllamaChatClientFactory();
        InferenceDiagnostics? metrics = null;
        var previews = new List<string>();
        var service = new MafTextTransformationService(
            (settings, token) => factory.CreateAsync(settings.Endpoint, settings.Model, settings.Timeout, category, token),
            true, 128, value => metrics = value, previews.Add);
        var request = Request(TimeSpan.FromSeconds(5), provider.Endpoint);

        string result = await service.TransformAsync(request, CancellationToken.None);

        var observed = await provider.Request.Task;
        Assert.Equal("/api/chat", observed.Path);
        using JsonDocument json = JsonDocument.Parse(observed.Body);
        Assert.True(json.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(json.RootElement.GetProperty("think").GetBoolean());
        Assert.Equal(128, json.RootElement.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal("Hello world", result);
        Assert.Contains("Hello", previews);
        Assert.NotNull(metrics);
        Assert.True(metrics.Completed);
        Assert.False(metrics.Cancelled);
        Assert.Equal(20d, metrics.LoadMilliseconds);
        Assert.Equal(30d, metrics.PromptMilliseconds);
        Assert.Equal(40d, metrics.GenerationMilliseconds);
        Assert.Equal(100d, metrics.TotalMilliseconds);
        Assert.Equal(10L, metrics.InputTokens);
        Assert.Equal(2L, metrics.OutputTokens);
        Assert.NotNull(metrics.FirstResponseMilliseconds);
    }

    [Fact]
    public async Task Inference_StillHonorsTheProfileDeadlineAndReportsAnIncompleteRequest()
    {
        await using var provider = new LoopbackProvider(StreamPayload, "application/x-ndjson", TimeSpan.FromSeconds(10));
        var factory = new OllamaChatClientFactory();
        InferenceDiagnostics? metrics = null;
        var service = new MafTextTransformationService(factory.CreateLocalAsync, true, reportDiagnostics: value => metrics = value);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.TransformAsync(Request(TimeSpan.FromSeconds(1), provider.Endpoint), CancellationToken.None));

        Assert.NotNull(metrics);
        Assert.False(metrics.Completed);
        Assert.True(metrics.Cancelled);
        Assert.Null(metrics.TotalMilliseconds);
    }

    [Fact]
    public async Task Warmup_HonorsTheProfileDeadline()
    {
        await using var provider = new LoopbackProvider(
            new LoopbackProvider.Reply("""{"models":[]}""", Delay: TimeSpan.FromSeconds(10)));
        var factory = new OllamaChatClientFactory();

        var error = await Assert.ThrowsAsync<OdAiException>(() =>
            factory.WarmupAsync(Request(TimeSpan.FromMilliseconds(250), provider.Endpoint).Settings, CancellationToken.None));

        Assert.Equal(OdAiErrorKind.Timeout, error.Kind);
    }

    [Theory]
    [InlineData("test-model", "test-model:latest")]
    [InlineData("huggingface.co/fixture/test-model:Q4_K_M", "hf.co/fixture/test-model:Q4_K_M")]
    public async Task Warmup_UsesTheProfileContextWithoutOverridingServerRetention(string configured, string identifier)
    {
        string installed = Installed.Replace("test-model:latest", identifier, StringComparison.Ordinal);
        string resident = Resident.Replace("test-model:latest", identifier, StringComparison.Ordinal);
        await using var provider = new LoopbackProvider(
            new LoopbackProvider.Reply(installed),
            new LoopbackProvider.Reply("""{"models":[]}"""),
            new LoopbackProvider.Reply("""{"capabilities":["completion"]}"""),
            new LoopbackProvider.Reply($$"""{"model":"{{identifier}}","response":"","done":true,"done_reason":"load"}"""),
            new LoopbackProvider.Reply(installed),
            new LoopbackProvider.Reply(resident));
        var factory = new OllamaChatClientFactory();
        var settings = Request(TimeSpan.FromSeconds(5), provider.Endpoint).Settings with { Model = configured, ContextSize = 16384 };

        Assert.True(await factory.WarmupAsync(settings, CancellationToken.None));

        Assert.Equal(new[] { "/api/tags", "/api/ps", "/api/show", "/api/generate", "/api/tags", "/api/ps" },
            provider.Requests.Select(request => request.Path));
        using var json = JsonDocument.Parse(provider.Requests.Single(request => request.Path == "/api/generate").Body);
        Assert.Equal(identifier, json.RootElement.GetProperty("model").GetString());
        Assert.False(json.RootElement.TryGetProperty("keep_alive", out var keepAlive) && keepAlive.ValueKind != JsonValueKind.Null);
        Assert.Equal(string.Empty, json.RootElement.GetProperty("prompt").GetString());
        Assert.Equal(16384, json.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
    }

    [Fact]
    public async Task ModelState_ReportsMemoryContextAndRetentionAndAcceptsTheDefaultTag()
    {
        await using var provider = new LoopbackProvider(
            new LoopbackProvider.Reply(Installed), new LoopbackProvider.Reply(Resident));
        var factory = new OllamaChatClientFactory();

        OllamaModelState? state = await factory.GetModelStateAsync(
            Request(TimeSpan.FromSeconds(5), provider.Endpoint).Settings, CancellationToken.None);

        Assert.NotNull(state);
        Assert.Equal(16384L, state.ContextSize);
        Assert.Equal(75d, state.GpuMemoryPercent);
        Assert.Equal(2099, state.ExpiresAt!.Value.Year);
    }

    [Fact]
    public async Task ModelIdentifiersOutsideAdministrationSyntaxCanStillUseOdAiChat()
    {
        await using var provider = new LoopbackProvider(StreamPayload, "application/x-ndjson");
        var factory = new OllamaChatClientFactory();
        var request = Request(TimeSpan.FromSeconds(5), provider.Endpoint);
        request = request with { Settings = request.Settings with { Model = "registry.example.test/fixture/test-model:latest" } };

        Assert.False(await factory.WarmupAsync(request.Settings, CancellationToken.None));
        Assert.Empty(provider.Requests);
        Assert.Equal("Hello world", await new MafTextTransformationService(factory.CreateLocalAsync)
            .TransformAsync(request, CancellationToken.None));
        Assert.Equal("/api/chat", Assert.Single(provider.Requests).Path);
    }

    private const string Installed = """{"models":[{"name":"test-model:latest"}]}""";
    private const string Resident = """
        {"models":[{"name":"test-model:latest","size":2000,"size_vram":1500,"context_length":16384,"expires_at":"2099-01-01T00:00:00Z"}]}
        """;

    [Fact]
    public async Task Inference_SendsTheActionContextAndThinkingOverride()
    {
        await using var provider = new LoopbackProvider(StreamPayload, "application/x-ndjson");
        var factory = new OllamaChatClientFactory();
        var action = new ActionDefinition("custom", null, true, "Process {{text}}", "local-default", null, "Unchanged", false,
            Thinking: ThinkingMode.Low, ContextSizeOverride: 16384);
        var request = Request(TimeSpan.FromSeconds(5), provider.Endpoint);
        await new MafTextTransformationService(factory.CreateLocalAsync).TransformAsync(
            request with { Settings = action.ApplyInferenceSettings(request.Settings) }, CancellationToken.None);

        using JsonDocument json = JsonDocument.Parse((await provider.Request.Task).Body);
        Assert.Equal("low", json.RootElement.GetProperty("think").GetString());
        Assert.Equal(16384, json.RootElement.GetProperty("options").GetProperty("num_ctx").GetInt32());
    }

    private static TextTransformationRequest Request(TimeSpan timeout, string endpoint = "http://localhost:11434") => new("Bonjour", "Translate into English.",
        new TextTransformationSettings(endpoint, "test-model", 0, timeout, 8192, ThinkingMode.Off));

    private const string StreamPayload = """
            {"model":"test-model","created_at":"2026-10-06T12:00:00Z","message":{"role":"assistant","content":"Hello"},"done":false}
            {"model":"test-model","created_at":"2026-10-06T12:00:00Z","message":{"role":"assistant","content":" world"},"done":false}
            {"model":"test-model","created_at":"2026-10-06T12:00:00Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","total_duration":100000000,"load_duration":20000000,"prompt_eval_duration":30000000,"eval_duration":40000000,"prompt_eval_count":10,"eval_count":2}
            """ + "\n";
}
