using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using ScrumPilot.Data.Models;
using ScrumPilot.Shared.Models;

namespace ScrumPilot.Data.Context;

public sealed class TenantMetadata
{
    public int Id { get; set; } = 1;
    public int OrganizationId { get; set; }
    public required string StorageKey { get; set; }
}

/// <summary>One organization's work. Identity references are scalar, never foreign keys.</summary>
public sealed partial class OrganizationContext(DbContextOptions<OrganizationContext> options)
    : ScrumPilotContext(options)
{
    internal IDisposable? StorageLease { get; set; }
    public bool HasStorageLease => StorageLease != null;
    public void ReleaseLease() { StorageLease?.Dispose(); StorageLease = null; }
    public void AdoptLease(OrganizationContext source) { StorageLease = source.StorageLease; source.StorageLease = null; }
    public override void Dispose() { base.Dispose(); StorageLease?.Dispose(); StorageLease = null; }
    public override async ValueTask DisposeAsync() { await base.DisposeAsync(); StorageLease?.Dispose(); StorageLease = null; }
    public DbSet<TenantMetadata> TenantMetadata => Set<TenantMetadata>();
    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        ConfigurePlanning(model);
        ConfigurePlanningArtifactReviews(model);
        foreach (var table in ScrumPilot.Data.Migrations.Organization.OrganizationPlanningSql.HistoryTables)
        {
            var entity = model.Model.GetEntityTypes().Single(e => e.GetTableName() == table);
            model.Entity(entity.ClrType).ToTable(table, t => t.UseSqlOutputClause(false));
        }
        model.Ignore<GitHubWebhookDelivery>();
        model.Ignore<PullRequestScopeAttempt>();
        model.Entity<Project>().Ignore(x => x.Organization);
        foreach (var type in new[] { typeof(ApplicationUser), typeof(IdentityRole),
            typeof(IdentityUserRole<string>), typeof(IdentityUserClaim<string>),
            typeof(IdentityUserLogin<string>), typeof(IdentityUserToken<string>),
            typeof(IdentityRoleClaim<string>), typeof(Organization),
            typeof(OrganizationMembership), typeof(OrganizationInvitation) })
            model.Ignore(type);
        model.Entity<TenantMetadata>().ToTable("TenantMetadata", t =>
        {
            t.HasCheckConstraint("CK_Metadata_Singleton", "Id = 1");
            t.UseSqlOutputClause(false);
        });
        model.Entity<TenantMetadata>().HasKey(x => x.Id);
        model.Entity<TenantMetadata>().Property(x => x.Id).ValueGeneratedNever();
        model.Entity<TenantMetadata>().Property(x => x.StorageKey).IsRequired();
        model.Entity<TenantMetadata>().Property(x => x.StorageKey).HasMaxLength(32);
        model.Entity<ProjectMembership>().Property(x => x.UserId).HasMaxLength(450);
        model.Entity<UserDashboardPreference>().Property(x => x.UserId).HasMaxLength(450);
        model.Entity<ProjectMembership>().Property(x => x.MembershipInstanceId).IsRequired();
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        if (NeedsWorkNumbers())
        {
            using var transaction = Database.CurrentTransaction is null ? Database.BeginTransaction() : null;
            AllocateWorkNumbersAsync(CancellationToken.None).GetAwaiter().GetResult();
            PrepareTenantChanges();
            var count = base.SaveChanges(acceptAllChangesOnSuccess);
            transaction?.Commit();
            return count;
        }
        PrepareTenantChanges();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (NeedsWorkNumbers())
        {
            await using var transaction = Database.CurrentTransaction is null
                ? await Database.BeginTransactionAsync(cancellationToken) : null;
            await AllocateWorkNumbersAsync(cancellationToken);
            PrepareTenantChanges();
            var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return count;
        }
        PrepareTenantChanges();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void PrepareTenantChanges()
    {
        if (ChangeTracker.Entries<TenantMetadata>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Tenant storage identity is immutable.");
        PreparePlanningChanges();
        PreparePlanningArtifactReviews();
    }
}
