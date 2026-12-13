using System.Text;
using System.Text.RegularExpressions;

namespace DmmDep;

internal sealed record ScriptWalkResult(
    HashSet<string> LooseScripts,
    Dictionary<string, string> ParentScripts,
    HashSet<string> MissingScripts,
    List<string> Warnings);

internal static class PexScriptWalker
{
    private static readonly Regex ScriptName = new(@"^[A-Za-z_][A-Za-z0-9_]*(?::[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant);

    internal static string PexPath(string name) => Path.Combine("Data", "Scripts", name.Replace(':', Path.DirectorySeparatorChar) + ".pex");

    public static ScriptWalkResult Walk(IEnumerable<string> roots, string gameRoot, IReadOnlyDictionary<string, string> parentIndex,
        Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var loose = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var queue = new Queue<string>(roots);
        var resolved = new Dictionary<string, (string FullPath, string? Archive, bool Exists)>(StringComparer.OrdinalIgnoreCase);

        (string FullPath, string? Archive, bool Exists) Resolve(string name)
        {
            if (resolved.TryGetValue(name, out var cached))
                return cached;
            string relative = PexPath(name);
            string fullPath = Path.Combine(gameRoot, relative);
            string key = relative.Replace('/', '\\').ToLowerInvariant();
            bool parent = parentIndex.TryGetValue(key, out string? archive);
            var result = (fullPath, archive, parent || fileExists(fullPath));
            resolved.Add(name, result);
            return result;
        }

        while (queue.TryDequeue(out string? name))
        {
            if (!ScriptName.IsMatch(name))
                throw new InvalidDataException($"Invalid script name in PEX reference: {name}");
            if (!visited.Add(name))
                continue;

            var location = Resolve(name);
            if (location.Archive is not null)
            {
                parents[name] = location.Archive;
                continue;
            }
            if (!location.Exists)
            {
                missing.Add(name);
                continue;
            }

            loose.Add(name);
            PexReadResult parsed;
            try
            {
                parsed = PexDependencies.Read(location.FullPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException)
            {
                throw new InvalidDataException($"Cannot read script dependencies from '{location.FullPath}': {ex.Message}", ex);
            }
            warnings.AddRange(parsed.Warnings.Select(warning => $"{name}: {warning}"));
            foreach (var reference in parsed.References)
            {
                string target = reference.Name;
                if (reference.MayBeStruct)
                {
                    int structSeparator = target.IndexOf('#');
                    if (structSeparator >= 0)
                        target = target[..structSeparator];
                }
                if ((reference.IsDynamic || reference.IsCandidate) && !ScriptName.IsMatch(target))
                {
                    if (reference.IsDynamic)
                        warnings.Add($"{name}: dynamic script name '{target}' is not a valid script identifier.");
                    continue;
                }
                if (reference.IsCandidate)
                {
                    if (!Resolve(target).Exists)
                        continue;
                    if (!visited.Contains(target))
                        warnings.Add($"{name}: possible script reference in call argument: {target}");
                }
                queue.Enqueue(target);
            }
        }
        return new ScriptWalkResult(loose, parents, missing, warnings);
    }
}
