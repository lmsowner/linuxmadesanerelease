// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Abstractions;
using LinuxMadeSane.Core.Enums;
using LinuxMadeSane.Core.Models.Ai;

namespace LinuxMadeSane.Infrastructure.Services;

public sealed class LinuxMadeSaneAiToolRegistry : IAiToolRegistry
{
    private static readonly IReadOnlyList<AiToolDefinition> Definitions =
    [
        CreateDefinition<ListServersToolRequest, ListServersToolResponse>(
            AiToolNames.ListServers,
            "List the Linux servers available to the current AI chat, including attachment state and connection posture.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "IManagedHostStore"),
        CreateDefinition<GetServerSummaryToolRequest, GetServerSummaryToolResponse>(
            AiToolNames.GetServerSummary,
            "Return the saved Linux Made Sane summary for a specific server, including SSH capability metadata without exposing secrets.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "IManagedHostStore"),
        CreateDefinition<GetServerHealthToolRequest, GetServerHealthToolResponse>(
            AiToolNames.GetServerHealth,
            "Collect a lightweight live health snapshot from a Linux server over SSH.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            true,
            "ICommandExecutionService"),
        CreateDefinition<ListServicesToolRequest, ListServicesToolResponse>(
            AiToolNames.ListServices,
            "List systemd services on a Linux server over SSH.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            true,
            "ICommandExecutionService"),
        CreateDefinition<RestartServiceToolRequest, RestartServiceToolResponse>(
            AiToolNames.RestartService,
            "Restart a named systemd service on a Linux server.",
            AiActionRiskLevel.MediumRiskMutation,
            AiApprovalRequirement.UserConfirmation,
            true,
            "ICommandExecutionService"),
        CreateDefinition<BrowseDirectoryToolRequest, BrowseDirectoryToolResponse>(
            AiToolNames.BrowseDirectory,
            "Browse a remote directory over SFTP using the server's stored Linux Made Sane credentials.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "ISftpFileBrowsingService"),
        CreateDefinition<ReadFileToolRequest, ReadFileToolResponse>(
            AiToolNames.ReadFile,
            "Read the contents of a remote file over SFTP using the server's stored Linux Made Sane credentials.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "ISftpFileBrowsingService"),
        CreateDefinition<RunCommandToolRequest, RunCommandToolResponse>(
            AiToolNames.RunCommand,
            "Run an arbitrary shell command on a Linux server over SSH.",
            AiActionRiskLevel.Privileged,
            AiApprovalRequirement.AdminApproval,
            true,
            "ICommandExecutionService",
            supportsRememberDecision: false),
        CreateDefinition<WriteFileWithConfirmationToolRequest, WriteFileWithConfirmationToolResponse>(
            AiToolNames.WriteFileWithConfirmation,
            "Write text content to a remote file over SFTP after explicit approval.",
            AiActionRiskLevel.HighRiskMutation,
            AiApprovalRequirement.UserConfirmation,
            false,
            "ISftpFileBrowsingService"),
        CreateDefinition<InstallPackageWithConfirmationToolRequest, InstallPackageWithConfirmationToolResponse>(
            AiToolNames.InstallPackageWithConfirmation,
            "Install packages with apt-get on a Linux server after explicit approval.",
            AiActionRiskLevel.Privileged,
            AiApprovalRequirement.AdminApproval,
            true,
            "ICommandExecutionService",
            supportsRememberDecision: false),
        CreateDefinition<SearchWebToolRequest, SearchWebToolResponse>(
            AiToolNames.SearchWeb,
            "Search the public web when local LMS evidence is insufficient. Prefer official vendor documentation, GitHub issues/releases, and other primary sources; use the returned URLs as leads and verify them against the local installation.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "IWebResearchService"),
        CreateDefinition<FetchWebPageToolRequest, FetchWebPageToolResponse>(
            AiToolNames.FetchWebPage,
            "Retrieve a public documentation or issue page selected during research. Use this to read the relevant primary-source details before forming a diagnosis; it does not change the local machine.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "IWebResearchService"),
        CreateDefinition<InspectHomeLabToolRequest, InspectHomeLabToolResponse>(
            AiToolNames.InspectHomeLab,
            "Inspect LMS-managed Home Lab apps, VPN gateways, health, secured routing, local access routes, and available HomeLab Recipes without exposing secrets.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "IHomeLabService"),
        CreateDefinition<InspectHomeLabApplicationConfigToolRequest, InspectHomeLabApplicationConfigToolResponse>(
            AiToolNames.InspectHomeLabApplicationConfig,
            "Inspect small text files in one app's LMS-declared persistent configuration mounts. Returns redacted content and file hashes; never exposes databases, arbitrary container paths, or likely secrets.",
            AiActionRiskLevel.ReadOnly,
            AiApprovalRequirement.AutoRun,
            false,
            "IHomeLabService"),
        CreateDefinition<RepairHomeLabApplicationConfigToolRequest, RepairHomeLabApplicationConfigToolResponse>(
            AiToolNames.RepairHomeLabApplicationConfig,
            "Replace one exact value in one inspected LMS app configuration file. Requires a matching file hash, creates a backup, restarts only the selected app, verifies health and local access, and rolls back automatically on failure.",
            AiActionRiskLevel.HighRiskMutation,
            AiApprovalRequirement.UserConfirmation,
            false,
            "IHomeLabService",
            supportsRememberDecision: false),
        CreateDefinition<RepairHomeLabInstallationToolRequest, RepairHomeLabInstallationToolResponse>(
            AiToolNames.RepairHomeLabInstallation,
            "Repair and verify one LMS-managed Home Lab installation by ID. The repair reconciles the app with its catalog and saved LMS state, reapplying generic runtime requirements such as shared-network host resolution, managed environment, routes, port bindings, volumes, and health checks. An explicit repair may recreate an apparently healthy app when its health check does not cover the reported symptom. A VPN-routed app is repaired alone unless security checks prove the shared gateway is faulty. Can restore saved pre-edit container settings. Never exposes stored secrets or raw logs.",
            AiActionRiskLevel.HighRiskMutation,
            AiApprovalRequirement.UserConfirmation,
            false,
            "IHomeLabService",
            supportsRememberDecision: false),
        CreateDefinition<ApplyHomeLabPromptRecipeToolRequest, ApplyHomeLabPromptRecipeToolResponse>(
            AiToolNames.ApplyHomeLabPromptRecipe,
            "Apply or repair a deployable HomeLab Recipe through LMS-managed app, VPN, Caddy, storage, health, and networking services. Never accepts VPN credentials.",
            AiActionRiskLevel.HighRiskMutation,
            AiApprovalRequirement.UserConfirmation,
            false,
            "IHomeLabService",
            supportsRememberDecision: false),
        CreateDefinition<RollbackSafeChangeToolRequest, RollbackSafeChangeToolResponse>(
            AiToolNames.RollbackSafeChange,
            "Rollback a previously snapshotted Deep Fix change after approval.",
            AiActionRiskLevel.HighRiskMutation,
            AiApprovalRequirement.UserConfirmation,
            true,
            "IAiSafeChangeService",
            supportsRememberDecision: false,
            isProviderVisible: false)
    ];

    public IReadOnlyList<AiToolDefinition> ListPublishedTools(
        AiChatThread thread,
        IReadOnlyList<AiAttachedServer> attachedServers) =>
        thread.TrustProfile.ToolsDisabled ? [] : Definitions.Where(definition => definition.IsProviderVisible).ToArray();

    public AiToolDefinition? FindTool(string toolName) =>
        Definitions.FirstOrDefault(definition => definition.Name.Equals(toolName, StringComparison.OrdinalIgnoreCase));

    private static AiToolDefinition CreateDefinition<TRequest, TResponse>(
        string name,
        string description,
        AiActionRiskLevel riskLevel,
        AiApprovalRequirement minimumRequirement,
        bool requiresCommandPreview,
        string executionPath,
        bool supportsRememberDecision = true,
        bool isProviderVisible = true)
        where TRequest : IAiToolRequest
        where TResponse : IAiToolResponse =>
        new(
            name,
            description,
            typeof(TRequest),
            typeof(TResponse),
            new AiToolApprovalMetadata(
                riskLevel,
                minimumRequirement,
                requiresCommandPreview,
                minimumRequirement is not AiApprovalRequirement.AutoRun,
                supportsRememberDecision && minimumRequirement is not AiApprovalRequirement.AutoRun),
            executionPath,
            isProviderVisible);
}
