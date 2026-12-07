using BuildingBlocks.Infrastructure.Persistence;
using Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Core.Infrastructure.Persistence;

public sealed class WorkspaceActivityProjection
{
    public Guid WorkspaceId { get; set; }
    public string SourceModule { get; set; } = string.Empty;
    public DateTimeOffset LastActivityAtUtc { get; set; }
}

public sealed class CoreDbContext(DbContextOptions<CoreDbContext> options) : ModuleDbContextBase(options)
{
    public const string SchemaName = "core";

    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceModule> WorkspaceModules => Set<WorkspaceModule>();
    public DbSet<WorkspaceMember> WorkspaceMembers => Set<WorkspaceMember>();
    public DbSet<WorkspaceNote> WorkspaceNotes => Set<WorkspaceNote>();
    public DbSet<MemberInvite> MemberInvites => Set<MemberInvite>();
    public DbSet<WorkspaceActivityProjection> WorkspaceActivityProjections => Set<WorkspaceActivityProjection>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasDefaultSchema(SchemaName);
        ConfigureBuildingBlocksEntities(modelBuilder);

        modelBuilder.Entity<Workspace>(entity =>
        {
            entity.ToTable("workspaces");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.TimeZone).HasMaxLength(64).IsRequired();

            entity.HasMany(x => x.Modules)
                .WithOne()
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(x => x.Members)
                .WithOne()
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(x => x.Notes)
                .WithOne()
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(x => x.Invites)
                .WithOne()
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.Modules).UsePropertyAccessMode(PropertyAccessMode.Field);
            entity.Navigation(x => x.Members).UsePropertyAccessMode(PropertyAccessMode.Field);
            entity.Navigation(x => x.Notes).UsePropertyAccessMode(PropertyAccessMode.Field);
            entity.Navigation(x => x.Invites).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<WorkspaceModule>(entity =>
        {
            entity.ToTable("workspace_modules");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.ModuleName).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.WorkspaceId, x.ModuleName }).IsUnique();
        });

        modelBuilder.Entity<WorkspaceMember>(entity =>
        {
            entity.ToTable("workspace_members");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Alias).HasMaxLength(80).IsRequired();
            entity.Property(x => x.NormalizedAlias).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Role).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.HasIndex(x => new { x.WorkspaceId, x.NormalizedAlias }).IsUnique();
            entity.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<WorkspaceNote>(entity =>
        {
            entity.ToTable("workspace_notes");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Content).HasMaxLength(1000).IsRequired();
            entity.Property(x => x.CreatedByUserId).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => new { x.WorkspaceId, x.MemberId });
        });

        modelBuilder.Entity<MemberInvite>(entity =>
        {
            entity.ToTable("member_invites");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Code).HasMaxLength(32).IsRequired();
            entity.Property(x => x.ClaimedByUserId).HasMaxLength(128);
            entity.HasIndex(x => x.Code).IsUnique();
        });

        modelBuilder.Entity<WorkspaceActivityProjection>(entity =>
        {
            entity.ToTable("workspace_activity_projections");
            entity.HasKey(x => new { x.WorkspaceId, x.SourceModule });
            entity.Property(x => x.SourceModule).HasMaxLength(64).IsRequired();
        });
    }
}

public sealed class CoreDbContextFactory : IDesignTimeDbContextFactory<CoreDbContext>
{
    public CoreDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<CoreDbContext>();
        optionsBuilder.UseNpgsql(
            "Host=localhost;Database=coredb;Username=postgres;Password=postgres",
            npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", CoreDbContext.SchemaName));
        return new CoreDbContext(optionsBuilder.Options);
    }
}
