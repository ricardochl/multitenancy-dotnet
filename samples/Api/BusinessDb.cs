using Microsoft.EntityFrameworkCore;
using MultiTenancy;

namespace Sample.Api;

public sealed class Sale
{
    public long Id { get; set; }
    public long TenantId { get; set; }
    public string Description { get; set; } = "";
    public decimal Amount { get; set; }
    public DateTimeOffset SoldAt { get; set; }
}

/// <summary>
/// Business DbContext. It does not know which database it connects to or which tenant it serves:
/// the MultiTenancy interceptor resolves both on every connection.
/// </summary>
public sealed class BusinessDb(DbContextOptions<BusinessDb> options, TenantContext tenant) : DbContext(options)
{
    public DbSet<Sale> Sales => Set<Sale>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Sale>(e =>
        {
            e.ToTable("sales");
            e.Property(s => s.Id).HasColumnName("id");
            e.Property(s => s.TenantId).HasColumnName("tenant_id");
            e.Property(s => s.Description).HasColumnName("description");
            e.Property(s => s.Amount).HasColumnName("amount");
            e.Property(s => s.SoldAt).HasColumnName("sold_at").HasDefaultValueSql("now()");

            // First layer: EF Core filter. The second one is row-level security in PostgreSQL.
            e.HasQueryFilter(s => s.TenantId == tenant.TenantId);
        });
    }

    /// <summary>The tenant of new rows comes from the context, never from the request body.</summary>
    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        foreach (var entry in ChangeTracker.Entries<Sale>())
        {
            if (entry.State == EntityState.Added)
                entry.Entity.TenantId = tenant.RequireTenantId();
            else if (entry.State == EntityState.Modified && entry.Property(s => s.TenantId).IsModified)
                throw new InvalidOperationException("A row cannot change tenant.");
        }
        return base.SaveChangesAsync(ct);
    }
}
