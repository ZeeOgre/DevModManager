using System.Data;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DMM.AssetManagers;
using DMM.AssetManagers.NIF;

namespace DmmDep
{
#nullable enable

    internal enum FileKind { Pex, Psc, Nif, Mat, Texture, Mesh, Voice, Terrain, Icon, Tif, Biom, BackupOnly, Particle, Anim, Morph, Rig, Lod, Warn, Missing, ParentMatch, Other }

    internal sealed class FileEntry
    {
        public string PcPath { get; set; } = "";
        public string? XboxPath { get; set; }
        public string? PS5Path { get; set; }
        public string Kind { get; set; } = "";
        public string Source { get; set; } = "";
    }

    internal sealed class DependencyManifest
    {
        public string Plugin { get; set; } = "";
        public string GameRoot { get; set; } = "";
        public string DataRoot { get; set; } = "";
        public string XboxDataRoot { get; set; } = "";
        public string TifRoot { get; set; } = "";
        public List<FileEntry> Files { get; set; } = new();
    }

    // Source generator context for trim-safe JSON serialization
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(string[]))]
    [JsonSerializable(typeof(DependencyManifest))]
    internal partial class AchlistSerializerContext : JsonSerializerContext
    {
    }

    internal sealed class Options
    {
        public string PluginPath { get; set; } = "";
        public string? GameRootOverride { get; set; }
        public string? XboxDataOverride { get; set; }
        public string? PS5DataOverride { get; set; }
        public string? TifRootOverride { get; set; } = "..\\..\\Source\\TGATextures";
        public string? ScriptsRootOverride { get; set; } = "Scripts";
        public bool TestMode { get; set; } // --test switch

        // New switches
        public bool Quiet { get; set; }   // --quiet : suppress skipped-file messages
        public bool Silent { get; set; }  // --silent: only show start and completion
        public bool Verbose { get; set; } // --verbose: emit detailed ignored-file diagnostics

        public bool SmartClobber { get; set; } // --smartclobber : seed candidates from existing .achlist
        public bool RebuildCache { get; set; } // --rebuildcache : force rebuild of parent archive cache
        public bool IncludePsc { get; set; }    // --include-psc : include .psc source files in achlist
        public bool PreserveParentMat { get; set; } // --preserve-parent-mat : package parent MATs without scanning their dependencies
    }

    internal static class Program
    {
        // runtime flags populated from options
        private static bool s_quiet = false;
        private static bool s_silent = false;
        private static bool s_verbose = false;

        // logger helpers honoring --quiet / --silent
        private static class Log
        {
            public static void Info(string message, bool isSkipped = false)
            {
                if (s_silent) return;
                if (isSkipped && s_quiet) return;
                Console.WriteLine(message);
            }

            public static void Warn(string message)
            {
                if (s_silent) return;
                Console.WriteLine(message);
            }

            // Always printed regardless of --silent
            public static void Always(string message)
            {
                Console.WriteLine(message);
            }
        }

        private static string BuildXboxRelativePath(string xboxDataRoot, string xboxFullPath)
        {
            // Build consistent XBOX relative path from xboxDataRoot
            // xboxDataRoot typically points to: <GameRoot>\XBOX\Data
            // We want to return: XBOX\Data\<relative-from-xboxDataRoot>

            string relFromXboxData = GetRelativePath(xboxDataRoot, xboxFullPath);

            // Get the parent of xboxDataRoot to find the XBOX folder name
            string? xboxRootParent = Directory.GetParent(xboxDataRoot)?.FullName;
            if (xboxRootParent == null)
                return NormalizeRel(Path.Combine("XBOX", "Data", relFromXboxData));

            string xboxFolderName = Path.GetFileName(Directory.GetParent(xboxDataRoot)?.FullName ?? "XBOX");
            string dataFolderName = Path.GetFileName(xboxDataRoot);

            return NormalizeRel(Path.Combine(xboxFolderName, dataFolderName, relFromXboxData));
        }

        private static string BuildPS5RelativePath(string ps5DataRoot, string ps5FullPath)
        {
            // Build consistent PS5 relative path from ps5DataRoot
            // ps5DataRoot typically points to: <GameRoot>\PS5\Data
            // We want to return: PS5\Data\<relative-from-ps5DataRoot>

            string relFromPs5Data = GetRelativePath(ps5DataRoot, ps5FullPath);

            // Get the parent of ps5DataRoot to find the PS5 folder name
            string? ps5RootParent = Directory.GetParent(ps5DataRoot)?.FullName;
            if (ps5RootParent == null)
                return NormalizeRel(Path.Combine("PS5", "Data", relFromPs5Data));

            string ps5FolderName = Path.GetFileName(Directory.GetParent(ps5DataRoot)?.FullName ?? "PS5");
            string dataFolderName = Path.GetFileName(ps5DataRoot);

            return NormalizeRel(Path.Combine(ps5FolderName, dataFolderName, relFromPs5Data));
        }

        private static bool IsMatExtension(string token)
        {
            // Check if token contains ".mat" (case-insensitive) but not ".mat2" or other variants
            // Look for the 4-character sequence ".mat" followed by end-of-string or non-alphanumeric
            if (token.Length < 4)
                return false;

            int matIndex = token.IndexOf(".mat", StringComparison.OrdinalIgnoreCase);
            if (matIndex < 0)
                return false;

            // Check if it's exactly ".mat" at the end or followed by non-alphanumeric
            int afterMatIndex = matIndex + 4;
            if (afterMatIndex == token.Length)
                return true; // ends with .mat

            char afterChar = token[afterMatIndex];
            // If followed by digit or letter, it's something like .mat2 or .matx
            if (char.IsLetterOrDigit(afterChar))
                return false;

            return true; // .mat followed by non-alphanumeric (like space, slash, etc.)
        }

        static int Main(string[] args)
        {
            if (args.Length == 1 && string.Equals(args[0], "--version", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("dmmdeps " + typeof(Program).Assembly.GetName().Version);
                return 0;
            }

            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            var swTotal = Stopwatch.StartNew();

            try
            {
                var options = ParseArgs(args);
                if (options == null)
                {
                    PrintUsage();
                    return 1;
                }

                s_quiet = options.Quiet;
                s_silent = options.Silent;
                s_verbose = options.Verbose;

                // ---- Root detection ----

                string pluginPath = Path.GetFullPath(options.PluginPath);
                if (!File.Exists(pluginPath))
                    throw new FileNotFoundException("Plugin file not found", pluginPath);

                // Print a concise starting message regardless of --silent
                Log.Always($"Starting dependency check: {Path.GetFileName(pluginPath)}");

                //all of these should ALWAYS succeed.
                string dataRoot = Path.GetDirectoryName(pluginPath)
                                  ?? throw new InvalidOperationException("Unable to get Data root from plugin path");
                string gameRoot = options.GameRootOverride ??
                                  Directory.GetParent(dataRoot)?.FullName ??
                                  throw new InvalidOperationException("Unable to infer game root (parent of Data)");

                Log.Info($"Plugin   : {pluginPath}");
                Log.Info($"DataRoot : {dataRoot}");
                Log.Info($"GameRoot : {gameRoot}");

                // CreationKit.ini / CreationKitCustom.ini (for XB path detection)
                string? iniPath = FindCreationKitIni(gameRoot);
                if (iniPath == null && options.XboxDataOverride == null)
                    throw new InvalidOperationException("CreationKit.ini / CreationKitCustom.ini not found. Use --xboxdata to specify XBOX Data root.");

                string xboxDataRoot = options.XboxDataOverride ?? InferXboxDataRoot(gameRoot, iniPath);
                Log.Info($"XboxData : {xboxDataRoot}");

                // PS5 Data root: infer from game root or use override
                string? ps5DataRoot = options.PS5DataOverride ?? InferPS5DataRoot(gameRoot);
                if (!string.IsNullOrEmpty(ps5DataRoot))
                    Log.Info($"PS5Data  : {ps5DataRoot}");

                // TIF root: ..\..\Source\TGATextures from game root, unless overridden
                // TIF root: resolve to absolute path from game root
                string tifRoot = options.TifRootOverride != null
                    ? Path.GetFullPath(Path.Combine(gameRoot, options.TifRootOverride))
                    : Path.GetFullPath(Path.Combine(gameRoot, "..", "..", "Source", "TGATextures"));
                Log.Info($"TifRoot  : {tifRoot}");

                // Scripts root
                string scriptsRoot = options.ScriptsRootOverride ?? Path.Combine(dataRoot, "Scripts");
                string scriptsSourceRoot = Path.Combine(scriptsRoot, "Source");
                Log.Info($"Scripts  : {scriptsRoot}");

                string pluginName = Path.GetFileNameWithoutExtension(pluginPath);
                string outputRoot = Path.GetDirectoryName(pluginPath)!;

                // ---- Manifest + achlist containers ----

                var manifest = new DependencyManifest
                {
                    Plugin = Path.GetFileName(pluginPath),
                    GameRoot = gameRoot,
                    DataRoot = dataRoot,
                    XboxDataRoot = xboxDataRoot,
                    TifRoot = tifRoot
                };

                var achlistPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (options.SmartClobber)
                {
                    string oldAchlistPath = Path.Combine(outputRoot, pluginName + ".achlist");
                    if (File.Exists(oldAchlistPath))
                    {
                        int seeded = SeedAchlistCandidatesFromExisting(oldAchlistPath, achlistPaths);
                        Log.Info($"[0] --smartclobber seeded {seeded} items from existing achlist: {oldAchlistPath}");

                        int addedToManifest = 0;
                        foreach (string rel in achlistPaths)
                        {
                            // Only add if the file is actually present.
                            // This will also keep XBOX path logic for textures/sound, but for .bk2 there is no XB mapping anyway.
                            int before = manifest.Files.Count;
                            AddFile(manifest, achlistPaths, rel, FileKind.Other, "smartclobber-achlist", gameRoot, xboxDataRoot);
                            if (manifest.Files.Count != before)
                                addedToManifest++;
                        }

                        Log.Info($"[0] --smartclobber added {addedToManifest} seeded items to deps list");
                    }
                    else
                    {
                        Log.Info($"[0] --smartclobber: no existing achlist found at {oldAchlistPath}", isSkipped: true);
                    }
                }

                // ---- 1. Scan plugin for NIF / terrain / MAT / misc strings ----
                Log.Info("[1] Scanning plugin for local NIF / terrain / MAT / misc strings...");
                var pluginBytes = File.ReadAllBytes(pluginPath);
                var pluginStrings = ExtractPrintableStrings(pluginBytes, 6).ToList();
                Log.Info($"[1] Extracted {pluginStrings.Count} printable strings (len >= 6)");

                var nifRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var btdNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var matRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var s in pluginStrings)
                {
                    // --- NIFs ---
                    if (s.EndsWith(".nif", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = s.Replace('/', '\\').TrimStart('\\');
                        if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                            rel = Path.Combine("Data\\Meshes", rel);
                        rel = NormalizeRel(rel);
                        if (File.Exists(Path.Combine(gameRoot, rel)))
                        {
                            if (nifRelPaths.Add(rel))
                            {
                                AddFile(manifest, achlistPaths, rel, FileKind.Nif, "plugin-nif", gameRoot, xboxDataRoot);
                            }
                        }
                    }
                    // --- .mat from plugin (e.g. MTPT / material path records) ---
                    else if (IsMatExtension(s))
                    {
                        string rel = s.Replace('/', '\\').TrimStart('\\');
                        if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                        {
                            rel = rel.StartsWith("Materials\\", StringComparison.OrdinalIgnoreCase)
                                ? Path.Combine("Data", rel)
                                : Path.Combine("Data\\Materials", rel);
                        }
                        rel = NormalizeRel(rel);
                        matRelPaths.Add(rel);
                    }
                    // --- Terrain .btd ---
                    else if (s.EndsWith(".btd", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = s.Replace('/', '\\').TrimStart('\\');
                        if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                            rel = Path.Combine("Data\\terrain", rel);
                        rel = NormalizeRel(rel);
                        string full = Path.Combine(gameRoot, rel);
                        if (File.Exists(full))
                        {
                            AddFile(manifest, achlistPaths, rel, FileKind.Terrain, "plugin-btd", gameRoot, xboxDataRoot);
                            string baseName = Path.GetFileNameWithoutExtension(rel);
                            if (!string.IsNullOrEmpty(baseName))
                            {
                                btdNames.Add(baseName);
                            }
                        }
                        else
                        {
                            string baseName = Path.GetFileNameWithoutExtension(rel);
                            if (!string.IsNullOrEmpty(baseName))
                            {
                                btdNames.Add(baseName);
                            }
                        }
                    }
                    // --- Particles (.psfx) ---
                    else if (s.EndsWith(".psfx", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = s.Replace('/', '\\').TrimStart('\\');
                        if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                            rel = Path.Combine("Data", rel);
                        rel = NormalizeRel(rel);
                        if (File.Exists(Path.Combine(gameRoot, rel)))
                        {
                            AddFile(manifest, achlistPaths, rel, FileKind.Particle, "plugin-psfx", gameRoot, xboxDataRoot);
                        }
                    }
                    // --- Animation / behavior assets (af, afx, agx) ---
                    else if (s.EndsWith(".af", StringComparison.OrdinalIgnoreCase) ||
                             s.EndsWith(".afx", StringComparison.OrdinalIgnoreCase) ||
                             s.EndsWith(".agx", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = s.Replace('/', '\\').TrimStart('\\');
                        if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                            rel = Path.Combine("Data", rel);
                        rel = NormalizeRel(rel);
                        if (File.Exists(Path.Combine(gameRoot, rel)))
                        {
                            AddFile(manifest, achlistPaths, rel, FileKind.Anim, "plugin-anim", gameRoot, xboxDataRoot);
                        }
                    }
                    // --- Morph targets (.morph) ---
                    else if (s.EndsWith(".morph", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = s.Replace('/', '\\').TrimStart('\\');
                        if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                            rel = Path.Combine("Data", rel);
                        rel = NormalizeRel(rel);
                        if (File.Exists(Path.Combine(gameRoot, rel)))
                        {
                            AddFile(manifest, achlistPaths, rel, FileKind.Morph, "plugin-morph", gameRoot, xboxDataRoot);
                        }
                    }
                    // --- DDS textures ---
                    else if (s.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                    {
                        string rel = s.Replace('/', '\\').TrimStart('\\');
                        if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                            rel = Path.Combine("Data\\Textures", rel);
                        rel = NormalizeRel(rel);
                        if (File.Exists(Path.Combine(gameRoot, rel)))
                        {
                            AddFile(manifest, achlistPaths, rel, FileKind.Texture, "plugin-dds", gameRoot, xboxDataRoot);
                        }
                    }
                    // --- Fallback: other extensions that look like paths -> WARN ---
                    else
                    {
                        string candidate = s.Replace('/', '\\');
                        int dot = candidate.LastIndexOf('.');
                        int slash = candidate.LastIndexOf('\\');
                        if (dot > 0 && slash >= 0 && dot > slash)
                        {
                            string ext = candidate.Substring(dot);
                            if (ext.Length > 1 && ext.Length <= 8)
                            {
                                string rel = candidate.TrimStart('\\');
                                if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                                    rel = Path.Combine("Data", rel);
                                rel = NormalizeRel(rel);
                                string full = Path.Combine(gameRoot, rel);
                                if (File.Exists(full))
                                {
                                    Log.Warn($"[WARN] Unclassified asset extension '{ext}' from plugin: {rel}");
                                    AddFile(manifest, achlistPaths, rel, FileKind.Warn, "plugin-warn", gameRoot, xboxDataRoot);
                                }
                            }
                        }
                    }
                }

                int matCountBeforeLmsw = matRelPaths.Count;
                CollectMatPathsFromLmswRecords(pluginBytes, xboxDataRoot, matRelPaths);
                int matCountFromLmsw = matRelPaths.Count - matCountBeforeLmsw;
                if (matCountFromLmsw > 0)
                {
                    Log.Info($"[1] LMSW/REFL discovered {matCountFromLmsw} MAT path(s)");
                }

                // Terrain backup-only folder Data\terrain\<modname>\**
                // If BTD files exist, include the entire mod terrain folder tree
                if (btdNames.Any())
                {
                    Log.Info($"[1b] Found {btdNames.Count} BTD file(s): {string.Join(", ", btdNames)}");
                }

                string modTerrainFolder = Path.Combine(gameRoot, "Data", "terrain", pluginName);
                if (Directory.Exists(modTerrainFolder))
                {
                    Log.Info($"[1b] Adding terrain backup folder (entire mod terrain tree): {modTerrainFolder}");
                    int terrainFileCount = 0;
                    foreach (var f in Directory.EnumerateFiles(modTerrainFolder, "*.*", SearchOption.AllDirectories))
                    {
                        string rel = "Data\\" + GetRelativePath(Path.Combine(gameRoot, "Data"), f);
                        rel = NormalizeRel(rel);
                        AddBackupOnlyFile(manifest, rel, "terrain-folder");
                        terrainFileCount++;
                    }
                    Log.Info($"[1b] Added {terrainFileCount} terrain file(s) from {modTerrainFolder}");
                }
                else if (btdNames.Any())
                {
                    Log.Warn($"[1b] BTD files found but terrain folder does not exist: {modTerrainFolder}");
                }

                // OverlayMasks from .btd -> Textures\Terrain\OverlayMasks\<name>.dds + TIF
                Log.Info("[1c] Checking terrain overlay dds from .btd...");
                foreach (var n in btdNames)
                {
                    // Add DDS
                    string ddsRel = NormalizeRel(Path.Combine("Data", "Textures", "Terrain", "OverlayMasks", n + ".dds"));
                    string ddsFull = Path.Combine(gameRoot, ddsRel);
                    if (File.Exists(ddsFull))
                    {
                        AddFile(manifest, achlistPaths, ddsRel, FileKind.Texture, "btd-overlay", gameRoot, xboxDataRoot);
                    }

                    // Add corresponding TIF: Data\Source\TGATextures\Terrain\OverlayMasks\<name>.tif
                    string tifRel = Path.Combine("Data", "Source", "TGATextures", "Terrain", "OverlayMasks", n + ".tif");
                    string tifFull = Path.Combine(gameRoot, tifRel);
                    if (File.Exists(tifFull))
                    {
                        tifRel = NormalizeRel(tifRel);
                        AddBackupOnlyFile(manifest, tifRel, "terrain-overlay-tif");
                    }
                }

                // ---- LOD Files from .btd worldspaces ----
                Log.Info("[1c-lod] Checking LOD files for worldspaces from .btd...");
                foreach (var worldspaceName in btdNames)
                {
                    // 1. LODSettings\<worldspacename>.lod
                    string lodSettingsRel = NormalizeRel(Path.Combine("Data", "LODSettings", worldspaceName + ".lod"));
                    string lodSettingsFull = Path.Combine(gameRoot, lodSettingsRel);
                    if (File.Exists(lodSettingsFull))
                    {
                        AddFile(manifest, achlistPaths, lodSettingsRel, FileKind.Lod, "worldspace-lod-settings", gameRoot, xboxDataRoot);
                    }

                    // 2. Meshes\Terrain\<Worldspace>\Objects\*.nif
                    // We'll add the entire directory pattern instead of individual files
                    string terrainMeshDir = Path.Combine("Data", "Meshes", "Terrain", worldspaceName, "Objects");
                    string terrainMeshDirFull = Path.Combine(gameRoot, terrainMeshDir);

                    if (Directory.Exists(terrainMeshDirFull))
                    {
                        var lodNifs = Directory.GetFiles(terrainMeshDirFull, "*.nif", SearchOption.TopDirectoryOnly);
                        if (lodNifs.Length > 0)
                        {
                            Log.Info($"[1c-lod] Found {lodNifs.Length} LOD mesh(es) for worldspace '{worldspaceName}'");
                            foreach (var lodNifFull in lodNifs)
                            {
                                string lodNifRel = NormalizeRel(lodNifFull.Substring(gameRoot.Length).TrimStart('\\'));
                                AddFile(manifest, achlistPaths, lodNifRel, FileKind.Lod, "worldspace-lod-mesh", gameRoot, xboxDataRoot);
                            }
                        }
                    }
                    else
                    {
                        // Warn if the worldspace has a .btd but no LOD mesh directory
                        Log.Warn($"[1c-lod] Worldspace '{worldspaceName}' has .btd file but LOD mesh directory not found: {terrainMeshDir}");
                    }
                }

                // ---- 1b. PlanetData BiomeMaps (PNDT FULL -> <FULL>.biom) ----
                Log.Info("[1d] Collecting biome maps (.biom) from PNDT FULL names... (Targeted Scan element)");
                CollectBiomeMapsFromPndtFull(manifest, achlistPaths, nifRelPaths, Path.GetFileName(pluginPath), pluginBytes, gameRoot, xboxDataRoot);


                // Generated NPC faces have no explicit model path in the plugin.
                foreach (string face in FaceGenNifs(pluginBytes, Path.GetFileName(pluginPath), gameRoot))
                    if (nifRelPaths.Add(face))
                        AddFile(manifest, achlistPaths, face, FileKind.Nif, "npc-facegen", gameRoot, xboxDataRoot);

                // ---- 2. NIF -> MAT + MeshPath + RIG ----
                Log.Info("[2] Scanning NIFs for MAT, mesh stems, and RIG... meshes come from nifs (which are in meshes) but are stored in geometries... confused yet?");
                var nifReader = new NifReader();

                foreach (var nifRel in nifRelPaths)
                {
                    string full = Path.Combine(gameRoot, nifRel);
                    if (!File.Exists(full)) continue;

                    NifReadResult dependencies = nifReader.Read(full);
                    foreach (string meshRel in dependencies.Meshes)
                        if (File.Exists(Path.Combine(gameRoot, meshRel)))
                            AddFile(manifest, achlistPaths, meshRel, FileKind.Mesh, $"nif:{nifRel}", gameRoot, xboxDataRoot);

                    foreach (string matRel in dependencies.Mats)
                    {
                        if (File.Exists(Path.Combine(gameRoot, matRel))) matRelPaths.Add(matRel);
                        else Log.Warn($"[2] Presumed MAT path '{matRel}' from NIF '{nifRel}' does not exist");
                    }
                    foreach (string rigRel in dependencies.Rigs)
                        if (File.Exists(Path.Combine(gameRoot, rigRel)))
                            AddFile(manifest, achlistPaths, rigRel, FileKind.Rig, $"nif:{nifRel}", gameRoot, xboxDataRoot);
                    foreach (string havokRel in dependencies.Havoks)
                        if (File.Exists(Path.Combine(gameRoot, havokRel)))
                            AddFile(manifest, achlistPaths, havokRel, FileKind.Anim, $"nif:{nifRel}", gameRoot, xboxDataRoot);
                    foreach (string otherRel in dependencies.OtherAssets)
                        if (File.Exists(Path.Combine(gameRoot, otherRel)))
                            AddFile(manifest, achlistPaths, otherRel, FileKind.Other, $"nif:{nifRel}", gameRoot, xboxDataRoot);

                    if (!dependencies.Diagnostics.IsComplete)
                    {
                        string reasons = string.Join("; ", dependencies.Diagnostics.UnhandledBlockTypes);
                        Log.Warn($"[2] NIF structured parse incomplete: {nifRel}; family={dependencies.Diagnostics.Family}; bs={dependencies.Diagnostics.BethesdaStreamVersion}; {reasons}");
                    }
                }

                // Load the parent index before walking MAT dependencies so --preserve-parent-mat
                // can retain a parent material itself without adding its referenced textures.
                var masterPlugins = ParentArchiveCache.ParsePluginMasters(pluginPath);
                if (masterPlugins.Count > 0)
                {
                    Log.Info($"[2.5] Found {masterPlugins.Count} master plugin(s): {string.Join(", ", masterPlugins)}");
                }
                else
                {
                    Log.Info("[2.5] No master plugins found");
                }

                if (options.RebuildCache)
                {
                    Log.Info("[2.5] --rebuildcache: Clearing existing cache...");
                    ParentArchiveCache.ClearCache();
                }

                var parentArchiveIndex = ParentArchiveCache.GetOrBuildIndex(
                    gameRoot,
                    masterPlugins,
                    msg => Log.Info(msg)
                );
                Log.Info($"[2.5] Parent archive index loaded: {parentArchiveIndex.Count} files indexed");

                // ---- 3. MATs -> DDS ----
                Log.Info("[3] Scanning MATs for DDS tokens (via JSON File/FileName)...");

                int matsWithCustom = 0;
                int matsWithoutCustom = 0;
                int totalDdsHits = 0;

                foreach (var matRel in matRelPaths)
                {
                    string fullMat = Path.Combine(gameRoot, matRel);
                    if (!File.Exists(fullMat))
                    {
                        AddIgnoredFileNotFound(manifest, matRel, "mat-missing-on-disk");
                        if (s_verbose)
                            Log.Warn($"[verbose] Ignored MAT (file not found): {matRel}");
                        continue;
                    }

                    // Keep MATs that are explicitly referenced and present on disk,
                    // even when they do not point to custom DDS files. Material parameter
                    // edits can still be meaningful without custom textures.
                    AddFile(manifest, achlistPaths, matRel, FileKind.Mat, "mat-referenced", gameRoot, xboxDataRoot);

                    string normalizedMatPath = matRel.Replace('/', '\\').Trim('\\').ToLowerInvariant();
                    if (!normalizedMatPath.StartsWith("data\\", StringComparison.Ordinal))
                        normalizedMatPath = "data\\" + normalizedMatPath;

                    if (options.PreserveParentMat && parentArchiveIndex.ContainsKey(normalizedMatPath))
                    {
                        Log.Info($"[3] Preserving parent MAT without walking dependencies: {matRel}");
                        continue;
                    }

                    string matText = File.ReadAllText(fullMat);
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bool hasCustomTextures = false;

                    List<string> ddsTokens = new();
                    try
                    {
                        using var doc = JsonDocument.Parse(matText);
                        CollectMatDdsTokensFromJson(doc.RootElement, ddsTokens);
                    }
                    catch
                    {
                        var ddsAnyRegex = new Regex(@"([A-Za-z0-9_\\/\-\.]+\.dds)\b", RegexOptions.IgnoreCase);
                        foreach (Match m in ddsAnyRegex.Matches(matText))
                            ddsTokens.Add(m.Groups[1].Value);
                    }

                    foreach (var raw in ddsTokens)
                    {
                        string? ddsRel = NormalizeDdsPathFromMat(raw);
                        if (ddsRel == null)
                            continue;

                        string fullTexPc = Path.Combine(gameRoot, ddsRel);
                        bool pcExists = File.Exists(fullTexPc);

                        string? xbCandidate = null;
                        bool xbExists = false;
                        if (ddsRel.StartsWith("Data\\Textures", StringComparison.OrdinalIgnoreCase))
                        {
                            xbCandidate = Path.Combine(xboxDataRoot, GetRelativePath(Path.Combine(gameRoot, "Data"), fullTexPc));
                            xbExists = File.Exists(xbCandidate);
                        }

                        if (!pcExists && !xbExists)
                            continue;

                        if (pcExists && xbExists)
                        {
                            if (found.Add(ddsRel))
                            {
                                hasCustomTextures = true;
                                totalDdsHits++;
                                AddFile(manifest, achlistPaths, ddsRel, FileKind.Texture, $"mat:{matRel}", gameRoot, xboxDataRoot);
                            }
                            continue;
                        }

                        if (!pcExists && xbExists)
                        {
                            string relXb = BuildXboxRelativePath(xboxDataRoot, xbCandidate!);
                            Log.Warn($"[WARN] PC texture missing; regenerate and try again -> {relXb}");
                            continue;
                        }
                        if (pcExists && !xbExists && xbCandidate != null)
                        {
                            string relXb = BuildXboxRelativePath(xboxDataRoot, xbCandidate);
                            Log.Warn($"[WARN] XBOX texture missing; regenerate and try again -> {relXb}");
                            if (found.Add(ddsRel))
                            {
                                hasCustomTextures = true;
                                totalDdsHits++;
                                AddFile(manifest, achlistPaths, ddsRel, FileKind.Texture, $"mat:{matRel}", gameRoot, xboxDataRoot);
                            }
                        }
                    }

                    if (hasCustomTextures)
                    {
                        matsWithCustom++;
                    }
                    else
                    {
                        matsWithoutCustom++;
                        if (s_verbose)
                        {
                            Log.Info($"[3] MAT has no existing custom textures (kept MAT dependency): {matRel}");
                        }
                    }
                }

                Log.Info($"[3] MATs with custom DDS: {matsWithCustom}, without custom DDS: {matsWithoutCustom}, total DDS hits: {totalDdsHits}");

                // ---- 4. Interface icons + shipbuilder + workshop ----
                Log.Info("[4] Collecting interface icons / previews...");
                CollectIconsAndPreviews(manifest, achlistPaths, pluginName, gameRoot, xboxDataRoot, tifRoot);


                // ---- 5. Voice assets (PC dev + runtime + XB + PS5) ----
                Log.Info("[5] Collecting voice files...");
                CollectVoiceAssets(manifest, achlistPaths, pluginName, gameRoot, xboxDataRoot, ps5DataRoot);

                // ---- 6. Scripts referenced by the plugin and compiled scripts ----
                Log.Info("[6] Script discovery from plugin text and PEX references...");

                var rootScriptNames = ExtractScriptNamesFromPlugin(pluginBytes, gameRoot, parentArchiveIndex);
                Log.Info($"[6] Root script names from plugin: {rootScriptNames.Count}");

                var scripts = PexScriptWalker.Walk(rootScriptNames, gameRoot, parentArchiveIndex);
                Log.Info($"[6] PEX walk: {scripts.LooseScripts.Count} loose, {scripts.ParentScripts.Count} parent, {scripts.MissingScripts.Count} missing scripts");
                foreach (string warning in scripts.Warnings)
                    Log.Warn($"[6] PEX dynamic reference: {warning}");

                var pscSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var pexSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var name in scripts.LooseScripts.Concat(scripts.MissingScripts.Where(rootScriptNames.Contains)))
                {
                    string pscRel = ScriptNameToPscRel(name);
                    if (File.Exists(Path.Combine(gameRoot, pscRel)) && pscSet.Add(pscRel))
                    {
                        if (options.IncludePsc)
                            AddFile(manifest, achlistPaths, pscRel, FileKind.Psc, "script-psc-reference", gameRoot, xboxDataRoot);
                        else
                            AddBackupOnlyFile(manifest, pscRel, "script-psc-reference");
                    }
                }

                foreach (var name in scripts.LooseScripts)
                {
                    string pexRel = ScriptNameToPexRel(name);
                    if (pexSet.Add(pexRel))
                        AddFile(manifest, achlistPaths, pexRel, FileKind.Pex, "script-pex-reference", gameRoot, xboxDataRoot);
                }

                foreach (var (name, archive) in scripts.ParentScripts)
                    manifest.Files.Add(new FileEntry { PcPath = ScriptNameToPexRel(name), Kind = "parentmatch", Source = $"parent-archive:{archive}" });

                foreach (var name in scripts.MissingScripts)
                {
                    string path = ScriptNameToPexRel(name);
                    Log.Warn($"[6] Missing referenced PEX: {path}");
                    manifest.Files.Add(new FileEntry { PcPath = path, Kind = "missing", Source = "pex-reference" });
                }

                Log.Info($"[6] Scripts collected: {pscSet.Count} PSC, {pexSet.Count} PEX");

                // ---- 7. Check for parent archive matches using cached index ----
                Log.Info("[7] Loading parent archive index (cached)...");

                Log.Info($"[7] Parent archive index loaded: {parentArchiveIndex.Count} files indexed");

                // Mark files that match parent archives
                int parentMatchCount = 0;
                var sampleMatches = new List<string>();
                var sampleMisses = new List<string>();

                foreach (var file in manifest.Files.ToList())
                {
                    if (file.Kind != "missing" && !file.Source.StartsWith("ignored-filenotfound:", StringComparison.OrdinalIgnoreCase))
                    {
                        // Normalize path for parent archive lookup:
                        // - Replace / with \
                        // - Ensure Data\ prefix
                        // - Lowercase for case-insensitive comparison
                        string normalizedPath = file.PcPath.Replace('/', '\\').Trim('\\');
                        if (!normalizedPath.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                            normalizedPath = "Data\\" + normalizedPath;
                        normalizedPath = normalizedPath.ToLowerInvariant();

                        if (parentArchiveIndex.ContainsKey(normalizedPath))
                        {
                            string archiveName = parentArchiveIndex[normalizedPath];

                            // Update kind to ParentMatch
                            file.Kind = FileKind.ParentMatch.ToString().ToLowerInvariant();
                            file.Source = $"parent-archive:{archiveName}";
                            parentMatchCount++;

                            if (sampleMatches.Count < 10)
                            {
                                sampleMatches.Add($"{file.PcPath} -> {archiveName}");
                            }

                            if (s_verbose)
                            {
                                Log.Info($"[7]   ParentMatch: {file.PcPath} -> {archiveName}");
                            }
                        }
                        else if (sampleMisses.Count < 10)
                        {
                            sampleMisses.Add($"{file.PcPath} (normalized: {normalizedPath})");
                        }
                    }
                }

                Log.Info($"[7] Marked {parentMatchCount} files as parent archive matches");

                if (sampleMatches.Count > 0)
                {
                    Log.Info($"[7] Sample matches (first {sampleMatches.Count}):");
                    foreach (var m in sampleMatches)
                    {
                        Log.Info($"[7]   {m}");
                    }
                }

                if (sampleMisses.Count > 0)
                {
                    Log.Info($"[7] Sample misses (first {sampleMisses.Count}):");
                    foreach (var m in sampleMisses)
                    {
                        Log.Info($"[7]   {m}");
                    }
                }

                // ---- Prepare categorized outputs ----
                var achlistKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var achlistWarn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var achlistDiscard = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Log manifest file kinds for diagnostics
                if (s_verbose)
                {
                    var kindCounts = manifest.Files
                        .GroupBy(f => f.Kind)
                        .Select(g => $"{g.Key}={g.Count()}")
                        .ToList();
                    Log.Info($"[Manifest Kinds] {string.Join(", ", kindCounts)}");
                }

                // Categorize files from manifest
                foreach (var file in manifest.Files)
                {
                    if (string.IsNullOrWhiteSpace(file.PcPath))
                        continue;

                    if (file.Kind == "missing" || file.Source.StartsWith("ignored-filenotfound:", StringComparison.OrdinalIgnoreCase))
                    {
                        // Files referenced but not found on disk go to discard
                        achlistDiscard.Add(file.PcPath);
                    }
                    else if (file.Kind == "parentmatch")
                    {
                        if (options.PreserveParentMat && file.PcPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                        {
                            // Explicitly retain a parent material so Archive2 and backup/zip consume it.
                            achlistKeep.Add(file.PcPath);
                        }
                        else
                        {
                            // Files that match parent archives go to warn list.
                            achlistWarn.Add(file.PcPath);
                        }
                    }
                    else if (file.Kind == "warn")
                    {
                        // Warn files (unclassified extensions, etc.) go to warn list
                        achlistWarn.Add(file.PcPath);
                    }
                    else if (file.Kind == "backuponly")
                    {
                        // Backup files are never included in achlist (PSC source, TIF source, etc.)
                        // They are tracked for backup purposes but not distributed
                        continue;
                    }
                    else
                    {
                        // All other files go to keep
                        achlistKeep.Add(file.PcPath);
                    }
                }

                Log.Info($"[Categorization] Keep={achlistKeep.Count}, Warn={achlistWarn.Count}, Discard={achlistDiscard.Count}");

                // ---- Outputs ----
                string achlistFileName = pluginName + (options.TestMode ? ".achlist.test" : ".achlist");
                string achlistPath = Path.Combine(outputRoot, achlistFileName);
                WriteAchlistJsonAsciiCrLf(achlistPath, achlistKeep.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                Log.Info($"Wrote achlist : {achlistPath} (total {achlistKeep.Count})");

                // Always write warn and discard files, even if empty
                string achlistWarnFileName = pluginName + (options.TestMode ? ".achlist_warn.test" : ".achlist_warn");
                string achlistWarnPath = Path.Combine(outputRoot, achlistWarnFileName);
                WriteAchlistJsonAsciiCrLf(achlistWarnPath, achlistWarn.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                Log.Info($"Wrote achlist_warn : {achlistWarnPath} (total {achlistWarn.Count})");

                string achlistDiscardFileName = pluginName + (options.TestMode ? ".achlist_discard.test" : ".achlist_discard");
                string achlistDiscardPath = Path.Combine(outputRoot, achlistDiscardFileName);
                WriteAchlistJsonAsciiCrLf(achlistDiscardPath, achlistDiscard.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                Log.Info($"Wrote achlist_discard : {achlistDiscardPath} (total {achlistDiscard.Count})");

                string csvPath = Path.Combine(outputRoot, pluginName + "_deps.csv");
                int csvCount = WriteBackupDepsCsv(csvPath, manifest.Files, options.PreserveParentMat);
                Log.Info($"Wrote deps (csv) : {csvPath} (total {csvCount})");

                string parentCsvPath = Path.Combine(outputRoot, pluginName + "_deps_parent.csv");
                int parentCsvCount = WriteParentDepsCsv(parentCsvPath, manifest.Files);
                Log.Info($"Wrote parent deps (csv): {parentCsvPath} (total {parentCsvCount})");

                string missingCsvPath = Path.Combine(outputRoot, pluginName + "_deps_missing.csv");
                int missingCsvCount = WriteMissingDepsCsv(missingCsvPath, manifest.Files);
                Log.Info($"Wrote missing deps (csv): {missingCsvPath} (total {missingCsvCount})");

                string jsonPath = Path.Combine(outputRoot, pluginName + "_deps.json");
                if (!options.Silent)
                {
                    WriteDepsJson(jsonPath, manifest);
                    Log.Info($"Wrote deps (json): {jsonPath} (total {manifest.Files.Count})");
                }

                swTotal.Stop();
                Log.Always($"Done in {swTotal.Elapsed} | achlist={achlistKeep.Count}, warn={achlistWarn.Count}, discard={achlistDiscard.Count}, deps={manifest.Files.Count}");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ERROR: {ex.GetType().Name}: {ex.Message}");
                return 1;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("dmmdep.exe <pluginPath> [options]");
            Console.WriteLine();
            Console.WriteLine("Outputs:");
            Console.WriteLine("  <plugin>.achlist         Files to include (exist on disk, referenced by plugin)");
            Console.WriteLine("  <plugin>.achlist_warn    Files with warnings (unclassified or questionable)");
            Console.WriteLine("  <plugin>.achlist_discard Files to discard (referenced but not found on disk)");
            Console.WriteLine("  <plugin>_deps.csv        Backup file list (CSV format)");
            Console.WriteLine("  <plugin>_deps_parent.csv Parent archive matches (CSV format)");
            Console.WriteLine("  <plugin>_deps_missing.csv Missing references (CSV format)");
            Console.WriteLine("  <plugin>_deps.json       Dependency manifest (JSON format, unless --silent)");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --gameroot <path>     Override inferred game root (parent of Data).");
            Console.WriteLine("  --xboxdata <path>     Override XBOX Data root (default from CreationKit.ini).");
            Console.WriteLine("  --ps5data <path>      Override PS5 Data root (default <GameRoot>\\PS5\\Data).");
            Console.WriteLine("  --tifroot <path>      Override TIF root (default ..\\..\\Source\\TGATextures).");
            Console.WriteLine("  --scriptsroot <path>  Override Data\\Scripts root.");
            Console.WriteLine("  --test                Write .achlist.test instead of .achlist.");
            Console.WriteLine("  --quiet               Suppress output about skipped files (e.g. 'Skipping MAT').");
            Console.WriteLine("  --silent              Suppress all informational output except starting and completion.");
            Console.WriteLine("  --verbose             Emit detailed ignored/missing-file diagnostics and record ignored-filenotfound entries in deps outputs.");
            Console.WriteLine("  --smartclobber        Seed candidates from existing .achlist (captures manual overrides like Data\\Interface\\mapicons.swf).");
            Console.WriteLine("  --rebuildcache        Force rebuild of parent archive cache (useful if game updated).");
            Console.WriteLine("  --include-psc         Include available .psc sources for discovered PEX files in achlist.");
            Console.WriteLine("                        Script dependencies are discovered from PEX, not PSC imports.");
            Console.WriteLine("  --preserve-parent-mat Include parent-archive .mat files in achlist without scanning their referenced files.");
        }

        private static Options? ParseArgs(string[] args)
        {
            var opts = new Options();
            int i = 0;

            if (!args[0].StartsWith("-", StringComparison.Ordinal))
            {
                opts.PluginPath = args[0];
                i = 1;
            }

            for (; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg.ToLowerInvariant())
                {
                    case "--gameroot":
                        if (++i >= args.Length) return null;
                        opts.GameRootOverride = args[i];
                        break;
                    case "--xboxdata":
                        if (++i >= args.Length) return null;
                        opts.XboxDataOverride = args[i];
                        break;
                    case "--ps5data":
                        if (++i >= args.Length) return null;
                        opts.PS5DataOverride = args[i];
                        break;
                    case "--tifroot":
                        if (++i >= args.Length) return null;
                        opts.TifRootOverride = args[i];
                        break;
                    case "--scriptsroot":
                        if (++i >= args.Length) return null;
                        opts.ScriptsRootOverride = args[i];
                        break;
                    case "--test":
                        opts.TestMode = true;
                        break;
                    case "--quiet":
                        opts.Quiet = true;
                        break;
                    case "--silent":
                        opts.Silent = true;
                        break;
                    case "--smartclobber":
                        opts.SmartClobber = true;
                        break;
                    case "--rebuildcache":
                        opts.RebuildCache = true;
                        break;
                    case "--verbose":
                        opts.Verbose = true;
                        break;
                    case "--include-psc":
                        opts.IncludePsc = true;
                        break;
                    case "--preserve-parent-mat":
                        opts.PreserveParentMat = true;
                        break;
                    default:
                        Console.Error.WriteLine($"Unknown option: {arg}");
                        return null;
                }
            }

            if (string.IsNullOrWhiteSpace(opts.PluginPath))
                return null;

            // if --silent is set, it implies --quiet
            if (opts.Silent)
                opts.Quiet = true;

            return opts;
        }

        private static string? FindCreationKitIni(string gameRoot)
        {
            string custom = Path.Combine(gameRoot, "CreationKitCustom.ini");
            if (File.Exists(custom)) return custom;
            string ini = Path.Combine(gameRoot, "CreationKit.ini");
            return File.Exists(ini) ? ini : null;
        }

        private static string InferXboxDataRoot(string gameRoot, string? iniPath)
        {
            if (iniPath == null)
            {
                string fallback = Path.Combine(gameRoot, "XBOX", "Data");
                if (Directory.Exists(fallback)) return fallback;
                throw new InvalidOperationException("Unable to infer XBOX Data root and CreationKit.ini not found.");
            }

            string xbPath = "";
            string currentSection = "";
            foreach (var lineRaw in File.ReadAllLines(iniPath))
            {
                string line = lineRaw.Trim();
                if (line.StartsWith(";") || line.Length == 0) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    currentSection = line.Substring(1, line.Length - 2);
                    continue;
                }

                if (!string.Equals(currentSection, "Audio", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (line.StartsWith("sPathToVoiceOutputXB", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = line.Split('=', 2);
                    if (parts.Length == 2)
                    {
                        xbPath = parts[1].Trim();
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(xbPath))
            {
                string fallback = Path.Combine(gameRoot, "XBOX", "Data");
                if (Directory.Exists(fallback)) return fallback;
                throw new InvalidOperationException("sPathToVoiceOutputXB not found in CreationKit.ini; use --xboxdata.");
            }

            string[] segs = xbPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length < 2)
                throw new InvalidOperationException("sPathToVoiceOutputXB value is unexpected: " + xbPath);

            string xbRoot = Path.Combine(gameRoot, segs[0]); // XBOX
            string xbData = Path.Combine(xbRoot, segs[1]);   // XBOX\Data

            if (!Directory.Exists(xbData))
                throw new DirectoryNotFoundException("Inferred XBOX Data root not found: " + xbData);

            return xbData;
        }

        private static string? InferPS5DataRoot(string gameRoot)
        {
            // PS5 data root follows similar pattern to Xbox: <GameRoot>\PS5\Data
            string fallback = Path.Combine(gameRoot, "PS5", "Data");
            return Directory.Exists(fallback) ? fallback : null;
        }

        private static string NormalizeRel(string rel)
        {
            rel = rel.Replace('/', '\\');
            if (rel.StartsWith(".\\", StringComparison.Ordinal))
                rel = rel.Substring(2);
            return rel;
        }

        private static IEnumerable<string> ExtractPrintableStrings(byte[] data, int minLen)
        {
            var sb = new StringBuilder();
            foreach (byte b in data)
            {
                if (b >= 32 && b <= 126)
                {
                    sb.Append((char)b);
                }
                else
                {
                    if (sb.Length >= minLen)
                        yield return sb.ToString();
                    sb.Clear();
                }
            }
            if (sb.Length >= minLen)
                yield return sb.ToString();
        }

        private static void CollectMatPathsFromLmswRecords(
            byte[] pluginBytes,
            string xboxDataRoot,
            HashSet<string> matRelPaths)
        {
            _ = xboxDataRoot;

            const int recordHeaderSize = 24;
            const int groupHeaderSize = 24;

            int pos = 0;
            int len = pluginBytes.Length;
            var groupEnds = new Stack<int>();

            while (pos + 4 <= len)
            {
                while (groupEnds.Count > 0 && pos >= groupEnds.Peek())
                    groupEnds.Pop();

                string sig = ReadAscii4(pluginBytes, pos);
                if (sig == "GRUP")
                {
                    if (pos + groupHeaderSize > len) break;

                    int groupSize = ReadInt32LE(pluginBytes, pos + 4);
                    if (groupSize < groupHeaderSize) break;

                    int groupEnd = pos + groupSize;
                    if (groupEnd > len) break;

                    groupEnds.Push(groupEnd);
                    pos += groupHeaderSize;
                    continue;
                }

                if (pos + recordHeaderSize > len) break;
                int dataSize = ReadInt32LE(pluginBytes, pos + 4);
                if (dataSize < 0) break;

                int payloadStart = pos + recordHeaderSize;
                int payloadEnd = payloadStart + dataSize;
                if (payloadEnd > len) break;

                if (sig == "LMSW")
                {
                    foreach (var sub in EnumerateSubrecords(pluginBytes, payloadStart, dataSize))
                    {
                        if (!string.Equals(sub.Type, "REFL", StringComparison.Ordinal))
                            continue;

                        foreach (string matToken in ScrapeMatTokensFromBlob(pluginBytes, sub.Offset, sub.Length))
                        {
                            string rel = NormalizeMatTokenToRelPath(matToken);
                            if (string.IsNullOrEmpty(rel))
                                continue;
                            matRelPaths.Add(rel);
                        }
                    }
                }

                pos = payloadEnd;
            }
        }

        private static string NormalizeMatTokenToRelPath(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return "";

            string t = token.Replace('/', '\\').Trim().TrimStart('\\');
            int matIndex = t.IndexOf(".mat", StringComparison.OrdinalIgnoreCase);
            if (matIndex >= 0)
                t = t[..(matIndex + 4)];

            if (!t.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                return "";

            if (t.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                return NormalizeRel(t);

            if (t.StartsWith("Materials\\", StringComparison.OrdinalIgnoreCase))
                return NormalizeRel(Path.Combine("Data", t));

            return NormalizeRel(Path.Combine("Data\\Materials", t));
        }

        private static List<(string Type, int Offset, int Length)> EnumerateSubrecords(byte[] payloadSource, int payloadStart, int payloadLength)
        {
            var items = new List<(string Type, int Offset, int Length)>();
            int i = 0;
            while (i + 6 <= payloadLength)
            {
                string type = Encoding.ASCII.GetString(payloadSource, payloadStart + i, 4);
                ushort sz = ReadUInt16LE(payloadSource, payloadStart + i + 4);
                i += 6;

                if (type == "XXXX")
                {
                    if (i + 4 > payloadLength) break;
                    int extSize = ReadInt32LE(payloadSource, payloadStart + i);
                    i += 4;

                    if (i + 6 > payloadLength) break;
                    type = Encoding.ASCII.GetString(payloadSource, payloadStart + i, 4);
                    i += 4;
                    _ = ReadUInt16LE(payloadSource, payloadStart + i);
                    i += 2;

                    if (extSize < 0 || i + extSize > payloadLength) break;
                    items.Add((type, payloadStart + i, extSize));
                    i += extSize;
                    continue;
                }

                if (i + sz > payloadLength) break;
                items.Add((type, payloadStart + i, sz));
                i += sz;
            }

            return items;
        }

        private static List<string> ScrapeMatTokensFromBlob(byte[] blobSource, int blobStart, int blobLength)
        {
            static bool IsTokenChar(byte b)
            {
                if (b >= (byte)'a' && b <= (byte)'z') return true;
                if (b >= (byte)'A' && b <= (byte)'Z') return true;
                if (b >= (byte)'0' && b <= (byte)'9') return true;
                return b is (byte)'\\' or (byte)'/' or (byte)'_' or (byte)'-' or (byte)'.' or (byte)' ';
            }

            var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<string>();

            for (int i = 0; i <= blobLength - 4; i++)
            {
                int idx = blobStart + i;
                if (blobSource[idx] != (byte)'.')
                    continue;

                if (!IsAsciiCI(blobSource[idx + 1], (byte)'m')) continue;
                if (!IsAsciiCI(blobSource[idx + 2], (byte)'a')) continue;
                if (!IsAsciiCI(blobSource[idx + 3], (byte)'t')) continue;

                int end = i + 4;
                int start = i - 1;
                while (start >= 0 && IsTokenChar(blobSource[blobStart + start]))
                    start--;
                start++;

                int tokenLen = end - start;
                if (tokenLen < 6)
                    continue;

                byte[] tmp = new byte[tokenLen];
                int w = 0;
                for (int k = start; k < end; k++)
                {
                    byte c = blobSource[blobStart + k];
                    if (c == 0 || !IsTokenChar(c))
                        continue;
                    tmp[w++] = c;
                }

                if (w < 6)
                    continue;

                string token = Encoding.ASCII.GetString(tmp, 0, w).Trim();
                if (!token.Contains('\\') && !token.Contains('/'))
                    continue;

                token = token.Replace('/', '\\');
                if (results.Add(token))
                    ordered.Add(token);
            }

            return ordered;
        }

        private static bool IsAsciiCI(byte actual, byte expectedLower)
        {
            if (actual == expectedLower)
                return true;
            byte upper = (byte)(expectedLower - 32);
            return actual == upper;
        }

        private static string ReadAscii4(byte[] data, int offset)
        {
            if (offset + 4 > data.Length)
                return "";
            return Encoding.ASCII.GetString(data, offset, 4);
        }

        private static int ReadInt32LE(byte[] data, int offset)
        {
            return data[offset]
                | (data[offset + 1] << 8)
                | (data[offset + 2] << 16)
                | (data[offset + 3] << 24);
        }

        private static ushort ReadUInt16LE(byte[] data, int offset)
        {
            return (ushort)(data[offset] | (data[offset + 1] << 8));
        }

        private static string GetRelativePath(string root, string fullPath)
        {
#if NET8_0_OR_GREATER
            return Path.GetRelativePath(root, fullPath);
#else
            var u1 = new Uri(root.EndsWith("\\") ? root : root + "\\");
            var u2 = new Uri(fullPath);
            return Uri.UnescapeDataString(u1.MakeRelativeUri(u2).ToString()).Replace('/', '\\');
#endif
        }

        private static void AddFile(
            DependencyManifest manifest,
            HashSet<string> achlist,
            string relPcPath,
            FileKind kind,
            string source,
            string gameRoot,
            string xboxDataRoot,
            string? ps5DataRoot = null)
        {
            relPcPath = NormalizeRel(relPcPath);
            string fullPc = Path.Combine(gameRoot, relPcPath);
            if (!File.Exists(fullPc))
            {
                // Track missing files for discard list
                AddIgnoredFileNotFound(manifest, relPcPath, $"missing-{source}");
                return;
            }

            string? xboxRel = null;
            string? ps5Rel = null;

            if (relPcPath.StartsWith("Data\\Sound", StringComparison.OrdinalIgnoreCase) ||
                relPcPath.StartsWith("Data\\Textures", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(
                    xboxDataRoot,
                    GetRelativePath(Path.Combine(gameRoot, "Data"), fullPc));

                if (File.Exists(candidate))
                {
                    xboxRel = BuildXboxRelativePath(xboxDataRoot, candidate);
                }

                if (!string.IsNullOrEmpty(ps5DataRoot))
                {
                    string ps5Candidate = Path.Combine(
                        ps5DataRoot,
                        GetRelativePath(Path.Combine(gameRoot, "Data"), fullPc));

                    if (File.Exists(ps5Candidate))
                    {
                        ps5Rel = BuildPS5RelativePath(ps5DataRoot, ps5Candidate);
                    }
                }
            }

            achlist.Add(relPcPath);

            if (!manifest.Files.Any(f => f.PcPath.Equals(relPcPath, StringComparison.OrdinalIgnoreCase)))
            {
                manifest.Files.Add(new FileEntry
                {
                    PcPath = relPcPath,
                    XboxPath = xboxRel,
                    PS5Path = ps5Rel,
                    Kind = kind.ToString().ToLowerInvariant(),
                    Source = source
                });
            }
        }

        private static void AddBackupOnlyFile(DependencyManifest manifest, string relPcPath, string source)
        {
            relPcPath = NormalizeRel(relPcPath);
            if (!manifest.Files.Any(f => string.Equals(f.PcPath, relPcPath, StringComparison.OrdinalIgnoreCase)))
            {
                manifest.Files.Add(new FileEntry
                {
                    PcPath = relPcPath,
                    XboxPath = null,
                    Kind = FileKind.BackupOnly.ToString().ToLowerInvariant(),
                    Source = source
                });
            }
        }

        private static void AddIgnoredFileNotFound(DependencyManifest manifest, string relPcPath, string source)
        {
            relPcPath = NormalizeRel(relPcPath);
            if (!manifest.Files.Any(f => string.Equals(f.PcPath, relPcPath, StringComparison.OrdinalIgnoreCase)))
            {
                manifest.Files.Add(new FileEntry
                {
                    PcPath = relPcPath,
                    XboxPath = null,
                    Kind = FileKind.Missing.ToString().ToLowerInvariant(),
                    Source = $"ignored-filenotfound:{source}"
                });
            }
        }

        private static void CollectIconsAndPreviews(
            DependencyManifest manifest,
            HashSet<string> achlist,
            string pluginName,
            string gameRoot,
            string xboxDataRoot,
            string tifRoot)
        {
            string dataRoot = Path.Combine(gameRoot, "Data");
            string[] iconTypes =
            {
                "InventoryIcons",
                "ShipBuilderIcons",
                "WorkshopIcons"
            };

            int ddsCount = 0;
            int tifFoundCount = 0;

            foreach (var type in iconTypes)
            {
                string root = Path.Combine(dataRoot, "Textures", "Interface", type, pluginName + ".esm");
                if (!Directory.Exists(root)) continue;

                foreach (string dds in Directory.EnumerateFiles(root, "*.dds", SearchOption.AllDirectories))
                {
                    ddsCount++;
                    string relUnderData = GetRelativePath(dataRoot, dds);
                    string relPc = NormalizeRel(Path.Combine("Data", relUnderData));

                    // Add DDS icon
                    AddFile(manifest, achlist, relPc, FileKind.Icon, $"icon-{type.ToLowerInvariant()}", gameRoot, xboxDataRoot);

                    // Add corresponding TIF: Data\Textures\Interface\... → tifRoot\Interface\...
                    // Example DDS: Data\Textures\Interface\InventoryIcons\ZeeOgresEnhancedOutposts.esm\000000CCMC.dds
                    // Calculate: Interface\InventoryIcons\ZeeOgresEnhancedOutposts.esm\000000CCMC.tif
                    string relUnderTextures = relPc.Substring("Data\\Textures\\".Length);
                    string tifSubPath = Path.ChangeExtension(relUnderTextures, ".tif");
                    string tifFull = Path.Combine(tifRoot, tifSubPath);

                    // Debug log (first 3 only)
                    //if (tifFoundCount < 3 && File.Exists(tifFull))
                    //{
                    //    string relTifForLog = GetRelativePath(gameRoot, tifFull);
                    //    Log.Info($"[4-DEBUG] TIF mapping: {relPc} → {relTifForLog}");
                    //}

                    if (File.Exists(tifFull))
                    {
                        tifFoundCount++;
                        // Use FULL absolute path - let AddBackupOnlyFile normalize it
                        AddBackupOnlyFile(manifest, tifFull, "interface-icon-tif");
                    }
                }
            }

            Log.Info($"[4] Found {ddsCount} interface icons, {tifFoundCount} corresponding TIF files");
        }

        private static void CollectVoiceAssets(
            DependencyManifest manifest,
            HashSet<string> achlist,
            string pluginName,
            string gameRoot,
            string xboxDataRoot,
            string? ps5DataRoot)
        {
            string dataRoot = Path.Combine(gameRoot, "Data");

            string devVoiceRoot = Path.Combine(dataRoot, "Sound", "Voice", pluginName + ".esp");
            if (Directory.Exists(devVoiceRoot))
            {
                foreach (var f in Directory.EnumerateFiles(devVoiceRoot, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    // All ESP voice files (WAV, WEM, LIP, TXT, DAT) are BackupOnly - not for distribution
                    if (ext is ".wav" or ".wem" or ".lip" or ".txt" or ".dat")
                    {
                        // Filter out wwise.dat files
                        if (Path.GetFileName(f).Equals("wwise.dat", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string relUnderData = GetRelativePath(dataRoot, f);
                        string relPc = NormalizeRel(Path.Combine("Data", relUnderData));
                        AddBackupOnlyFile(manifest, relPc, "pc-voice-dev");
                    }
                }
            }

            // Only ESM voice files are distributed
            string pcVoiceRoot = Path.Combine(dataRoot, "Sound", "Voice", pluginName + ".esm");
            if (Directory.Exists(pcVoiceRoot))
            {
                foreach (var f in Directory.EnumerateFiles(pcVoiceRoot, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".wem" or ".ffxanim")
                    {
                        string relUnderData = GetRelativePath(dataRoot, f);
                        string relPc = NormalizeRel(Path.Combine("Data", relUnderData));
                        AddFile(manifest, achlist, relPc, FileKind.Voice, "pc-voice-runtime", gameRoot, xboxDataRoot, ps5DataRoot);
                    }
                }
            }

            if (Directory.Exists(xboxDataRoot))
            {
                // XBOX dev voice (esp) - check ESP first but output as ESM path
                // because voice normalization will rename ESP to ESM before backup runs
                string xbVoiceEspRoot = Path.Combine(xboxDataRoot, "Sound", "Voice", pluginName + ".esp");
                string xbVoiceEsmRoot = Path.Combine(xboxDataRoot, "Sound", "Voice", pluginName + ".esm");

                // Check ESP folder first (development state)
                if (Directory.Exists(xbVoiceEspRoot))
                {
                    foreach (var f in Directory.EnumerateFiles(xbVoiceEspRoot, "*.*", SearchOption.AllDirectories))
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is ".wem" or ".wav" or ".lip" or ".txt" or ".dat")
                        {
                            // Filter out wwise.dat files
                            if (Path.GetFileName(f).Equals("wwise.dat", StringComparison.OrdinalIgnoreCase))
                                continue;

                            // Convert ESP path to ESM path for CSV output
                            string relXbEsp = BuildXboxRelativePath(xboxDataRoot, f);
                            string relXbEsm = relXbEsp.Replace($"\\{pluginName}.esp\\", $"\\{pluginName}.esm\\", StringComparison.OrdinalIgnoreCase);

                            if (!manifest.Files.Any(fe => fe.XboxPath == relXbEsm))
                            {
                                manifest.Files.Add(new FileEntry
                                {
                                    PcPath = "",
                                    XboxPath = relXbEsm,
                                    Kind = FileKind.Voice.ToString().ToLowerInvariant(),
                                    Source = ext == ".wem" ? "xbox-voice-runtime" : "xbox-voice-dev"
                                });
                            }
                        }
                    }
                }

                // Also check ESM folder (if already normalized)
                if (Directory.Exists(xbVoiceEsmRoot))
                {
                    foreach (var f in Directory.EnumerateFiles(xbVoiceEsmRoot, "*.*", SearchOption.AllDirectories))
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is ".wem" or ".wav" or ".lip" or ".txt" or ".dat")
                        {
                            // Filter out wwise.dat files
                            if (Path.GetFileName(f).Equals("wwise.dat", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string relXb = BuildXboxRelativePath(xboxDataRoot, f);
                            if (!manifest.Files.Any(fe => fe.XboxPath == relXb))
                            {
                                manifest.Files.Add(new FileEntry
                                {
                                    PcPath = "",
                                    XboxPath = relXb,
                                    Kind = FileKind.Voice.ToString().ToLowerInvariant(),
                                    Source = ext == ".wem" ? "xbox-voice-runtime" : "xbox-voice-dev"
                                });
                            }
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(ps5DataRoot) && Directory.Exists(ps5DataRoot))
            {
                // PS5 voice - check ESP first but output as ESM path
                // because voice normalization will rename ESP to ESM before backup runs
                string ps5VoiceEspRoot = Path.Combine(ps5DataRoot, "Sound", "Voice", pluginName + ".esp");
                string ps5VoiceEsmRoot = Path.Combine(ps5DataRoot, "Sound", "Voice", pluginName + ".esm");

                // Check ESP folder first (development state)
                if (Directory.Exists(ps5VoiceEspRoot))
                {
                    foreach (var f in Directory.EnumerateFiles(ps5VoiceEspRoot, "*.*", SearchOption.AllDirectories))
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is ".wem" or ".wav" or ".lip" or ".txt" or ".dat")
                        {
                            // Filter out wwise.dat files
                            if (Path.GetFileName(f).Equals("wwise.dat", StringComparison.OrdinalIgnoreCase))
                                continue;

                            // Convert ESP path to ESM path for CSV output
                            string relPs5Esp = BuildPS5RelativePath(ps5DataRoot, f);
                            string relPs5Esm = relPs5Esp.Replace($"\\{pluginName}.esp\\", $"\\{pluginName}.esm\\", StringComparison.OrdinalIgnoreCase);

                            if (!manifest.Files.Any(fe => fe.PS5Path == relPs5Esm))
                            {
                                manifest.Files.Add(new FileEntry
                                {
                                    PcPath = "",
                                    XboxPath = "",
                                    PS5Path = relPs5Esm,
                                    Kind = FileKind.Voice.ToString().ToLowerInvariant(),
                                    Source = ext == ".wem" ? "ps5-voice-runtime" : "ps5-voice-dev"
                                });
                            }
                        }
                    }
                }

                // Also check ESM folder (if already normalized)
                if (Directory.Exists(ps5VoiceEsmRoot))
                {
                    foreach (var f in Directory.EnumerateFiles(ps5VoiceEsmRoot, "*.*", SearchOption.AllDirectories))
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext is ".wem" or ".wav" or ".lip" or ".txt" or ".dat")
                        {
                            // Filter out wwise.dat files
                            if (Path.GetFileName(f).Equals("wwise.dat", StringComparison.OrdinalIgnoreCase))
                                continue;

                            string relPs5 = BuildPS5RelativePath(ps5DataRoot, f);
                            if (!manifest.Files.Any(fe => fe.PS5Path == relPs5))
                            {
                                manifest.Files.Add(new FileEntry
                                {
                                    PcPath = "",
                                    XboxPath = "",
                                    PS5Path = relPs5,
                                    Kind = FileKind.Voice.ToString().ToLowerInvariant(),
                                    Source = ext == ".wem" ? "ps5-voice-runtime" : "ps5-voice-dev"
                                });
                            }
                        }
                    }
                }
            }
        }

        // Achlist writer (JSON array, ASCII, CRLF, no BOM)
        private static void WriteAchlistJsonAsciiCrLf(string path, IEnumerable<string> items)
        {
            var arr = items.ToArray();
            // Use source-generated serialization for trim safety
            var json = JsonSerializer.Serialize(arr, AchlistSerializerContext.Default.StringArray);

            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var sw = new StreamWriter(fs, Encoding.ASCII);
            sw.NewLine = "\r\n";
            foreach (var line in json.Split('\n'))
            {
                sw.Write(line.TrimEnd('\r'));
                sw.Write(sw.NewLine);
            }
            sw.Flush();
        }

        private static bool IsMissingDependency(FileEntry file) =>
            file.Kind.Equals("missing", StringComparison.OrdinalIgnoreCase) ||
            file.Source.StartsWith("ignored-filenotfound:", StringComparison.OrdinalIgnoreCase);

        internal static int WriteBackupDepsCsv(string path, IEnumerable<FileEntry> files, bool preserveParentMat) =>
            WriteDepsCsv(path, files.Where(f =>
                !IsMissingDependency(f) &&
                (!f.Kind.Equals("parentmatch", StringComparison.OrdinalIgnoreCase) ||
                 (preserveParentMat && f.PcPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)))));

        internal static int WriteParentDepsCsv(string path, IEnumerable<FileEntry> files) =>
            WriteDepsCsv(path, files.Where(f => f.Kind.Equals("parentmatch", StringComparison.OrdinalIgnoreCase)));

        internal static int WriteMissingDepsCsv(string path, IEnumerable<FileEntry> files) =>
            WriteDepsCsv(path, files.Where(IsMissingDependency));

        // Lightweight CSV writer for dependencies
        private static int WriteDepsCsv(string path, IEnumerable<FileEntry> files)
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var sw = new StreamWriter(fs, Encoding.UTF8);
            sw.WriteLine("kind,source,pcpath,xboxpath,ps5path");
            int count = 0;
            foreach (var f in files.OrderBy(x => x.Kind).ThenBy(x => x.PcPath, StringComparer.OrdinalIgnoreCase))
            {
                string pc = (f.PcPath ?? "").Replace(',', ';');
                string xb = (f.XboxPath ?? "").Replace(',', ';');
                string ps5 = (f.PS5Path ?? "").Replace(',', ';');
                sw.WriteLine($"{f.Kind},{f.Source},{pc},{xb},{ps5}");
                count++;
            }
            sw.Flush();
            return count;
        }

        private static void WriteDepsJson(string path, DependencyManifest manifest)
        {
            string json = JsonSerializer.Serialize(manifest, AchlistSerializerContext.Default.DependencyManifest);
            File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }



        // =====================================================================
        // Script discovery
        // =====================================================================

        // Convert Bethesda Script Name to PSC relative path
        private static string ScriptNameToPscRel(string name)
        {
            string path = name.Replace(':', '\\');
            return NormalizeRel(Path.Combine("Data", "Scripts", "Source", path + ".psc"));
        }

        // Convert Bethesda Script Name to PEX relative path   
        private static string ScriptNameToPexRel(string name)
        {
            string path = name.Replace(':', '\\');
            return NormalizeRel(Path.Combine("Data", "Scripts", path + ".pex"));
        }



        // Find plugin tokens that correspond to available scripts.
        internal static HashSet<string> ExtractScriptNamesFromPlugin(byte[] pluginBytes, string gameRoot, IReadOnlyDictionary<string, string> parentArchiveIndex)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var checkedCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Script names may be unqualified or contain colon-delimited namespaces.
            var rx = new Regex(@"\b([A-Za-z_][A-Za-z0-9_]*(?::[A-Za-z_][A-Za-z0-9_]*)*)\b",
                               RegexOptions.Multiline);

            void Scan(string text)
            {
                foreach (Match m in rx.Matches(text))
                {
                    string candidate = m.Groups[1].Value;
                    if (!checkedCandidates.Add(candidate))
                        continue;

                    string pscRel = ScriptNameToPscRel(candidate);
                    string pexRel = ScriptNameToPexRel(candidate);

                    // Parent scripts may exist only inside an archive.
                    if (parentArchiveIndex.ContainsKey(pexRel.ToLowerInvariant()) ||
                        File.Exists(Path.Combine(gameRoot, pscRel)) || File.Exists(Path.Combine(gameRoot, pexRel)))
                    {
                        names.Add(candidate);
                    }
                }
            }

            Scan(Encoding.ASCII.GetString(pluginBytes));
            // Compressed VMAD data is invisible to the raw plugin scan. Reuse the
            // same candidate cache and restrict the extra search to script metadata.
            foreach (var record in PluginRecords(pluginBytes))
            {
                if (!record.Compressed || record.Deleted) continue;
                var data = TryDecompressRecordPayload(Slice(pluginBytes, record.Start, record.Size));
                if (data == null)
                {
                    Log.Warn($"Cannot decompress {record.Type} {record.FormId:X8} for script discovery.");
                    continue;
                }
                foreach (string vmad in ExtractStringSubrecords(data, "VMAD"))
                    Scan(vmad);
            }
            return names;
        }


        private static void CollectMatDdsTokensFromJson(JsonElement element, List<string> tokens)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var prop in element.EnumerateObject())
                    {
                        if ((prop.NameEquals("File") || prop.NameEquals("FileName")) &&
                            prop.Value.ValueKind == JsonValueKind.String)
                        {
                            string? val = prop.Value.GetString();
                            if (!string.IsNullOrWhiteSpace(val) &&
                                val.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                            {
                                tokens.Add(val);
                            }
                        }

                        CollectMatDdsTokensFromJson(prop.Value, tokens);
                    }
                    break;

                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                        CollectMatDdsTokensFromJson(item, tokens);
                    break;
            }
        }

        private static string? NormalizeDdsPathFromMat(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Replace('/', '\\').Replace("\\\\", "\\").Trim();

            int idxDataTex = s.IndexOf("Data\\Textures\\", StringComparison.OrdinalIgnoreCase);
            if (idxDataTex >= 0) return NormalizeRel(s.Substring(idxDataTex));

            int idxTextures = s.IndexOf("Textures\\", StringComparison.OrdinalIgnoreCase);
            if (idxTextures >= 0) return NormalizeRel(Path.Combine("Data", s.Substring(idxTextures)));

            if (!s.EndsWith(".dds", StringComparison.OrdinalIgnoreCase)) return null;
            return NormalizeRel(Path.Combine("Data", "Textures", s.TrimStart('\\')));
        }
        private sealed class PndtExtract
        {
            public readonly HashSet<string> Anam = new(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Modl = new(StringComparer.OrdinalIgnoreCase);
        }

        private static void CollectBiomeMapsFromPndtFull(
                        DependencyManifest manifest,
                        HashSet<string> achlist,
                        HashSet<string> nifRelPaths,
                        string pluginFileNameWithExt,
                        byte[] pluginBytes,
                        string gameRoot,
                        string xboxDataRoot)

        {
            // NOTE: Despite the method name, BIOM inference is now keyed off PNDT:ANAM (not FULL).
            // We want: Data\PlanetData\BiomeMaps\<pluginBaseName>.esm\<PNDT ANAM>.biom

            var pndt = ExtractPndtStrings(pluginBytes);

            if (pndt.Anam.Count == 0 && pndt.Modl.Count == 0)
            {
                Log.Warn("[4b] No PNDT ANAM/MODL strings found while parsing plugin bytes. (No BIOM inference or PNDT model dependencies possible.)");
                return;
            }

            if (pndt.Anam.Count > 0)
                Log.Info($"[4b] PNDT ANAM strings found: {pndt.Anam.Count}");
            if (pndt.Modl.Count > 0)
                Log.Info($"[4b] PNDT MODL strings found: {pndt.Modl.Count}");

            string pluginBaseName = Path.GetFileNameWithoutExtension(pluginFileNameWithExt);
            string pluginFolderName = pluginBaseName + ".esm";

            // ---- BIOM inference from ANAM ----
            int biomFound = 0;
            int biomMissing = 0;

            foreach (string anam in pndt.Anam.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                string safeName = anam.Trim();
                if (safeName.Length == 0)
                    continue;

                string biomRel = NormalizeRel(Path.Combine(
                    "Data",
                    "PlanetData",
                    "BiomeMaps",
                    pluginFolderName,
                    safeName + ".biom"));

                string biomFull = Path.Combine(gameRoot, biomRel);

                if (File.Exists(biomFull))
                {
                    biomFound++;
                    AddFile(manifest, achlist, biomRel, FileKind.Biom, "pndt-anam-inferred", gameRoot, xboxDataRoot);
                }
                else
                {
                    biomMissing++;
                    Log.Warn($"[WARN] Missing inferred BIOM: {biomRel}");
                }
            }

            if (pndt.Anam.Count > 0)
                Log.Info($"[4b] BIOM inference results: found {biomFound}, missing {biomMissing}");

            // ---- Model dependencies from MODL (planet_Nirn.nif etc.) ----
            int nifFound = 0;
            int nifMissing = 0;

            foreach (string modl in pndt.Modl.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                string s = modl.Trim();
                if (s.Length == 0)
                    continue;

                if (!s.EndsWith(".nif", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (TryResolveModelPath(s, gameRoot, out string rel))
                {
                    nifFound++;

                    // add to seed set so phase [2] will walk it
                    nifRelPaths.Add(rel);

                    AddFile(manifest, achlist, rel, FileKind.Nif, "pndt-modl", gameRoot, xboxDataRoot);
                    Log.Info($"[1d] PNDT MODL model resolved: {rel}");
                }
                else
                {
                    nifMissing++;

                    // Log both expected candidates for clarity
                    string raw = NormalizeRel(s.Replace('/', '\\')).TrimStart('\\');

                    string c1 = raw.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase)
                        ? raw
                        : NormalizeRel(Path.Combine("Data", raw));

                    string rawNoData = raw.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase)
                        ? raw.Substring("Data\\".Length)
                        : raw;

                    string c2 = (!rawNoData.StartsWith("Meshes\\", StringComparison.OrdinalIgnoreCase))
                        ? NormalizeRel(Path.Combine("Data", "Meshes", rawNoData))
                        : "(n/a)";

                    Log.Warn($"[WARN] Missing PNDT MODL NIF. Tried: {c1}" + (c2 != "(n/a)" ? $" OR {c2}" : ""));
                }
            }




            if (pndt.Modl.Count > 0)
                Log.Info($"[4b] PNDT MODL NIF results: found {nifFound}, missing {nifMissing}");
        }

        private readonly record struct PluginRecord(string Type, uint Flags, uint FormId, int Start, int Size)
        {
            public bool Compressed => (Flags & 0x40000) != 0;
            public bool Deleted => (Flags & 0x20) != 0;
        }

        // GRUP sizes include the header. Ordinary record sizes count only the payload.
        private static IEnumerable<PluginRecord> PluginRecords(byte[] bytes)
        {
            const int header = 24;
            var ends = new Stack<int>();
            ends.Push(bytes.Length);
            int pos = 0;
            while (ends.Count > 0)
            {
                int remaining = ends.Peek() - pos;
                if (remaining == 0)
                {
                    ends.Pop();
                    continue;
                }
                if (remaining < header) yield break;
                string type = ReadFourCC(bytes, pos);
                uint size = ReadU32(bytes, pos + 4);
                if (type == "GRUP")
                {
                    if (size < header || size > remaining) yield break;
                    ends.Push(pos + (int)size);
                    pos += header;
                    continue;
                }
                if (size > remaining - header) yield break;
                yield return new PluginRecord(type, ReadU32(bytes, pos + 8), ReadU32(bytes, pos + 12),
                    pos + header, (int)size);
                pos += header + (int)size;
            }
        }

        internal static IEnumerable<string> FaceGenNifs(byte[] pluginBytes, string pluginFile, string gameRoot)
        {
            const string root = @"Data\Meshes\Actors\Character\FaceGenData\FaceGeom";
            string name = Path.GetFileName(pluginFile);
            // An ESP may already have its runtime assets under the ESM name, like voice files.
            string primary = Path.Combine(root, name);
            string runtime = Path.Combine(root, Path.ChangeExtension(name, ".esm"));
            bool hasPrimary = Directory.Exists(Path.Combine(gameRoot, primary));
            bool hasRuntime = name.EndsWith(".esp", StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(Path.Combine(gameRoot, runtime));
            // Appearance data alone does not imply a generated face was exported.
            if (!hasPrimary && !hasRuntime) yield break;

            var seen = new HashSet<uint>();
            foreach (var record in PluginRecords(pluginBytes))
            {
                if (record.Type != "NPC_" || record.Deleted) continue;
                uint localId = record.FormId & 0x00FFFFFF;
                if (localId == 0 || !seen.Add(localId)) continue;
                string file = $"{localId:X8}.nif";
                string rel = Path.Combine(primary, file);
                if (hasPrimary && File.Exists(Path.Combine(gameRoot, rel)))
                    yield return rel;
                else if (hasRuntime)
                {
                    rel = Path.Combine(runtime, file);
                    if (File.Exists(Path.Combine(gameRoot, rel))) yield return rel;
                }
            }
        }

        private static PndtExtract ExtractPndtStrings(byte[] pluginBytes)
        {
            var results = new PndtExtract();
            foreach (var record in PluginRecords(pluginBytes))
            {
                if (record.Type != "PNDT") continue;
                byte[] payload = Slice(pluginBytes, record.Start, record.Size);
                byte[] recordData = record.Compressed ? TryDecompressRecordPayload(payload) ?? payload : payload;
                foreach (var anam in ExtractStringSubrecords(recordData, "ANAM"))
                    if (!string.IsNullOrWhiteSpace(anam)) results.Anam.Add(anam.Trim());
                foreach (var modl in ExtractStringSubrecords(recordData, "MODL"))
                    if (!string.IsNullOrWhiteSpace(modl)) results.Modl.Add(modl.Trim());
            }
            return results;
        }

        private static int SeedAchlistCandidatesFromExisting(string achlistPath, HashSet<string> achlist)
        {
            try
            {
                // Your achlist is written as a JSON string array.
                string json = File.ReadAllText(achlistPath, Encoding.ASCII);

                //string[]? items = JsonSerializer.Deserialize<string[]>(json);

                string[]? items = JsonSerializer.Deserialize(json, AchlistSerializerContext.Default.StringArray);

                if (items == null || items.Length == 0)
                    return 0;

                int added = 0;
                foreach (string raw in items)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        continue;

                    string rel = NormalizeRel(raw.Trim());

                    // Keep scope tight: only accept Data\... relative paths
                    if (!rel.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (achlist.Add(rel))
                        added++;
                }

                return added;
            }
            catch (Exception ex)
            {
                Log.Warn($"[WARN] --smartclobber failed to read/parse existing achlist '{achlistPath}': {ex.GetType().Name}: {ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// Extract string payloads from a specific subrecord type within a record payload.
        /// Handles XXXX extended-size subrecords.
        /// </summary>
        private static IEnumerable<string> ExtractStringSubrecords(byte[] recordData, string wantedFourCC)
        {
            const int SubHeader = 6;
            int pos = 0;
            int len = recordData.Length;

            uint? extendedSize = null;

            while (pos + SubHeader <= len)
            {
                string sub = ReadFourCC(recordData, pos);
                ushort sz16 = ReadU16(recordData, pos + 4);
                pos += SubHeader;

                uint size = extendedSize ?? sz16;
                extendedSize = null;

                if (sub == "XXXX")
                {
                    // XXXX: next subrecord uses 32-bit size stored in this data
                    if (pos + sz16 <= len && sz16 == 4)
                    {
                        extendedSize = ReadU32(recordData, pos);
                    }
                    pos += sz16;
                    continue;
                }

                if (pos + size > len)
                    yield break; // corrupt / truncated

                if (sub == wantedFourCC)
                {
                    var bytes = Slice(recordData, pos, checked((int)size));
                    string str = Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
                    if (str.Length > 0)
                        yield return str;
                }

                pos += checked((int)size);
            }
        }

        private static byte[]? TryDecompressRecordPayload(byte[] payload)
        {
            try
            {
                if (payload.Length < 5)
                    return null;

                int expected = checked((int)ReadU32(payload, 0));
                if (expected <= 0 || expected > 256 * 1024 * 1024) // sanity cap
                    return null;

                using var input = new MemoryStream(payload, 4, payload.Length - 4, writable: false);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream(capacity: expected);

                z.CopyTo(output);
                var data = output.ToArray();

                // Some plugins may not match expected exactly; accept what we got if non-empty
                return data.Length > 0 ? data : null;
            }
            catch
            {
                return null;
            }
        }
        private static bool TryResolveModelPath(
                       string modlRaw,
                       string gameRoot,
                       out string resolvedRel)
        {
            resolvedRel = "";

            string raw = NormalizeRel(modlRaw.Replace('/', '\\')).TrimStart('\\');

            // Candidate #1: Data\<raw>
            string c1Rel = raw.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase)
                ? raw
                : NormalizeRel(Path.Combine("Data", raw));

            string c1Full = Path.Combine(gameRoot, c1Rel);
            if (File.Exists(c1Full))
            {
                resolvedRel = c1Rel;
                return true;
            }

            // Candidate #2: Data\Meshes\<raw> (if not already Meshes-rooted)
            string rawNoData = raw.StartsWith("Data\\", StringComparison.OrdinalIgnoreCase)
                ? raw.Substring("Data\\".Length)
                : raw;

            if (!rawNoData.StartsWith("Meshes\\", StringComparison.OrdinalIgnoreCase))
            {
                string c2Rel = NormalizeRel(Path.Combine("Data", "Meshes", rawNoData));
                string c2Full = Path.Combine(gameRoot, c2Rel);

                if (File.Exists(c2Full))
                {
                    resolvedRel = c2Rel;
                    return true;
                }
            }

            return false;
        }




        private static string ReadFourCC(byte[] bytes, int offset)
        {
            // bytes are ASCII for record/subrecord names
            return Encoding.ASCII.GetString(bytes, offset, 4);
        }

        private static ushort ReadU16(byte[] bytes, int offset)
        {
            return (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
        }

        private static uint ReadU32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset]
                | (bytes[offset + 1] << 8)
                | (bytes[offset + 2] << 16)
                | (bytes[offset + 3] << 24));
        }

        private static byte[] Slice(byte[] bytes, int offset, int count)
        {
            var buf = new byte[count];
            Buffer.BlockCopy(bytes, offset, buf, 0, count);
            return buf;
        }

        private static Dictionary<string, bool> BuildParentArchiveIndex(string pluginPath, string dataRoot, string gameRoot)
        {
            try
            {
                // Use ModDependencyDiscoveryService to build the parent archive index
                var discoveryService = new ModDependencyDiscoveryService();
                string pluginName = Path.GetFileNameWithoutExtension(pluginPath);
                string modName = pluginName; // For standalone, assume mod name equals plugin name

                var result = discoveryService.CollectInitialFiles(dataRoot, gameRoot, modName, Path.GetFileName(pluginPath));

                // Build a dictionary of all files that matched parent archives
                var index = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in result.Entries.Where(e => e.ParentArchiveMatch))
                {
                    index[entry.RelativeDataPath] = true;
                }

                foreach (var path in result.ParentArchiveReferences)
                {
                    index[path] = true;
                }

                foreach (var path in result.HighProbabilityDiscard)
                {
                    index[path] = true;
                }

                foreach (var path in result.UndefinedDiscard)
                {
                    index[path] = true;
                }

                return index;
            }
            catch (Exception ex)
            {
                Log.Warn($"[WARN] Failed to build parent archive index: {ex.Message}");
                return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            }
        }

    }
}
