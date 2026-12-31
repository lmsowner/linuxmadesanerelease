// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Core.Models.Ai;

public sealed record AiProviderTextDelta(
    string ProviderItemId,
    string Delta);

// Optional companion to text streaming. Never expose provider queries or raw tool output.
public interface IAiSearchProgress
{
    void SearchCompleted();
}
