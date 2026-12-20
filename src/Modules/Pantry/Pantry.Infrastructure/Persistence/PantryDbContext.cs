using BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Pantry.Domain;

namespace Pantry.Infrastructure.Persistence;

public sealed class PantryDbContext(DbContextOptions<PantryDbContext> options) : ModuleDbContextBase(options)
{
    public const string SchemaName = "pantry";

    public DbSet<PantryWorkspaceProjection> Workspaces => Set<PantryWorkspaceProjection>();
    public DbSet<PantryMemberProjection> Members => Set<PantryMemberProjection>();
    public DbSet<HouseholdItem> HouseholdItems => Set<HouseholdItem>();
    public DbSet<ShoppingTrip> ShoppingTrips => Set<ShoppingTrip>();
    public DbSet<ShoppingTripItem> ShoppingTripItems => Set<ShoppingTripItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasDefaultSchema(SchemaName);
        ConfigureBuildingBlocksEntities(modelBuilder);

        modelBuilder.Entity<PantryWorkspaceProjection>(entity =>
        {
            entity.ToTable("workspace_projections");
            entity.HasKey(x => x.WorkspaceId);
            entity.Property(x => x.WorkspaceId).ValueGeneratedNever();
        });

        modelBuilder.Entity<PantryMemberProjection>(entity =>
        {
            entity.ToTable("member_projections");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.Property(x => x.Alias).HasMaxLength(100).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(32).IsRequired();
            entity.HasIndex(x => new { x.WorkspaceId, x.UserId });
        });

        modelBuilder.Entity<HouseholdItem>(entity =>
        {
            entity.ToTable("household_items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.NormalizedName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.StockLevel).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(x => x.ShoppingListNote).HasMaxLength(300);
            entity.Property(x => x.Notes).HasMaxLength(500);
            entity.HasIndex(x => new { x.WorkspaceId, x.NormalizedName }).IsUnique();
            entity.HasIndex(x => new { x.WorkspaceId, x.OnShoppingList });
        });

        modelBuilder.Entity<ShoppingTrip>(entity =>
        {
            entity.ToTable("shopping_trips");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Title).HasMaxLength(160).IsRequired();
            entity.Property(x => x.StoreName).HasMaxLength(120);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
            entity.Property(x => x.PayerAccount).HasMaxLength(64);
            entity.HasIndex(x => new { x.WorkspaceId, x.Status, x.StartedAtUtc });

            entity.HasMany(x => x.Items)
                .WithOne()
                .HasForeignKey(x => x.ShoppingTripId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.Items).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<ShoppingTripItem>(entity =>
        {
            entity.ToTable("shopping_trip_items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.ItemNameSnapshot).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Notes).HasMaxLength(300);
            entity.HasIndex(x => new { x.ShoppingTripId, x.HouseholdItemId }).IsUnique();
        });
    }
}

public sealed class PantryDbContextDesignTimeFactory : IDesignTimeDbContextFactory<PantryDbContext>
{
    public PantryDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<PantryDbContext>();
        optionsBuilder.UseNpgsql(
            "Host=localhost;Database=pantrydb;Username=postgres;Password=postgres",
            npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", PantryDbContext.SchemaName));
        return new PantryDbContext(optionsBuilder.Options);
    }
}
