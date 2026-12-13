using System.Text.Json.Serialization;

namespace DMM.Core;

internal sealed record GitHubRepositoryRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("private")] bool Private,
    [property: JsonPropertyName("auto_init")] bool AutoInit);

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SharedCatalogDocument))]
internal partial class CoreJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(GitHubRepositoryRequest))]
internal partial class GitHubRequestJsonContext : JsonSerializerContext;
