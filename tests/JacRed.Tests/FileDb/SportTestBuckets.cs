using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using JacRed.Infrastructure.Persistence;
using JacRed.Models.Details;

namespace JacRed.Tests.FileDb;

/// <summary>Isolated FileDB buckets for sport tests; removed on Dispose.</summary>
public sealed class SportTestBuckets : IDisposable
{
    readonly List<string> _keys = new();

    public IReadOnlyList<string> Keys => _keys.Distinct().ToList();

    public string Key(string name, string originalname)
    {
        string key = FileDB.KeyForTorrent(name, originalname);
        _keys.Add(key);
        return key;
    }

    public static TorrentDetails Torrent(string name, string originalname, int id, params string[] types) => new()
    {
        trackerName = "kinozal",
        types = types,
        url = $"https://kinozal.tv/details.php?id={990000000 + id}",
        title = $"{name} / {originalname} #{id}",
        name = name,
        originalname = originalname,
        magnet = $"magnet:?xt=urn:btih:{id:D40}",
        sizeName = "1.00 GB",
        sid = 1,
        createTime = new DateTime(2026, 1, 1),
        updateTime = new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    public string Seed(string name, string originalname, params TorrentDetails[] torrents)
    {
        string key = Key(name, originalname);
        using var fdb = FileDB.OpenWrite(key);
        foreach (var t in torrents)
            fdb.AddOrUpdate(t);
        return key;
    }

    public static IReadOnlyDictionary<string, TorrentDetails> Read(string key) => FileDB.OpenRead(key, cache: false);

    public void Dispose()
    {
        foreach (var key in _keys.Distinct())
        {
            using (var fdb = FileDB.OpenWrite(key))
            {
                fdb.Database.Clear();
                fdb.savechanges = true;
            }

            FileDB.RemoveKeyFromMasterDb(key);
            string path = FileDB.PathForKey(key);
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
