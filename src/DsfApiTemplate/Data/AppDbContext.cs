using DsfApiTemplate.Models;
using Microsoft.EntityFrameworkCore;

namespace DsfApiTemplate.Data;

/// <summary>In-memory database for demonstration only. Replace with the real data store.</summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<TodoItem> TodoItems => Set<TodoItem>();
    public DbSet<ContactInfo> ContactInfo => Set<ContactInfo>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TodoItem>().HasIndex(t => t.OwnerRef);
        modelBuilder.Entity<TodoItem>().Property(t => t.Version).IsConcurrencyToken();
    }
}
