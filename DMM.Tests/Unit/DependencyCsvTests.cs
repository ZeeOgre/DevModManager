using DmmDep;

namespace DMM.Tests.Unit;

public sealed class DependencyCsvTests : IDisposable
{
    private readonly string directory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VSCode", "Codex", "dmm-csv-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CsvContainsCopyableFilesButNotParentOrMissingDiagnostics(bool preserveParentMat)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "deps.csv");
        var files = new[]
        {
            new FileEntry { Kind = "pex", Source = "script", PcPath = @"Data\Scripts\Mod.pex", XboxPath = @"XBOX\Data\Mod.pex" },
            new FileEntry { Kind = "backuponly", Source = "source", PcPath = @"Data\Scripts\Source\Mod.psc" },
            new FileEntry { Kind = "voice", Source = "ps5-voice", PS5Path = @"PS5\Data\Mod.wem" },
            new FileEntry { Kind = "warn", Source = "unclassified", PcPath = @"Data\other.bin" },
            new FileEntry { Kind = "parentmatch", Source = "parent-archive:Starfield.ba2", PcPath = @"Data\Scripts\Quest.pex" },
            new FileEntry { Kind = "parentmatch", Source = "parent-archive:Starfield.ba2", PcPath = @"Data\Materials\Parent.MAT" },
            new FileEntry { Kind = "missing", Source = "pex-reference", PcPath = @"Data\Scripts\Missing.pex" },
            new FileEntry { Kind = "warn", Source = "ignored-filenotfound:test", PcPath = @"Data\Missing.bin" }
        };

        int count = DmmDep.Program.WriteBackupDepsCsv(path, files, preserveParentMat);
        string[] lines = File.ReadAllLines(path);
        string parentPath = Path.Combine(directory, "deps_parent.csv");
        int parentCount = DmmDep.Program.WriteParentDepsCsv(parentPath, files);
        string[] parentLines = File.ReadAllLines(parentPath);
        string missingPath = Path.Combine(directory, "deps_missing.csv");
        int missingCount = DmmDep.Program.WriteMissingDepsCsv(missingPath, files);
        string[] missingLines = File.ReadAllLines(missingPath);

        Assert.Equal(2, missingCount);
        Assert.Equal(3, missingLines.Length);
        Assert.Equal(lines[0], missingLines[0]);
        Assert.Contains(missingLines, line => line == @"missing,pex-reference,Data\Scripts\Missing.pex,,");
        Assert.Contains(missingLines, line => line == @"warn,ignored-filenotfound:test,Data\Missing.bin,,");
        Assert.Equal(2, parentCount);
        Assert.Equal(3, parentLines.Length);
        Assert.Equal(lines[0], parentLines[0]);
        Assert.Contains(parentLines, line => line.Contains(@"Data\Scripts\Quest.pex") && line.Contains("Starfield.ba2"));
        Assert.Contains(parentLines, line => line.Contains(@"Data\Materials\Parent.MAT"));
        Assert.Equal(preserveParentMat ? 5 : 4, count);
        Assert.Equal(count + 1, lines.Length);
        Assert.Equal("kind,source,pcpath,xboxpath,ps5path", lines[0]);
        Assert.Contains(lines, line => line.Contains(@"Data\Scripts\Mod.pex") && line.Contains(@"XBOX\Data\Mod.pex"));
        Assert.Contains(lines, line => line.Contains(@"Data\Scripts\Source\Mod.psc"));
        Assert.Contains(lines, line => line.Contains(@"PS5\Data\Mod.wem"));
        Assert.Contains(lines, line => line.Contains(@"Data\other.bin"));
        Assert.DoesNotContain(lines, line => line.Contains("Quest.pex") || line.Contains("Missing"));
        Assert.Equal(preserveParentMat, lines.Any(line => line.Contains("Parent.MAT")));
    }

    [Fact]
    public void MissingCsvIsRewrittenWithHeaderWhenThereAreNoMissingFiles()
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "deps_missing.csv");
        File.WriteAllText(path, "stale data");

        int count = DmmDep.Program.WriteMissingDepsCsv(path, new[]
        {
            new FileEntry { Kind = "pex", Source = "script", PcPath = @"Data\Scripts\Mod.pex" }
        });

        Assert.Equal(0, count);
        Assert.Equal(new[] { "kind,source,pcpath,xboxpath,ps5path" }, File.ReadAllLines(path));
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
