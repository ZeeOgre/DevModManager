using System.Text.Json;
using DMM.AssetManagers;
using DMM.AssetManagers.GameStores.Common;
using DMM.Core;

namespace DMM.Tests.Unit;

public sealed class TrimSafeJsonTests : IDisposable
{
    private readonly string directory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VSCode", "Codex", "dmm-json-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void MetadataFilesPreserveExistingJsonShapeAndOrdering()
    {
        var entries = new[]
        {
            new ModDependencyEntry(@"Data\z.pex", "source", null, null, null, null, null, null, false),
            new ModDependencyEntry(@"Data\a.nif", "source", @"XBOX\a.nif", null, null, null, "texture.tif", null, false),
            new ModDependencyEntry(@"Data\mod.esm", "source", null, null, null, null, null, null, false)
        };
        var discovery = new ModDependencyDiscoveryResult();
        discovery.HighProbabilityKeep.AddRange(new[] { "b", "A", "a" });
        ModMetadataService.WriteMetadataFiles(directory, "Mod", "Mod.esm", entries, discovery, new[] { "warn" }, new[] { "discard" });
        string metadata = Path.Combine(directory, "metadata");

        using var achlist = JsonDocument.Parse(File.ReadAllText(Path.Combine(metadata, "Mod.achlist")));
        Assert.Equal(new[] { @"Data\a.nif", @"Data\z.pex" }, achlist.RootElement.EnumerateArray().Select(x => x.GetString()).ToArray());
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(metadata, "catalog.json")));
        Assert.Equal(new[] { "mod", "plugin", "generatedUtc", "files" }, catalog.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
        var firstFile = catalog.RootElement.GetProperty("files")[0];
        Assert.Equal(new[] { "pcPath", "xboxPath", "ps5Path", "tifPath" }, firstFile.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.Equal(@"XBOX\a.nif", firstFile.GetProperty("xboxPath").GetString());
        Assert.Equal(JsonValueKind.Null, firstFile.GetProperty("ps5Path").ValueKind);
        using var review = JsonDocument.Parse(File.ReadAllText(Path.Combine(metadata, "dependency-review.json")));
        Assert.Equal(new[] { "A", "b" }, review.RootElement.GetProperty("highProbabilityKeep").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal(new[] { "mod", "plugin", "generatedUtc", "highProbabilityKeep", "highProbabilityDiscard", "undefinedDiscard", "definiteKeep" }, review.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.Contains("warn", File.ReadAllText(Path.Combine(metadata, "Mod.achlist_warn")));
        Assert.Contains("discard", File.ReadAllText(Path.Combine(metadata, "Mod.achlist_discard")));
    }

    [Fact]
    public void SharedCatalogRoundTripsAndRetainsPascalCase()
    {
        var service = new SharedCatalogService();
        var entry = new SharedCatalogEntry("game", "mod", "mod.esm", "repo", "path", "url", "stage/dev");
        service.UpsertEntry(directory, entry);
        Assert.Equal(entry, Assert.Single(service.Load(directory).Mods));
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, ".dmm", "catalog.json")));
        Assert.Equal(new[] { "Version", "GeneratedUtc", "Mods" }, document.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.Equal("game", document.RootElement.GetProperty("Mods")[0].GetProperty("GameId").GetString());
    }

    [Fact]
    public void SteamResponseIsCaseInsensitiveAndGithubRequestUsesApiNames()
    {
        const string json = "{\"42\":{\"SUCCESS\":true,\"DATA\":{\"SUPPORTED_LANGUAGES\":\"English\",\"release_date\":{\"DATE\":\"2025\"},\"dlc\":[12]}}}";
        var result = JsonSerializer.Deserialize(json, SteamJsonContext.Default.DictionaryStringEnvelope)!;
        Assert.True(result["42"].Success);
        Assert.Equal("English", result["42"].Data!.SupportedLanguages);
        Assert.Equal("2025", result["42"].Data!.ReleaseDate!.Date);
        Assert.Equal(new uint[] { 12 }, result["42"].Data!.Dlc);
        string request = JsonSerializer.Serialize(new GitHubRepositoryRequest("mod", true, true), GitHubRequestJsonContext.Default.GitHubRepositoryRequest);
        Assert.Equal("{\"name\":\"mod\",\"private\":true,\"auto_init\":true}", request);
    }

    [Fact]
    public void StoreManifestKeepsPascalCaseAndFileProperties()
    {
        var manifest = new StoreDataEnrichmentBase.BaseGameFileManifest
        {
            StoreKey = "steam", StoreAppId = "42", DisplayName = "Game", InstallRoot = "root",
            GeneratedUtc = DateTime.UnixEpoch, FileCount = 1, TotalBytes = 3,
            Files = new[] { new StoreDataEnrichmentBase.BaseGameFileManifestEntry { RelativePath = "a", SizeBytes = 3, LastWriteUtc = DateTime.UnixEpoch } }
        };
        string json = JsonSerializer.Serialize(manifest, StoreManifestJsonContext.Default.BaseGameFileManifest);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(new[] { "StoreKey", "StoreAppId", "DisplayName", "InstallRoot", "GeneratedUtc", "FileCount", "TotalBytes", "Files" }, document.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.Equal(3, document.RootElement.GetProperty("Files")[0].GetProperty("SizeBytes").GetInt64());
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
