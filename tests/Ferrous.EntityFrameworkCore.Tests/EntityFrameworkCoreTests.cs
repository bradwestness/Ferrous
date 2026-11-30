using Ferrous.EntityFrameworkCore;
using Ferrous.Results;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ferrous.EntityFrameworkCore.Tests;

[Newtype(typeof(int))]
public readonly partial struct AlbumId;

public sealed class Album
{
    public AlbumId Id { get; set; }

    public NonEmptyString Title { get; set; }

    public NonZero<int> TrackCount { get; set; }

    public string Genre { get; set; } = string.Empty;
}

public sealed class MusicDbContext(DbContextOptions<MusicDbContext> options) : DbContext(options)
{
    public DbSet<Album> Albums => Set<Album>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.UseFerrousConventions();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Album>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).HasNewtypeConversion(id => id.Value, raw => new AlbumId(raw));
        });
    }
}

public sealed class EntityFrameworkCoreTests
{
    private static MusicDbContext CreateContext()
    {
        DbContextOptions<MusicDbContext> options = new DbContextOptionsBuilder<MusicDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new MusicDbContext(options);
    }

    [Fact]
    public async Task ValueConvertersRoundTripRefinedTypesAndNewtypes()
    {
        using MusicDbContext db = CreateContext();

        var album = new Album
        {
            Id = new AlbumId(7),
            Title = NonEmptyString.TryCreate("Kind of Blue").Unwrap(),
            TrackCount = NonZero<int>.TryCreate(5).Unwrap(),
            Genre = "Jazz",
        };

        db.Albums.Add(album);
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();

        Option<Album> loaded = await db.Albums.FirstOrOptionAsync(a => a.Id == new AlbumId(7));
        Assert.True(loaded.IsSome);
        Album found = loaded.Unwrap();
        Assert.Equal(new AlbumId(7), found.Id);
        Assert.Equal("Kind of Blue", found.Title.Value);
        Assert.Equal(5, found.TrackCount.Value);
    }

    [Fact]
    public void ConvertersRejectCorruptDatabaseValues()
    {
        var strConv = new NonEmptyStringConverter();
        Func<string, NonEmptyString> fromStr = strConv.ConvertFromProviderTyped;
        Assert.Throws<InvalidOperationException>(() => fromStr("   "));

        var intConv = new NonZeroConverter<int>();
        Func<int, NonZero<int>> fromInt = intConv.ConvertFromProviderTyped;
        Assert.Throws<InvalidOperationException>(() => fromInt(0));
    }

    [Fact]
    public async Task FirstOrOptionAndFirstOrErrHandleEmptyAndPopulatedSets()
    {
        using MusicDbContext db = CreateContext();

        Option<Album> emptyOpt = await db.Albums.FirstOrOptionAsync();
        Assert.True(emptyOpt.IsNone);

        Result<Album, string> emptyRes = await db.Albums.FirstOrErrAsync(() => "not-found");
        Assert.True(emptyRes.IsErr);
        Assert.Equal("not-found", emptyRes.UnwrapErr());

        db.Albums.Add(new Album
        {
            Id = new AlbumId(1),
            Title = NonEmptyString.TryCreate("A Love Supreme").Unwrap(),
            TrackCount = NonZero<int>.TryCreate(4).Unwrap(),
            Genre = "Jazz",
        });
        await db.SaveChangesAsync();

        Result<Album, string> foundRes = await db.Albums.FirstOrErrAsync(a => a.Genre == "Jazz", () => "missing");
        Assert.True(foundRes.IsOk);
        Assert.Equal("A Love Supreme", foundRes.Unwrap().Title.Value);

        Result<Album, string> missingRes = await db.Albums.FirstOrErrAsync(a => a.Genre == "Metal", () => "missing-genre");
        Assert.True(missingRes.IsErr);
        Assert.Equal("missing-genre", missingRes.UnwrapErr());
    }

    [Fact]
    public async Task SingleOrOptionAndSingleOrErrHandleZeroOneAndManyRows()
    {
        using MusicDbContext db = CreateContext();

        Option<Album> noneOpt = await db.Albums.SingleOrOptionAsync();
        Assert.True(noneOpt.IsNone);

        Result<Album, string> noneErr = await db.Albums.SingleOrErrAsync(() => "none", () => "many");
        Assert.Equal("none", noneErr.UnwrapErr());

        db.Albums.Add(new Album
        {
            Id = new AlbumId(1),
            Title = NonEmptyString.TryCreate("Album 1").Unwrap(),
            TrackCount = NonZero<int>.TryCreate(10).Unwrap(),
            Genre = "Rock",
        });
        await db.SaveChangesAsync();

        Option<Album> oneOpt = await db.Albums.SingleOrOptionAsync(a => a.Genre == "Rock");
        Assert.True(oneOpt.IsSome);

        Result<Album, string> oneOk = await db.Albums.SingleOrErrAsync(a => a.Genre == "Rock", () => "none", () => "many");
        Assert.True(oneOk.IsOk);
        Assert.Equal("Album 1", oneOk.Unwrap().Title.Value);

        db.Albums.Add(new Album
        {
            Id = new AlbumId(2),
            Title = NonEmptyString.TryCreate("Album 2").Unwrap(),
            TrackCount = NonZero<int>.TryCreate(8).Unwrap(),
            Genre = "Rock",
        });
        await db.SaveChangesAsync();

        Result<Album, string> manyErr = await db.Albums.SingleOrErrAsync(a => a.Genre == "Rock", () => "none", () => "many");
        Assert.True(manyErr.IsErr);
        Assert.Equal("many", manyErr.UnwrapErr());

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Albums.SingleOrOptionAsync(a => a.Genre == "Rock"));
    }
}
