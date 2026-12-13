using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using DMM.AssetManagers.GameStores.Common;
using DMM.AssetManagers.GameStores.Steam;

namespace DMM.AssetManagers;

internal sealed record MetadataFile(string PcPath, string? XboxPath, string? Ps5Path, string? TifPath);
internal sealed record MetadataCatalog(string Mod, string Plugin, DateTimeOffset GeneratedUtc, List<MetadataFile> Files);
internal sealed record MetadataReview(string Mod, string Plugin, DateTimeOffset GeneratedUtc,
    List<string> HighProbabilityKeep, List<string> HighProbabilityDiscard, List<string> UndefinedDiscard, List<string> DefiniteKeep);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(MetadataCatalog))]
[JsonSerializable(typeof(MetadataReview))]
internal partial class MetadataJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(StoreDataEnrichmentBase.BaseGameFileManifest))]
internal partial class StoreManifestJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Dictionary<string, SteamDataEnrichment.Envelope>))]
internal partial class SteamJsonContext : JsonSerializerContext;
