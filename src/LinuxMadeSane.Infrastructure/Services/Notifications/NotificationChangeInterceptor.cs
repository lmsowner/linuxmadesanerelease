// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using System.Runtime.CompilerServices;
using LinuxMadeSane.Application.Contracts.HomeLab;
using LinuxMadeSane.Application.Contracts.Storage;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.MailRelay;
using LinuxMadeSane.Infrastructure.Persistence;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace LinuxMadeSane.Infrastructure.Services.Notifications;

// Both LMS and Workspace save through EF. Capture transitions before AcceptAllChanges
// resets original values, then publish only after successful SaveChanges. A failed
// save has no callback and its batch is discarded on retry or context disposal.
internal sealed class NotificationChangeInterceptor(NotificationEvents events) : SaveChangesInterceptor
{
    private sealed record Batch(Guid Revision, HashSet<Activity> Changes);
    private readonly ConditionalWeakTable<DbContext, Batch> pending = new();

    private void Capture(DbContext? db)
    {
        if (db is null) return;
        pending.Remove(db);
        if (!events.Listening) return;
        var batch = new Batch(events.Revision, []);
        foreach (var entry in db.ChangeTracker.Entries())
            if (entry.State is EntityState.Added or EntityState.Deleted or EntityState.Modified)
                Classify(entry, batch.Changes);
        if (batch.Changes.Count != 0) pending.Add(db, batch);
    }

    private int Publish(DbContext? db, int result)
    {
        if (db is not null && pending.TryGetValue(db, out var batch))
        {
            pending.Remove(db);
            if (result > 0) events.Publish(batch.Revision, batch.Changes);
        }
        return result;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData data, InterceptionResult<int> result)
    {
        if (!result.HasResult) Capture(data.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken cancellationToken = default) => new(SavingChanges(data, result));

    public override int SavedChanges(SaveChangesCompletedEventData data, int result) => Publish(data.Context, result);
    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
        CancellationToken cancellationToken = default) => new(Publish(data.Context, result));

    // One occurrence per kind per save. Bulk edits, key replacements and cascading
    // deletes must not fan out into thousands of separate notifications.
    private static void Classify(EntityEntry entry, HashSet<Activity> changes)
    {
        var added = entry.State == EntityState.Added;
        var modified = entry.State == EntityState.Modified;
        bool Changed(string name) => modified && entry.Property(name) is { IsModified: true } p &&
            !Equals(p.OriginalValue, p.CurrentValue);
        bool Config(params string[] ignored) => !modified || entry.Properties.Any(p =>
            p.IsModified && p.Metadata.Name is not ("UpdatedAtUtc" or "UpdatedAt" or "UpdatedUtc") &&
            !ignored.Contains(p.Metadata.Name) && !Equals(p.CurrentValue, p.OriginalValue));

        switch (entry.Entity)
        {
            case ManagedHostEntity host:
                if (Config(nameof(host.LastSeenUtc), nameof(host.LastConnectionTestStatus), nameof(host.OperatingStatus)))
                    changes.Add(Activity.HostChanged);
                if (Changed(nameof(host.OperatingStatus)))
                {
                    if ((HostOperatingStatus)host.OperatingStatus is HostOperatingStatus.Offline or HostOperatingStatus.Degraded)
                        changes.Add(Activity.HostDown);
                    else if ((HostOperatingStatus)host.OperatingStatus == HostOperatingStatus.Online &&
                             (HostOperatingStatus)(int)entry.Property(nameof(host.OperatingStatus)).OriginalValue! is HostOperatingStatus.Degraded or HostOperatingStatus.Offline)
                        changes.Add(Activity.HostUp);
                }
                if (Changed(nameof(host.LastConnectionTestStatus)))
                {
                    var prior = (ConnectionTestStatus)(int)entry.Property(nameof(host.LastConnectionTestStatus)).OriginalValue!;
                    switch ((ConnectionTestStatus)host.LastConnectionTestStatus)
                    {
                        case ConnectionTestStatus.TimedOut: changes.Add(Activity.HostDown); break;
                        case ConnectionTestStatus.Failed or ConnectionTestStatus.InvalidConfiguration:
                            changes.Add(Activity.HostTestFailed); break;
                        case ConnectionTestStatus.Succeeded when prior is ConnectionTestStatus.TimedOut or ConnectionTestStatus.Failed or ConnectionTestStatus.InvalidConfiguration:
                            changes.Add(Activity.HostUp); break;
                    }
                }
                break;
            case SecurityUserEntity user:
                if (!modified) changes.Add(Activity.AccountChange);
                if (Changed(nameof(user.IsEnabled))) changes.Add(Activity.AccountAccess);
                if (Changed(nameof(user.LastLoginAtUtc)) && user.LastLoginAtUtc.HasValue) changes.Add(Activity.Login);
                if (Changed(nameof(user.SshAuthenticationMode)) || Changed(nameof(user.AuthorizedKeyEntries)) ||
                    Changed(nameof(user.OtpSecretReference)) || Changed(nameof(user.PasswordChangedAtUtc)) ||
                    Changed(nameof(user.DomainOtpSecretReferencesJson))) changes.Add(Activity.Authentication);
                break;
            case LocalUserAccessPolicyEntity when Config(): changes.Add(Activity.AccessPolicy); break;
            case SecurityPasskeyCredentialEntity when !modified: changes.Add(Activity.Passkey); break;
            case SavedConnectionCredentialEntity or UserManagedHostCredentialProfileEntity when Config():
                changes.Add(Activity.Credentials); break;
            case TrustedNetworkEntryEntity when Config(): changes.Add(Activity.TrustChange); break;
            case RemoteDesktopConnectionEntity when Config(): changes.Add(Activity.DesktopProfile); break;
            case CaddyProxyRouteEntity or EdgeGatewaySettingsEntity when Config(): changes.Add(Activity.EdgeRoute); break;
            case EdgeGatewayRouteEntity route:
                if (Config(nameof(route.LastTestStatus), nameof(route.LastTestMessage))) changes.Add(Activity.EdgeRoute);
                if (Changed(nameof(route.LastTestStatus)))
                {
                    if ((EdgeGatewayDiagnosticStatus)route.LastTestStatus == EdgeGatewayDiagnosticStatus.Broken)
                        changes.Add(Activity.EdgeFailed);
                    if ((EdgeGatewayDiagnosticStatus)route.LastTestStatus == EdgeGatewayDiagnosticStatus.Good &&
                        (int)entry.Property(nameof(route.LastTestStatus)).OriginalValue! == (int)EdgeGatewayDiagnosticStatus.Broken)
                        changes.Add(Activity.EdgeHealthy);
                }
                break;
            case EdgeGatewayAuditEntryEntity audit when added && (EdgeGatewayDecision)audit.Decision is EdgeGatewayDecision.Denied or EdgeGatewayDecision.Blocked:
                changes.Add(Activity.EdgeDenied); break;
            case EdgeGatewayTemporaryIpApprovalGrantEntity when added: changes.Add(Activity.EdgeAccess); break;
            case CloudflareSettingsEntity or ExposedServiceConfigEntity when Config(): changes.Add(Activity.Tunnel); break;
            case HomeLabInstallationEntity lab:
                if (lab.AppId == HomeLabProxySettings.AppId && Config(nameof(lab.HealthDetail), nameof(lab.HealthState)))
                    changes.Add(Activity.ProxyChange);
                if (!modified) changes.Add(Activity.LabInstall);
                if (Changed(nameof(lab.HealthState)))
                {
                    var previous = (HomeLabHealthState)(int)entry.Property(nameof(lab.HealthState)).OriginalValue!;
                    switch ((HomeLabHealthState)lab.HealthState)
                    {
                        case HomeLabHealthState.Stopped: changes.Add(Activity.LabStopped); break;
                        case HomeLabHealthState.Failed or HomeLabHealthState.Blocked or HomeLabHealthState.Degraded:
                            changes.Add(Activity.LabFailed); break;
                        case HomeLabHealthState.Healthy when previous is HomeLabHealthState.Failed or HomeLabHealthState.Blocked or HomeLabHealthState.Degraded:
                            changes.Add(Activity.LabRecovery); break;
                    }
                }
                break;
            case StorageResizeOperationEntity resize when added || Changed(nameof(resize.State)):
                switch ((StorageOperationState)resize.State)
                {
                    case StorageOperationState.Running: changes.Add(Activity.ResizeStarted); break;
                    case StorageOperationState.Completed: changes.Add(Activity.ResizeCompleted); break;
                    case StorageOperationState.Failed or StorageOperationState.RecoveryRequired: changes.Add(Activity.ResizeFailed); break;
                }
                break;
            case HostUpdateScheduleEntity when Config("LastRunAtUtc", "LastRunSummary", "LastRunDayKey"): changes.Add(Activity.UpdateSchedule); break;
            case ScheduledTaskEntity when Config(): changes.Add(Activity.ScheduleChange); break;
            case SavedCommandEntity when Config(): changes.Add(Activity.RunbookChange); break;
            case SambaShareEntity when Config(): changes.Add(Activity.ShareChanged); break;
            case LinuxShareUserEntity or LinuxShareGroupEntity when Config(): changes.Add(Activity.ShareIdentity); break;
            case RemoteShareMountEntity or SshfsMountEntity when Config(): changes.Add(Activity.MountChanged); break;
            case MediaLibraryRootEntity or MediaLibrarySettingsEntity when Config(): changes.Add(Activity.MediaSettings); break;
            case SftpHostSettingsEntity when Config(): changes.Add(Activity.SftpChange); break;
            case SftpManagedUserEntity or SftpPublicKeyEntity when Config(): changes.Add(Activity.SftpUser); break;
            case SftpApiClient when Config(): changes.Add(Activity.SftpApi); break;
            case SftpAuditEntryEntity sftp when added: changes.Add(sftp.Success ? Activity.SftpSuccess : Activity.SftpFailed); break;
            case MessagingEmailSettingsEntity when Config("LastVerifiedAtUtc"): changes.Add(Activity.EmailSettings); break;
            case MailRelayDomainEntity or MailRelayClientEntity when Config("LastUsedUtc"): changes.Add(Activity.RelayChange); break;
            case MailRelayConfigurationEntity relay:
                if (Config("LastPublicIpCheckUtc", "LastPublicIpChangeUtc", "PublicIpMonitorStatus", "PublicIpMonitorDetail"))
                    changes.Add(Activity.RelayChange);
                if (Changed(nameof(relay.LastPublicIpChangeUtc)) && relay.LastPublicIpChangeUtc.HasValue) changes.Add(Activity.RelayIp);
                if (Changed(nameof(relay.PublicIpMonitorStatus)))
                {
                    var previous = (MailRelayPublicIpMonitorStatus)(int)entry.Property(nameof(relay.PublicIpMonitorStatus)).OriginalValue!;
                    if ((MailRelayPublicIpMonitorStatus)relay.PublicIpMonitorStatus is MailRelayPublicIpMonitorStatus.Warning or MailRelayPublicIpMonitorStatus.Error)
                        changes.Add(Activity.RelayWarning);
                    else if ((MailRelayPublicIpMonitorStatus)relay.PublicIpMonitorStatus is MailRelayPublicIpMonitorStatus.Healthy or MailRelayPublicIpMonitorStatus.Updated &&
                        previous is MailRelayPublicIpMonitorStatus.Warning or MailRelayPublicIpMonitorStatus.Error)
                        changes.Add(Activity.RelayRecovery);
                }
                break;
            case AiApprovalRequestEntity when added: changes.Add(Activity.AiApproval); break;
            case AiApprovalDecisionEntity decision when added:
                if ((AiApprovalState)decision.State == AiApprovalState.Approved) changes.Add(Activity.AiDecision);
                if ((AiApprovalState)decision.State is AiApprovalState.Denied or AiApprovalState.Blocked) changes.Add(Activity.AiDenied);
                break;
            case AiToolResultEntity tool when added || Changed(nameof(tool.Outcome)):
                if ((AiExecutionOutcome)tool.Outcome == AiExecutionOutcome.Succeeded) changes.Add(Activity.AiSuccess);
                if ((AiExecutionOutcome)tool.Outcome == AiExecutionOutcome.Failed) changes.Add(Activity.AiFailed);
                break;
            case LocalAiAuditEntryEntity local when added && !local.Succeeded: changes.Add(Activity.LocalAiError); break;
            case LocalAiEngineSettingsEntity or AiProviderSettingsEntity when Config("LastSharedAtUtc"): changes.Add(Activity.AiProvider); break;
            case PortalConnectionSettingsEntity portal when !modified || Changed(nameof(portal.IsEnabled)) || Changed(nameof(portal.PortalInstanceId)):
                changes.Add(Activity.PortalChange); break;
        }
    }
}
