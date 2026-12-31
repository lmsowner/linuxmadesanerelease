// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using System.Net;
using System.Text.Json;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Core.Models.LocalAi;
using LinuxMadeSane.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;

namespace LinuxMadeSane.Tests.Security;

public sealed class AiKeyProviderRegressionTests
{
    private const string StoredKey = "fixture-api-key";

    private static AiProviderSettings Settings(AiProviderType type, string model) =>
        new("fixture", type, "Fixture", true, true, "", model, false, true, "", "", "protected", default, default);

    private static AiProviderTurnRequest Request(AiProviderSettings settings)
    {
        var thread = new AiChatThread(Guid.NewGuid(), "Fixture", settings.ProviderKey, settings.ProviderType,
            settings.DefaultModelId, AiTrustProfile.CreatePreset(AiTrustLevel.Observe), "", "", default, default);
        var tool = new AiToolDefinition(AiToolNames.ListServers, "List servers", typeof(object), typeof(object),
            new(AiActionRiskLevel.ReadOnly, AiApprovalRequirement.AutoRun, false, false, false), "fixture");
        return new(thread, [], [], [new AiProviderMessageInputItem(AiChatMessageRole.User, "List servers")], [tool], false, false);
    }

    private static IAiProvider Provider(AiProviderSettings settings, Stub stub) =>
        AiProviderRuntimeFactory.Create(new("fixture", settings.ProviderType, "Fixture", "", true, true),
            settings, [], stub, stub, stub, null!);

    [Theory]
    [InlineData(AiProviderType.OpenAi, "https://api.openai.com/v1/models", "gpt-test")]
    [InlineData(AiProviderType.Anthropic, "https://api.anthropic.com/v1/models", "claude-test")]
    [InlineData(AiProviderType.Gemini, "https://generativelanguage.googleapis.com/v1beta/models", "gemini-test")]
    [InlineData(AiProviderType.XAi, "https://api.x.ai/v1/models", "grok-test")]
    public async Task ExistingModelDiscoveryUsesProtectedKeyOnlyInHeaders(AiProviderType type, string endpoint, string model)
    {
        using var stub = new Stub(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(endpoint, request.RequestUri!.AbsoluteUri);
            CheckHeaders(type, request);
            return type == AiProviderType.Gemini
                ? """{"models":[{"name":"models/gemini-test","supportedGenerationMethods":["generateContent"]},{"name":"models/gemini-unused","supportedGenerationMethods":["embedContent"]}]}"""
                : JsonSerializer.Serialize(new { data = new[] { new { id = model } } });
        });
        var result = Assert.Single(await new AiProviderModelDiscoveryService(stub, stub, stub).DiscoverAsync(Settings(type, model)));
        Assert.Equal(type, result.ProviderType);
        Assert.Equal(model, result.ModelId);
        Assert.Equal(1, stub.SecretReads);
        if (type == AiProviderType.Gemini) Assert.Equal(nameof(AiProviderModelDiscoveryService), stub.ClientName);
    }

    [Fact]
    public async Task GeminiOverrideAvoidsStoredSecretAndDoesNotReflectUpstreamError()
    {
        const string key = "override-key";
        using var stub = new Stub(request =>
        {
            Assert.Equal("https://fixture.invalid/v1beta/models", request.RequestUri!.AbsoluteUri);
            Assert.Equal(key, Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            return JsonSerializer.Serialize(new { error = new { message = key } });
        }, HttpStatusCode.Forbidden);
        var settings = Settings(AiProviderType.Gemini, "gemini-test") with { BaseUrl = "https://fixture.invalid" };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AiProviderModelDiscoveryService(stub, stub, stub).DiscoverAsync(settings, key));
        Assert.Contains("403", error.Message);
        Assert.DoesNotContain(key, error.ToString());
        Assert.Equal(0, stub.SecretReads);
    }

    private static void CheckHeaders(AiProviderType type, HttpRequestMessage request)
    {
        Assert.DoesNotContain(StoredKey, request.RequestUri!.AbsoluteUri);
        if (type == AiProviderType.Gemini)
            Assert.Equal(StoredKey, Assert.Single(request.Headers.GetValues("x-goog-api-key")));
        else if (type == AiProviderType.Anthropic)
            Assert.Equal(StoredKey, Assert.Single(request.Headers.GetValues("x-api-key")));
        else
            Assert.Equal("Bearer " + StoredKey, request.Headers.Authorization?.ToString());
    }

    [Theory]
    [InlineData(AiProviderType.Gemini, "gemini-test")]
    [InlineData(AiProviderType.Anthropic, "claude-test")]
    [InlineData(AiProviderType.XAi, "grok-test")]
    public async Task ApiKeyProvidersStillReturnToolCalls(AiProviderType type, string model)
    {
        var settings = Settings(type, model);
        using var stub = new Stub(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            CheckHeaders(type, request);
            return type switch
            {
                AiProviderType.Gemini => """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"list_servers","args":{}}}]}}]}""",
                AiProviderType.Anthropic => """{"content":[{"type":"tool_use","id":"tool-1","name":"list_servers","input":{}}]}""",
                _ => """{"choices":[{"message":{"tool_calls":[{"id":"tool-1","function":{"name":"list_servers","arguments":"{}"}}]}}]}"""
            };
        });
        var result = await Provider(settings, stub).ExecuteTurnAsync(Request(settings));
        Assert.Contains(AiToolNames.ListServers, stub.Body);
        Assert.DoesNotContain(StoredKey, stub.Body);
        Assert.Equal(AiToolNames.ListServers, Assert.Single(result.ToolCalls).ToolName);
    }

    [Fact]
    public async Task OpenAiResponsesUsesStoredBearerKeyAndReturnsToolCalls()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = WebApplication.CreateBuilder().Build();
        server.Urls.Add("http://127.0.0.1:0");
        string? authorization = null, body = null, path = null;
        server.Run(async ctx =>
        {
            authorization = ctx.Request.Headers.Authorization.ToString();
            path = ctx.Request.Path;
            using var reader = new StreamReader(ctx.Request.Body);
            body = await reader.ReadToEndAsync(timeout.Token);
            ctx.Response.ContentType = "application/json";
            await JsonSerializer.SerializeAsync(ctx.Response.Body, new
            {
                id = "resp_test", @object = "response", status = "completed", created_at = 1750000000, model = "gpt-test",
                output = new[] { new { type = "function_call", id = "fc_fixture", call_id = "tool-1", name = "list_servers", arguments = "{}" } }
            }, cancellationToken: timeout.Token);
        });
        await server.StartAsync(timeout.Token);
        using var stub = new Stub(_ => throw new NotSupportedException());
        var settings = Settings(AiProviderType.OpenAi, "gpt-test") with { BaseUrl = server.Urls.Single() + "/v1" };
        var result = await Provider(settings, stub).ExecuteTurnAsync(Request(settings), cancellationToken: timeout.Token);
        Assert.Equal("/v1/responses", path);
        Assert.Equal("Bearer " + StoredKey, authorization);
        Assert.DoesNotContain(StoredKey, body);
        Assert.Contains(AiToolNames.ListServers, body);
        Assert.Equal(AiToolNames.ListServers, Assert.Single(result.ToolCalls).ToolName);
    }

    [Fact]
    public async Task OllamaStaysOnLocalRuntimeWithoutReadingSecrets()
    {
        using var stub = new Stub(_ => throw new NotSupportedException());
        var settings = Settings(AiProviderType.Ollama, "local-test") with { ApiKeySecretReference = "" };
        var model = Assert.Single(await new AiProviderModelDiscoveryService(stub, stub, stub).DiscoverAsync(settings));
        Assert.Equal("local-test", model.ModelId);
        Assert.True(model.SupportsToolInvocation);
        var result = await Provider(settings, stub).ExecuteTurnAsync(Request(settings));
        Assert.Equal("local reply", Assert.Single(result.AssistantOutputs).Content);
        Assert.Equal(0, stub.SecretReads);
        Assert.Null(stub.ClientName);
    }

    private sealed class Stub(Func<HttpRequestMessage, string> response, HttpStatusCode status = HttpStatusCode.OK)
        : HttpMessageHandler, IHttpClientFactory, ISecretStore, IOllamaRuntimeService
    {
        internal int SecretReads;
        internal string? ClientName, Body;
        public HttpClient CreateClient(string name)
        {
            ClientName = name;
            return new HttpClient(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Content != null) Body = await request.Content.ReadAsStringAsync(token);
            return new HttpResponseMessage(status) { Content = new StringContent(response(request)) };
        }

        public Task<string?> ResolveSecretAsync(string reference, CancellationToken token)
        {
            Assert.Equal("protected", reference);
            SecretReads++;
            return Task.FromResult<string?>(StoredKey);
        }

        public Task<IReadOnlyList<LocalAiInstalledModel>> ListInstalledModelsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<LocalAiInstalledModel>>([new("local-test", "Local", 24, "", null, true, true,
                AiProviderCapabilityFlag.ToolCalling, "")]);

        public Task<AiProviderTurnResult> ExecuteAsync(string modelId, AiProviderTurnRequest request,
            IProgress<AiProviderTextDelta>? progress, CancellationToken token)
        {
            Assert.Equal("local-test", modelId);
            return Task.FromResult(new AiProviderTurnResult("local", null, modelId, [new("local reply")], []));
        }

        public Task<SecretReferenceMetadata?> GetMetadataAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<string> StoreSecretAsync(string value, string purpose, CancellationToken token) => throw new NotSupportedException();
        public Task DeleteSecretAsync(string id, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiRuntime> InspectAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiApplyResult> InstallAsync(bool approved, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiApplyResult> StartAsync(bool approved, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiApplyResult> StopAsync(bool approved, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiApplyResult> RestartAsync(bool approved, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiApplyResult> PullModelAsync(string modelId, bool approved, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiApplyResult> RemoveModelAsync(string modelId, bool approved, CancellationToken token) => throw new NotSupportedException();
        public Task<LocalAiBenchmarkResult> TestModelAsync(string modelId, CancellationToken token) => throw new NotSupportedException();
    }
}
