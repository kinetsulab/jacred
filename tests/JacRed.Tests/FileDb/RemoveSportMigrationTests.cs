using System.Collections.Generic;
using System.IO;
using System.Linq;
using JacRed.Application.Dev.Migrations;
using JacRed.Application.Index;
using JacRed.Infrastructure.Persistence;
using JacRed.Tests.Rutracker;
using Xunit;

namespace JacRed.Tests.FileDb;

[Collection(RutrackerDumpFileDbCollection.Name)]
public class RemoveSportMigrationTests : System.IDisposable
{
    readonly SportTestBuckets _buckets = new();
    readonly CountingIndex _index = new();
    int _saves;

    sealed class CountingIndex : IFastDbIndex
    {
        public int rebuilds;
        public Dictionary<string, List<string>> Get(bool update = false) => new();
        public void Rebuild() => rebuilds++;
    }

    public void Dispose() => _buckets.Dispose();

    // Only own keys: other test classes seed FileDB in parallel.
    RemoveSportReport Run() => new CleanupMigrations(_index).RemoveSport(_buckets.Keys, () => _saves++);

    static Models.Details.TorrentDetails T(string name, string original, int id, params string[] types) =>
        SportTestBuckets.Torrent(name, original, id, types);

    [Fact]
    public void SportOnly_Removed_MixedAndOther_Kept()
    {
        const string n = "Спорт смесь", o = "Sport Mixed Bucket";
        string key = _buckets.Seed(n, o,
            T(n, o, 1, "sport"),
            T(n, o, 2, "movie"),
            T(n, o, 3, "sport", "docuserial"));

        var report = Run();

        var db = SportTestBuckets.Read(key);
        Assert.Equal(2, db.Count);
        Assert.DoesNotContain(db.Values, t => t.types.SequenceEqual(new[] { "sport" }));
        Assert.True(FileDB.masterDb.ContainsKey(key));
        Assert.True(report.ok);
        Assert.Equal(1, report.removedTorrents);
        Assert.Equal(0, report.removedKeys);
        Assert.Equal(1, report.affectedBuckets);
    }

    [Fact]
    public void BucketOfSportOnly_KeyDroppedAndFileGone()
    {
        const string n = "Футбол матч", o = "Football Match Bucket";
        string key = _buckets.Seed(n, o, T(n, o, 11, "sport"), T(n, o, 12, "sport"));
        Assert.True(File.Exists(FileDB.PathForKey(key)));

        var report = Run();

        Assert.False(FileDB.masterDb.ContainsKey(key));
        Assert.False(File.Exists(FileDB.PathForKey(key)));
        Assert.Empty(SportTestBuckets.Read(key));
        Assert.Equal(2, report.removedTorrents);
        Assert.Equal(1, report.removedKeys);
        Assert.Equal(1, report.affectedBuckets);
    }

    [Fact]
    public void SavesMasterDbOnce_AndRebuildsIndexOnce()
    {
        const string n1 = "Снукер один", o1 = "Snooker One";
        const string n2 = "Снукер два", o2 = "Snooker Two";
        _buckets.Seed(n1, o1, T(n1, o1, 21, "sport"));
        _buckets.Seed(n2, o2, T(n2, o2, 22, "sport"), T(n2, o2, 23, "serial"));

        var report = Run();

        Assert.Equal(1, _saves);
        Assert.Equal(1, _index.rebuilds);
        Assert.Equal(2, report.affectedBuckets);
    }

    [Fact]
    public void SecondRun_ChangesNothing()
    {
        const string n = "Бокс", o = "Boxing Rerun";
        string key = _buckets.Seed(n, o, T(n, o, 31, "sport"), T(n, o, 32, "movie"));

        Run();
        var second = Run();

        Assert.Equal(0, second.removedTorrents);
        Assert.Equal(0, second.removedKeys);
        Assert.Equal(0, second.affectedBuckets);
        Assert.Single(SportTestBuckets.Read(key));
    }
}
