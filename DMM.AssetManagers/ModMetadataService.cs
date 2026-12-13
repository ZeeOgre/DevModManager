using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace DMM.AssetManagers;

public static class ModMetadataService
{
    public static void WriteMetadataFiles(
        string modRepoRoot,
        string modName,
        string pluginName,
        IReadOnlyList<ModDependencyEntry> entries,
        ModDependencyDiscoveryResult? discovery = null,
        IReadOnlyCollection<string>? warnEntries = null,
        IReadOnlyCollection<string>? discardEntries = null)
    {
        var metadataFolder = Path.Combine(modRepoRoot, "metadata");
        Directory.CreateDirectory(metadataFolder);

        var achlistPath = Path.Combine(metadataFolder, $"{modName}.achlist");
        var achlist = entries
            .Select(x => x.RelativeDataPath)
            .Where(x => !x.EndsWith(".esm", StringComparison.OrdinalIgnoreCase)
                     && !x.EndsWith(".esp", StringComparison.OrdinalIgnoreCase)
                     && !x.EndsWith(".esl", StringComparison.OrdinalIgnoreCase)
                     && !x.EndsWith(".ba2", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var achlistJson = JsonSerializer.Serialize(achlist, MetadataJsonContext.Default.ListString);
        File.WriteAllText(achlistPath, achlistJson);

        // Write .achlist_warn if warn entries are provided
        if (warnEntries != null && warnEntries.Count > 0)
        {
            var achlistWarnPath = Path.Combine(metadataFolder, $"{modName}.achlist_warn");
            var warnList = warnEntries
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var achlistWarnJson = JsonSerializer.Serialize(warnList, MetadataJsonContext.Default.ListString);
            File.WriteAllText(achlistWarnPath, achlistWarnJson);
        }

        // Write .achlist_discard if discard entries are provided
        if (discardEntries != null && discardEntries.Count > 0)
        {
            var achlistDiscardPath = Path.Combine(metadataFolder, $"{modName}.achlist_discard");
            var discardList = discardEntries
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var achlistDiscardJson = JsonSerializer.Serialize(discardList, MetadataJsonContext.Default.ListString);
            File.WriteAllText(achlistDiscardPath, achlistDiscardJson);
        }

        var catalogPath = Path.Combine(metadataFolder, "catalog.json");
        var catalogPayload = new MetadataCatalog(
            modName, pluginName, DateTimeOffset.UtcNow,
            entries.OrderBy(x => x.RelativeDataPath, StringComparer.OrdinalIgnoreCase)
                .Select(x => new MetadataFile(x.RelativeDataPath, x.XboxRelativePath, x.Ps5RelativePath, x.TifRelativePath))
                .ToList());
        var catalogJson = JsonSerializer.Serialize(catalogPayload, MetadataJsonContext.Default.MetadataCatalog);
        File.WriteAllText(catalogPath, catalogJson);

        var reviewPath = Path.Combine(metadataFolder, "dependency-review.json");
        var reviewPayload = new MetadataReview(
            modName, pluginName, DateTimeOffset.UtcNow,
            (discovery?.HighProbabilityKeep ?? new List<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            (discovery?.HighProbabilityDiscard ?? new List<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            (discovery?.UndefinedDiscard ?? new List<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            (discovery?.DefiniteKeep ?? new List<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList());
        var reviewJson = JsonSerializer.Serialize(reviewPayload, MetadataJsonContext.Default.MetadataReview);
        File.WriteAllText(reviewPath, reviewJson);
    }
}
