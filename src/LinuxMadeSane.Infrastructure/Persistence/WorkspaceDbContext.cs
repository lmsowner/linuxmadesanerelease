// Copyright (c) 2026 LMS Developer. All rights reserved.
// Applicable licence and release scope: see LICENSE.md for details.

using LinuxMadeSane.Core.Models;
using LinuxMadeSane.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace LinuxMadeSane.Infrastructure.Persistence;

// Shares the LMS database and credential implementations. Separate tables keep consumer
// credentials outside the administrator account lookup, including after a downgrade.
public sealed class WorkspaceDbContext(DbContextOptions<WorkspaceDbContext> options) : DbContext(options)
{
    public DbSet<WorkspaceResource> Resources => Set<WorkspaceResource>();
    public DbSet<WorkspaceAssignment> Assignments => Set<WorkspaceAssignment>();
    public DbSet<WorkspaceGroupMember> Members => Set<WorkspaceGroupMember>();
    public DbSet<WorkspaceGroup> Groups => Set<WorkspaceGroup>();
    public DbSet<WorkspaceVisit> Visits => Set<WorkspaceVisit>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkspaceOtpStep>().ToTable("workspace_otp_steps").HasKey(o => o.UserId);
        modelBuilder.Entity<WorkspaceLogin>().ToTable("workspace_logins").HasKey(s => s.Id);
        modelBuilder.Entity<WorkspaceRemoteLease>().ToTable("workspace_remote_leases").HasKey(l => l.Id);
        modelBuilder.Entity<WorkspaceRemoteLease>().HasOne<WorkspaceLogin>().WithMany().HasForeignKey(l => l.SessionId);
        modelBuilder.Entity<WorkspaceLogin>().HasIndex(s => s.Expires);
        modelBuilder.Entity<WorkspaceGrant>().ToTable("workspace_grants").HasKey(g => g.Hash);
        modelBuilder.Entity<WorkspaceGrant>().HasOne<WorkspaceLogin>().WithMany().HasForeignKey(g => g.SessionId);
        modelBuilder.Entity<WorkspaceGrant>().HasIndex(g => g.Expires);
        ConfigureIdentity(modelBuilder, "workspace_users", "workspace_passkeys");
        modelBuilder.Entity<WorkspaceResource>().ToTable("workspace_resources").HasKey(r => r.Id);
        modelBuilder.Entity<WorkspaceGroup>().ToTable("workspace_groups").HasKey(g => g.Id);
        modelBuilder.Entity<WorkspaceGroup>().HasIndex(g => g.Name).IsUnique();
        var members = modelBuilder.Entity<WorkspaceGroupMember>();
        members.ToTable("workspace_group_members").HasKey(m => new { m.UserId, m.GroupId });
        members.HasOne<SecurityUserEntity>().WithMany().HasForeignKey(m => m.UserId);
        members.HasOne<WorkspaceGroup>().WithMany().HasForeignKey(m => m.GroupId);
        var assignments = modelBuilder.Entity<WorkspaceAssignment>();
        assignments.ToTable("workspace_assignments").HasKey(a => new { a.ResourceId, a.SubjectId, a.IsGroup });
        assignments.HasOne<WorkspaceResource>().WithMany().HasForeignKey(a => a.ResourceId);
        var visits = modelBuilder.Entity<WorkspaceVisit>();
        visits.ToTable("workspace_visits").HasKey(v => new { v.UserId, v.ResourceId });
        visits.HasOne<SecurityUserEntity>().WithMany().HasForeignKey(v => v.UserId);
        visits.HasOne<WorkspaceResource>().WithMany().HasForeignKey(v => v.ResourceId);
    }

    internal static void ConfigureIdentity(ModelBuilder modelBuilder, string usersTable, string passkeysTable)
    {
        modelBuilder.Entity<SecurityUserEntity>(entity =>
        {
            entity.ToTable(usersTable);
            entity.HasKey(user => user.Id);
            entity.Property(user => user.Email).HasMaxLength(255);
            entity.Property(user => user.NormalizedEmail).HasMaxLength(255);
            entity.Property(user => user.LinuxUsername).HasMaxLength(64);
            entity.Property(user => user.SessionLifetimeMinutes).HasDefaultValue(SecuritySessionPolicy.DefaultSessionLifetimeMinutes);
            entity.Property(user => user.AuthorizedKeyEntries).HasColumnType("TEXT");
            entity.Property(user => user.OtpSecretReference).HasMaxLength(255);
            entity.HasIndex(user => user.NormalizedEmail).IsUnique();
        });

        modelBuilder.Entity<SecurityPasskeyCredentialEntity>(entity =>
        {
            entity.ToTable(passkeysTable);
            entity.HasKey(credential => credential.Id);
            entity.Property(credential => credential.CredentialId).HasMaxLength(1024);
            entity.Property(credential => credential.PublicKey).HasColumnType("TEXT");
            entity.Property(credential => credential.UserHandle).HasMaxLength(256);
            entity.Property(credential => credential.FriendlyName).HasMaxLength(160);
            entity.HasIndex(credential => credential.CredentialId).IsUnique();
            entity.HasIndex(credential => credential.UserId);
            entity.HasOne(credential => credential.User)
                .WithMany()
                .HasForeignKey(credential => credential.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

    }
}

public sealed class WorkspaceResource
{
    // References the existing Edge Gateway route or saved desktop connection by stable ID.
    public Guid Id { get; set; }
    public bool Desktop { get; set; }
    public bool AllowPortal { get; set; }
    public bool Enabled { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Icon { get; set; } = "";
    public bool RequireFreshLogin { get; set; }
    public bool ForwardIdentity { get; set; }
    public string Category { get; set; } = "";
    public bool OpenNewTab { get; set; } = true;
}
public sealed class WorkspaceAssignment
{
    public Guid ResourceId { get; set; }
    public Guid SubjectId { get; set; }
    public bool IsGroup { get; set; }
}
public sealed class WorkspaceGroup
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}
public sealed class WorkspaceGroupMember
{
    public Guid UserId { get; set; }
    public Guid GroupId { get; set; }
}
public sealed class WorkspaceVisit
{
    public Guid UserId { get; set; }
    public Guid ResourceId { get; set; }
    public bool Favourite { get; set; }
    public DateTimeOffset? LastOpenedUtc { get; set; }
}

public sealed class WorkspaceOtpStep
{
    public Guid UserId { get; set; }
    public long Step { get; set; }
}
public sealed class WorkspaceLogin
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public long Expires { get; set; }
    public long IdleUntil { get; set; }
}
public sealed class WorkspaceGrant
{
    public string Hash { get; set; } = "";
    public Guid SessionId { get; set; }
    public Guid ResourceId { get; set; }
    public string Host { get; set; } = "";
    public long Expires { get; set; }
}

public sealed class WorkspaceRemoteLease
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid InstanceId { get; set; }
    public Guid ResourceId { get; set; }
}
