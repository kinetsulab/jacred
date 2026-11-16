using System.Threading.Tasks;
using JacRed.Infrastructure.Persistence;
using JacRed.Models.Details;
using JacRed.Tests.Rutracker;
using Xunit;

namespace JacRed.Tests.FileDb;

[Collection(RutrackerDumpFileDbCollection.Name)]
public class DropSportFilterTests : System.IDisposable
{
    const string Name = "Спорт фильтр";
    const string Original = "Sport Filter Bucket";

    readonly SportTestBuckets _buckets = new();
    readonly bool _previous = AppInit.conf.dropsport;

    public void Dispose()
    {
        AppInit.conf.dropsport = _previous;
        _buckets.Dispose();
    }

    static TorrentBaseDetails[] Incoming() => new TorrentBaseDetails[]
    {
        SportTestBuckets.Torrent(Name, Original, 41, "sport"),
        SportTestBuckets.Torrent(Name, Original, 42, "sport", "documovie"),
        SportTestBuckets.Torrent(Name, Original, 43, "movie")
    };

    [Fact]
    public async Task On_SportOnlyNotStored_MixedAndOtherStored()
    {
        AppInit.conf.dropsport = true;
        string key = _buckets.Key(Name, Original);

        await FileDB.AddOrUpdate(Incoming(), null);

        var db = SportTestBuckets.Read(key);
        Assert.Equal(2, db.Count);
        Assert.False(db.ContainsKey(SportTestBuckets.Torrent(Name, Original, 41).url));
    }

    [Fact]
    public async Task Off_SportStored()
    {
        AppInit.conf.dropsport = false;
        string key = _buckets.Key(Name, Original);

        await FileDB.AddOrUpdate(Incoming(), null);

        Assert.Equal(3, SportTestBuckets.Read(key).Count);
    }

    [Fact]
    public void On_SportOnlyUpdateOfStoredRelease_Ignored()
    {
        AppInit.conf.dropsport = false;
        var stored = SportTestBuckets.Torrent(Name, Original, 44, "movie");
        string key = _buckets.Seed(Name, Original, stored);

        AppInit.conf.dropsport = true;
        var update = SportTestBuckets.Torrent(Name, Original, 44, "sport");
        update.sid = 99;
        using (var fdb = FileDB.OpenWrite(key))
            fdb.AddOrUpdate(update);

        var t = SportTestBuckets.Read(key)[stored.url];
        Assert.Equal(new[] { "movie" }, t.types);
        Assert.Equal(1, t.sid);
    }
}
