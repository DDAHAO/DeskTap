using DeskTap.Core.Brightness;

namespace DeskTap.Tests;

public class JsonSnapshotStoreTests : IDisposable
{
    private readonly string _dir;

    public JsonSnapshotStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "DeskTap.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Save_Load_Roundtrip()
    {
        var store = new JsonSnapshotStore(_dir);
        var snap = new BrightnessSnapshot
        {
            Source = "minimum",
            Values = { new SnapshotValue("MON\\X", 33), new SnapshotValue("MON\\Y", 77) },
        };

        store.Save(snap);
        var loaded = store.Load();

        Assert.NotNull(loaded);
        Assert.Equal(2, loaded!.Values.Count);
        Assert.Equal(33, loaded.Values[0].Value);
        Assert.Equal("MON\\Y", loaded.Values[1].MonitorId);
        Assert.Equal("minimum", loaded.Source);
    }

    [Fact]
    public void Clear_RemovesRecord()
    {
        var store = new JsonSnapshotStore(_dir);
        store.Save(new BrightnessSnapshot { Values = { new SnapshotValue("MON\\X", 33) } });

        store.Clear();

        Assert.Null(store.Load());
    }

    [Fact]
    public void Load_MissingFile_ReturnsNull()
    {
        var store = new JsonSnapshotStore(_dir);
        Assert.Null(store.Load());
    }
}
