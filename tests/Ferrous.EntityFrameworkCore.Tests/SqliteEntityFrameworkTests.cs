using Ferrous.EntityFrameworkCore;
using Ferrous.Results;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ferrous.EntityFrameworkCore.Tests;

[Newtype(typeof(int))]
public readonly partial struct ArtistId;

public sealed class Artist
{
    public ArtistId Id { get; set; }

    public NonEmptyString Name { get; set; }

    public NonZero<int> FormedYear { get; set; }
}

public sealed class SqliteMusicDbContext(DbContextOptions<SqliteMusicDbContext> options) : DbContext(options)
{
    public DbSet<Artist> Artists => Set<Artist>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder
            .UseFerrousConventions()
            .UseFerrousNewtypes<SqliteMusicDbContext>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Notice: zero manual HasNewtypeConversion(...) calls needed!
        modelBuilder.Entity<Artist>(entity => entity.HasKey(a => a.Id));
    }
}

public sealed class SqliteEntityFrameworkTests
{
    [Fact]
    public async Task SqliteTranslatesNewtypesAndRefinedTypesWithAutoConventions()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        DbContextOptions<SqliteMusicDbContext> options = new DbContextOptionsBuilder<SqliteMusicDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var db = new SqliteMusicDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Artists.Add(new Artist
        {
            Id = new ArtistId(101),
            Name = NonEmptyString.TryCreate("Miles Davis").Unwrap(),
            FormedYear = NonZero<int>.TryCreate(1944).Unwrap(),
        });
        db.Artists.Add(new Artist
        {
            Id = new ArtistId(102),
            Name = NonEmptyString.TryCreate("John Coltrane").Unwrap(),
            FormedYear = NonZero<int>.TryCreate(1945).Unwrap(),
        });
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();

        // Real SQL WHERE translation against [Newtype] primary key
        Result<Artist, string> found = await db.Artists
            .SingleOrErrAsync(
                a => a.Id == new ArtistId(101),
                notFoundError: () => "not-found",
                multipleFoundError: () => "multiple");

        Assert.True(found.IsOk);
        Artist artist = found.Unwrap();
        Assert.Equal(new ArtistId(101), artist.Id);
        Assert.Equal("Miles Davis", artist.Name.Value);
        Assert.Equal(1944, artist.FormedYear.Value);

        Option<Artist> missing = await db.Artists.FirstOrOptionAsync(a => a.Id == new ArtistId(999));
        Assert.True(missing.IsNone);

        Result<Artist, string> duplicate = await db.Artists.SingleOrErrAsync(() => "none", () => "too-many");
        Assert.Equal("too-many", duplicate.UnwrapErr());
    }
}
