// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Core.Models.Ai;

public sealed record AiProviderTurnRequest(
    AiChatThread Thread,
    IReadOnlyList<AiChatMessage> MessageHistory,
    IReadOnlyList<AiAttachedServer> AttachedServers,
    IReadOnlyList<AiProviderInputItem> InputItems,
    IReadOnlyList<AiToolDefinition> AvailableTools,
    bool StreamingEnabled,
    bool InternetResearchAllowed)
{
    // Explicit, stateless web-only requests. Normal chat keeps its existing tool policy.
    public IReadOnlyList<string>? LiveSearchDomains { get; init; }
    public string? LiveSearchJsonSchema { get; init; }
}
