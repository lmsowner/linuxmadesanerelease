// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

namespace LinuxMadeSane.Connect.Protocol.Models;

public sealed record WorkspaceCatalogue(Guid OrganizationId, Guid MachineId, string Origin, WorkspaceEntry[] Resources, Guid[]? ActiveDesktopLeases = null);
public sealed record WorkspaceEntry(Guid Id, string Name, string Description, string Category, bool Desktop,bool RequireFreshLogin = false);
