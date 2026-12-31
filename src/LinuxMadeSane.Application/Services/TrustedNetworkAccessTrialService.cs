// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models;

namespace LinuxMadeSane.Application.Services;

public sealed class TrustedNetworkAccessTrialService
{
    private readonly object sync = new();
    private readonly TimeProvider timeProvider;
    private TrustedNetworkAccessTrial? activeTrial;
    private long revision;

    // Long-lived streams can observe a policy transition without querying
    // SQLite for every message. Expiry is also a change in effective policy.
    public long PolicyRevision
    {
        get
        {
            if (Volatile.Read(ref activeTrial) is { } trial && trial.ExpiresAtUtc <= timeProvider.GetUtcNow())
                lock (sync) ClearExpiredTrial();
            return Interlocked.Read(ref revision);
        }
    }

    public void PolicyChanged() => Interlocked.Increment(ref revision);

    public TrustedNetworkAccessTrialService()
        : this(TimeProvider.System)
    {
    }

    public TrustedNetworkAccessTrialService(TimeProvider timeProvider)
    {
        this.timeProvider = timeProvider;
    }

    public static bool RequiresTrialForRuleChange(
        TrustedNetworkEntry? currentEntry,
        TrustedNetworkEntry plannedEntry)
    {
        ArgumentNullException.ThrowIfNull(plannedEntry);
        if (currentEntry is not { IsEnabled: true })
        {
            return false;
        }

        if (!plannedEntry.IsEnabled)
        {
            return true;
        }

        if (!currentEntry.IsAuthenticationEnabled && plannedEntry.IsAuthenticationEnabled)
        {
            return true;
        }

        return !string.Equals(
            currentEntry.AddressOrCidr.Trim(),
            plannedEntry.AddressOrCidr.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    public TrustedNetworkAccessTrial Begin(
        IReadOnlyList<TrustedNetworkEntry> plannedEntries,
        string summary,
        TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(plannedEntries);
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(5))
        {
            throw new ArgumentOutOfRangeException(nameof(duration));
        }

        lock (sync)
        {
            ClearExpiredTrial();
            if (activeTrial is not null)
            {
                throw new InvalidOperationException("Keep or revert the current network access test before starting another one.");
            }

            activeTrial = new TrustedNetworkAccessTrial(
                Guid.NewGuid(),
                string.IsNullOrWhiteSpace(summary) ? "Network access change" : summary.Trim(),
                timeProvider.GetUtcNow().Add(duration),
                plannedEntries.ToArray());
            PolicyChanged();
            return activeTrial;
        }
    }

    public IReadOnlyList<TrustedNetworkEntry> GetEffectiveEntries(
        IReadOnlyList<TrustedNetworkEntry> persistedEntries)
    {
        ArgumentNullException.ThrowIfNull(persistedEntries);
        lock (sync)
        {
            ClearExpiredTrial();
            return activeTrial?.PlannedEntries ?? persistedEntries;
        }
    }

    public TrustedNetworkAccessTrial? GetActive()
    {
        lock (sync)
        {
            ClearExpiredTrial();
            return activeTrial;
        }
    }

    public bool End(Guid trialId)
    {
        lock (sync)
        {
            ClearExpiredTrial();
            if (activeTrial?.Id != trialId)
            {
                return false;
            }

            activeTrial = null;
            PolicyChanged();
            return true;
        }
    }

    private void ClearExpiredTrial()
    {
        if (activeTrial is not null && activeTrial.ExpiresAtUtc <= timeProvider.GetUtcNow())
        {
            activeTrial = null;
            PolicyChanged();
        }
    }
}

public sealed record TrustedNetworkAccessTrial(
    Guid Id,
    string Summary,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyList<TrustedNetworkEntry> PlannedEntries);
