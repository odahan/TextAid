using Microsoft.Extensions.AI;
using OD.AI;
using TextAid.AI;
using TextAid.Core;

namespace TextAid.AI.Tests;

public sealed class MafTextTransformationServiceTests
{
    [Fact]
    public async Task TransformAsync_SendsOnePromptAndReturnsTheCompleteResponse()
    {
        var client = new FakeChatClient((messages, options, _) =>
        {
            Assert.Contains(messages, message => message.Text == "Original text");
            Assert.Equal("Rewrite clearly.", options?.Instructions);
            Assert.Equal(0.35f, options?.Temperature);
            Assert.Equal(false, options?.AdditionalProperties?["ollama.think"]);
            Assert.Null(options?.Reasoning);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Rewritten text")));
        });
        var service = CreateService(client);

        string result = await service.TransformAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal("Rewritten text", result);
        Assert.Equal(1, client.RequestCount);
    }

    [Fact]
    public async Task TransformAsync_PropagatesCancellation()
    {
        var client = new FakeChatClient(async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The cancellation token was not honored.");
        });
        var service = CreateService(client);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TransformAsync(CreateRequest(), cancellation.Token));
    }

    [Fact]
    public async Task TransformAsync_PropagatesProviderFailure()
    {
        var client = new FakeChatClient((_, _, _) => throw new HttpRequestException("Ollama is unavailable."));
        var service = CreateService(client);

        await Assert.ThrowsAsync<HttpRequestException>(() => service.TransformAsync(CreateRequest(), CancellationToken.None));
    }

    [Fact]
    public async Task TransformAsync_RejectsAnEmptyResponse()
    {
        var client = new FakeChatClient((_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, " "))));
        var service = CreateService(client);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => service.TransformAsync(CreateRequest(), CancellationToken.None));

        Assert.Equal("The local model returned an empty result.", exception.Message);
    }

    [Fact]
    public async Task TransformAsync_StopsWhenTheConfiguredTimeoutExpires()
    {
        var client = new FakeChatClient(async (_, _, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The timeout token was not honored.");
        });
        var service = CreateService(client);
        TextTransformationRequest request = CreateRequest() with { Settings = CreateRequest().Settings with { Timeout = TimeSpan.FromMilliseconds(25) } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.TransformAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task TransformAsync_MapsTheThinkingChoiceToTheOllamaWireOption()
    {
        var client = new FakeChatClient((_, options, _) =>
        {
            Assert.Equal("high", options?.AdditionalProperties?["ollama.think"]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Rewritten text")));
        });
        var service = CreateService(client);
        TextTransformationRequest request = CreateRequest() with
        {
            Settings = CreateRequest().Settings with { Thinking = ThinkingMode.High }
        };

        await service.TransformAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task TransformAsync_ReservesHalfOfTheLocalContextForOutput()
    {
        var client = new FakeChatClient((_, options, _) =>
        {
            Assert.Equal(4096, options?.MaxOutputTokens);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Rewritten text")));
        });
        var service = new MafTextTransformationService(_ => client, isOllamaClient: true, maxOutputTokens: 16_384);

        await service.TransformAsync(CreateRequest(), CancellationToken.None);
    }

    [Fact]
    public async Task TransformAsync_UsesTheConfiguredOutputBudgetForAnExternalProvider()
    {
        var client = new FakeChatClient((_, options, _) =>
        {
            Assert.Equal(16_384, options?.MaxOutputTokens);
            Assert.Null(options?.Temperature);
            Assert.Null(options?.Reasoning);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Rewritten text")));
        });
        var service = new MafTextTransformationService(_ => client, isOllamaClient: false, maxOutputTokens: 16_384);

        await service.TransformAsync(CreateRequest(), CancellationToken.None);
    }

    [Fact]
    public async Task TransformAsync_GivesExternalProvidersMoreThanTheLegacyTwoMinuteTimeout()
    {
        var client = new FakeChatClient(async (_, _, cancellationToken) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Rewritten text"));
        });
        var service = new MafTextTransformationService(_ => client, isOllamaClient: false);
        TextTransformationRequest request = CreateRequest() with
        {
            Settings = CreateRequest().Settings with { Timeout = TimeSpan.FromMilliseconds(25) }
        };

        string result = await service.TransformAsync(request, CancellationToken.None);

        Assert.Equal("Rewritten text", result);
    }

    private static MafTextTransformationService CreateService(FakeChatClient client) => new(_ => client);

    [Theory]
    [InlineData("", "Rewrite.", "local-model", "http://127.0.0.1:11434", typeof(ArgumentException), "Input text is required.")]
    [InlineData("Original", " ", "local-model", "http://127.0.0.1:11434", typeof(ArgumentException), "An instruction is required.")]
    [InlineData("Original", "Rewrite.", "", "http://127.0.0.1:11434", typeof(InvalidOperationException), "No Ollama model is selected.")]
    [InlineData("Original", "Rewrite.", "local-model", "relative/path", typeof(InvalidOperationException), "The Ollama endpoint is invalid.")]
    public async Task TransformAsync_RejectsInvalidRequestsBeforeCreatingAClient(
        string input, string instruction, string model, string endpoint, Type errorType, string message)
    {
        var service = new MafTextTransformationService(_ => throw new Xunit.Sdk.XunitException("The client should not be created."));
        var request = new TextTransformationRequest(input, instruction, CreateRequest().Settings with
        {
            Model = model,
            Endpoint = endpoint
        });

        var error = await Assert.ThrowsAsync(errorType, () => service.TransformAsync(request, CancellationToken.None));

        Assert.StartsWith(message, error.Message);
    }

    [Theory]
    [InlineData(OdAiErrorKind.Timeout, true)]
    [InlineData(OdAiErrorKind.InvalidConfiguration, false)]
    public async Task TransformAsync_ReportsDiagnosticsForProviderErrors(OdAiErrorKind kind, bool cancelled)
    {
        var failure = new OdAiException(kind, "Provider failure.");
        var client = new FakeChatClient((_, _, _) => throw failure);
        InferenceDiagnostics? diagnostics = null;
        var service = new MafTextTransformationService(_ => client, reportDiagnostics: value => diagnostics = value);

        var error = await Assert.ThrowsAsync<OdAiException>(() =>
            service.TransformAsync(CreateRequest(), CancellationToken.None));

        Assert.Same(failure, error);
        Assert.NotNull(diagnostics);
        Assert.False(diagnostics.Completed);
        Assert.Equal(cancelled, diagnostics.Cancelled);
        Assert.Null(diagnostics.FirstResponseMilliseconds);
    }

    [Fact]
    public async Task LanguageDetection_UsesOneShortMafRequestWithoutLocalReasoning()
    {
        var client = new FakeChatClient((messages, options, _) =>
        {
            Assert.Contains(messages, message => message.Text == "Il pleut, c'est la nuit, il marche sous la pluie.");
            Assert.Equal(128, options?.MaxOutputTokens);
            Assert.Equal(0f, options?.Temperature);
            Assert.Equal(false, options?.AdditionalProperties?["ollama.think"]);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"language\":\"fr\"}")));
        });
        var service = new AiLanguageDetectionService(new MafTextTransformationService(_ => client, true, 128));

        Assert.Equal("fr", await service.DetectAsync("Il pleut, c'est la nuit, il marche sous la pluie.", CreateRequest().Settings, CancellationToken.None));
        Assert.Equal(1, client.RequestCount);
    }

    private static TextTransformationRequest CreateRequest() => new(
        "Original text",
        "Rewrite clearly.",
        new TextTransformationSettings("http://127.0.0.1:11434", "local-model", 0.35f, TimeSpan.FromSeconds(5), 8192, ThinkingMode.Off));

    private sealed class FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken, Task<ChatResponse>> respond) : IChatClient
    {
        public int RequestCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            RequestCount++;
            return respond(messages, options, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            RequestCount++;
            ChatResponse response = await respond(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
