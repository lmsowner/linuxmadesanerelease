// Copyright (c) 2026 LMS Developer. See LICENSE.md.
using LinuxMadeSane.Application.Interfaces;
using LinuxMadeSane.Application.Services;
using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Ai;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Services;
using LinuxMadeSane.Infrastructure.Stores;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Tests.Security;

public sealed class AiProviderEditorTests : IAsyncLifetime, ILmsConnectClientFeature, IAiProviderModelDiscoveryService
{
    private readonly LinuxMadeSaneDbContext db = new(new DbContextOptionsBuilder<LinuxMadeSaneDbContext>()
        .UseSqlite("Data Source=:memory:").Options);
    private AiProviderSettingsService service = null!;
    private SqliteAiProviderSettingsStore store = null!;
    private readonly AiProviderSettings saved = new("office", AiProviderType.OpenAi, "Office", true, true,
        "", "first", true, true, "", "", "office-reference", default, default);

    public bool IsAvailable => true;
    public bool SupportsRemoteAiSharing => true;
    public Type? IntegrationPageComponentType => null;

    public async Task InitializeAsync()
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        store = new(db);
        await store.SaveAsync(saved);
        var registry = new SqliteAiProviderRegistry(store, null!, null!, new LocalModelManagementService(), null!, null!, this);
        service = new(store, registry, null!, null!, this);
    }

    public Task DisposeAsync() => db.DisposeAsync().AsTask();

    public Task<IReadOnlyList<AiProviderModelOption>> DiscoverAsync(AiProviderSettings settings,
        string? apiKeyOverride, CancellationToken cancellationToken)
    {
        Assert.Equal(settings.ProviderKey == saved.ProviderKey ? saved.ApiKeySecretReference : "", settings.ApiKeySecretReference);
        return Task.FromResult<IReadOnlyList<AiProviderModelOption>>([new(settings.ProviderType, "second", "Second", "", true, true)]);
    }

    [Fact]
    public async Task EachNewChoiceGetsAnIndependentDraft()
    {
        var existing = await service.GetEditorAsync(saved.ProviderKey);
        existing.Editor.ApiKeyInput = "unsaved";
        existing.Editor.BaseUrl = "https://example.invalid";
        foreach (var option in existing.SupportedProviders)
        {
            var context = await service.GetEditorAsync(newProviderType: option.ProviderType.ToString());
            var draft = context.Editor;
            Assert.Empty(draft.DefaultModelId);
            if (option.ProviderType != AiProviderType.RemoteLmsAiEngine)
                Assert.Empty(context.AvailableModelOptions);
            Assert.Equal(option.ProviderType, draft.ProviderType);
            Assert.Equal(option.DisplayName, draft.DisplayName);
            Assert.Equal(option.RequiresApiKey, draft.RequiresApiKey);
            Assert.False(draft.HasApiKeyConfigured || draft.IsDefault || draft.IsExistingProvider);
            Assert.Empty(draft.ApiKeyInput);
            Assert.Empty(draft.BaseUrl);
        }
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task NewProviderNeedsAnExplicitLiveChoiceEvenWithOneRecommendedModel()
    {
        var context = await service.GetEditorAsync();
        var draft = context.Editor;
        Assert.Empty(context.AvailableModelOptions);
        Assert.Empty(draft.DefaultModelId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefreshModelCatalogAsync(draft));
        draft.ApiKeyInput = "fixture";
        var option = Assert.Single(await service.RefreshModelCatalogAsync(draft));
        Assert.True(option.IsRecommendedDefault);
        Assert.Empty(draft.DefaultModelId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(draft));
        draft.DefaultModelId = "retired";
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(draft));
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task SavingAndSwitchingKeepsTheOriginalKeyAndModelWithTheirRecord()
    {
        var edit = (await service.GetEditorAsync(saved.ProviderKey)).Editor;
        edit.DisplayName = "Office updated";
        edit.DefaultModelId = "second";
        await service.RefreshModelCatalogAsync(edit);
        Assert.Equal(saved.ProviderKey, await service.SaveAsync(edit));
        var local = (await service.GetEditorAsync(newProviderType: "Ollama")).Editor;
        local.DefaultModelId = "second";
        var localKey = await service.SaveAsync(local);
        Assert.NotEqual(saved.ProviderKey, localKey);
        var reopened = (await service.GetEditorAsync(saved.ProviderKey, newProviderType: "Gemini")).Editor;
        Assert.Equal("Office updated", reopened.DisplayName);
        Assert.Equal("second", reopened.DefaultModelId);
        Assert.Equal(AiProviderType.OpenAi, reopened.ProviderType);
        Assert.True(reopened.IsDefault && reopened.HasApiKeyConfigured);
        Assert.Empty(reopened.ApiKeyInput);
        Assert.Equal(saved.ApiKeySecretReference, (await store.GetAsync(saved.ProviderKey))!.ApiKeySecretReference);
        Assert.Empty((await store.GetAsync(localKey))!.ApiKeySecretReference);
    }

    [Fact]
    public async Task MismatchedSavedKeyCannotBeUsedForDiscoveryTestOrSave()
    {
        var edit = (await service.GetEditorAsync(saved.ProviderKey)).Editor;
        edit.ProviderType = AiProviderType.Gemini;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefreshModelCatalogAsync(edit));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TestAsync(edit));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(edit));
        Assert.Equal(saved, await store.GetAsync(saved.ProviderKey));
    }
}
