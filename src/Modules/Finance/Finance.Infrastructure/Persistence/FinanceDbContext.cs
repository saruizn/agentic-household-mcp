using BuildingBlocks.Infrastructure.Persistence;
using Finance.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Finance.Infrastructure.Persistence;

public sealed class FinanceDbContext(DbContextOptions<FinanceDbContext> options) : ModuleDbContextBase(options)
{
    public const string SchemaName = "finance";

    public DbSet<FinanceWorkspaceConfig> WorkspaceConfigs => Set<FinanceWorkspaceConfig>();
    public DbSet<DefaultSplitWeight> DefaultSplitWeights => Set<DefaultSplitWeight>();
    public DbSet<WorkspaceMemberProjection> MemberProjections => Set<WorkspaceMemberProjection>();
    public DbSet<Expense> Expenses => Set<Expense>();
    public DbSet<ExpensePayer> ExpensePayers => Set<ExpensePayer>();
    public DbSet<ExpenseLine> ExpenseLines => Set<ExpenseLine>();
    public DbSet<ExpenseLineAllocation> ExpenseLineAllocations => Set<ExpenseLineAllocation>();
    public DbSet<Settlement> Settlements => Set<Settlement>();
    public DbSet<RecurringExpenseRule> RecurringRules => Set<RecurringExpenseRule>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasDefaultSchema(SchemaName);
        ConfigureBuildingBlocksEntities(modelBuilder);

        modelBuilder.Entity<FinanceWorkspaceConfig>(entity =>
        {
            entity.ToTable("workspace_configs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.WorkspaceName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            entity.Property(x => x.DefaultSplitRule).HasConversion<string>().HasMaxLength(32).IsRequired();

            entity.HasMany(x => x.DefaultWeights)
                .WithOne()
                .HasForeignKey(x => x.WorkspaceId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.DefaultWeights).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<DefaultSplitWeight>(entity =>
        {
            entity.ToTable("default_split_weights");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Weight).HasPrecision(18, 6);
            entity.HasIndex(x => new { x.WorkspaceId, x.MemberId }).IsUnique();
        });

        modelBuilder.Entity<WorkspaceMemberProjection>(entity =>
        {
            entity.ToTable("member_projections");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Alias).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Role).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(32).IsRequired();
            entity.Property(x => x.UserId).HasMaxLength(128);
            entity.HasIndex(x => x.WorkspaceId);
            entity.HasIndex(x => new { x.WorkspaceId, x.UserId });
        });

        modelBuilder.Entity<Expense>(entity =>
        {
            entity.ToTable("expenses");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Title).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Category).HasMaxLength(80);
            entity.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            entity.Property(x => x.SourceRef).HasMaxLength(200);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.VoidReason).HasMaxLength(400);
            entity.HasIndex(x => x.WorkspaceId);
            entity.HasIndex(x => new { x.WorkspaceId, x.SourceRef });

            entity.HasMany(x => x.Payers)
                .WithOne()
                .HasForeignKey(x => x.ExpenseId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(x => x.Lines)
                .WithOne()
                .HasForeignKey(x => x.ExpenseId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.Payers).UsePropertyAccessMode(PropertyAccessMode.Field);
            entity.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<ExpensePayer>(entity =>
        {
            entity.ToTable("expense_payers");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Account).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => x.ExpenseId);
        });

        modelBuilder.Entity<ExpenseLine>(entity =>
        {
            entity.ToTable("expense_lines");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Description).HasMaxLength(200).IsRequired();
            entity.Property(x => x.SplitMode).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.HasIndex(x => x.ExpenseId);

            entity.HasMany(x => x.Allocations)
                .WithOne()
                .HasForeignKey(x => x.ExpenseLineId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Navigation(x => x.Allocations).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<ExpenseLineAllocation>(entity =>
        {
            entity.ToTable("expense_line_allocations");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.HasIndex(x => x.ExpenseLineId);
        });

        modelBuilder.Entity<Settlement>(entity =>
        {
            entity.ToTable("settlements");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.FromAccount).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ToAccount).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            entity.Property(x => x.Note).HasMaxLength(400);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.VoidReason).HasMaxLength(400);
            entity.HasIndex(x => x.WorkspaceId);
        });

        modelBuilder.Entity<RecurringExpenseRule>(entity =>
        {
            entity.ToTable("recurring_rules");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Title).HasMaxLength(160).IsRequired();
            entity.Property(x => x.Category).HasMaxLength(80);
            entity.Property(x => x.Frequency).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
            entity.Property(x => x.TemplatePayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.ReferencedMemberIdsCsv).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.PauseReason).HasMaxLength(400);
            entity.HasIndex(x => new { x.WorkspaceId, x.Status, x.NextRunDate });
        });
    }
}

public sealed class FinanceDbContextFactory : IDesignTimeDbContextFactory<FinanceDbContext>
{
    public FinanceDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<FinanceDbContext>();
        optionsBuilder.UseNpgsql(
            "Host=localhost;Database=financedb;Username=postgres;Password=postgres",
            npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.SchemaName));
        return new FinanceDbContext(optionsBuilder.Options);
    }
}
