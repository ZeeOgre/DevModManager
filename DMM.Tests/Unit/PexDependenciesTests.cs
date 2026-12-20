using System.Text;
using DmmDep;

namespace DMM.Tests.Unit;

public sealed class PexDependenciesTests : IDisposable
{
    private readonly string directory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VSCode", "Codex", "dmm-pex-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ReadsTypedAndDynamicTargetsButNotOtherStrings()
    {
        string path = WriteScript("Root", Fixture());

        var result = PexDependencies.Read(path);
        var names = result.References.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Quest", "Mod:Slot", "Mod:Owner#Data", "Mod:Property", "Mod:Parameter",
            "Mod:Local", "Mod:Return", "Mod:Static", "Mod:Cast", "Mod:AsTarget", "Utility",
            "Mod:Dynamic", "Mod:Sync", "Mod:Receiver", "Mod:Assigned", "Mod:WrapperTarget"
        };
        Assert.True(expected.SetEquals(names));
        Assert.Contains(result.References, reference => reference.Name == "Mod:WrapperTarget" && reference.IsCandidate);
        Assert.DoesNotContain("Mod:NotADependency", names);
        Assert.Contains(result.Warnings, warning => warning.Contains("CallFunctionNoWait"));
        Assert.Contains(result.Warnings, warning => warning.Contains("runtime values"));
    }

    [Fact]
    public void WalkUsesParentIndexStopsCyclesAndDoesNotNeedSource()
    {
        WriteScript("Root", Fixture());
        WriteScript("Mod:Slot", Fixture("Root"));
        WriteScript("Mod:Property", Fixture("Root"));
        WriteScript("Mod:Static", Fixture("Root"));
        WriteScript("Mod:WrapperTarget", Fixture("Root"));
        WriteScript("Utility", Fixture("ShouldNotBeWalked"));
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Key("Quest")] = "Starfield.ba2",
            [Key("Utility")] = "Starfield.ba2",
            [Key("Mod:Owner")] = "Parent.ba2"
        };
        var lookups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool Exists(string path)
        {
            lookups.TryGetValue(path, out int count);
            lookups[path] = count + 1;
            return File.Exists(path);
        }

        var result = PexScriptWalker.Walk(new[] { "Root", "root" }, directory, parents, Exists);

        Assert.Equal(new[] { "Mod:Property", "Mod:Slot", "Mod:Static", "Mod:WrapperTarget", "Root" }, result.LooseScripts.OrderBy(x => x).ToArray());
        Assert.Contains(result.Warnings, warning => warning.Contains("possible script reference in call argument: Mod:WrapperTarget"));
        Assert.Equal("Parent.ba2", result.ParentScripts["Mod:Owner"]);
        Assert.Equal("Starfield.ba2", result.ParentScripts["Utility"]);
        Assert.All(lookups.Values, count => Assert.Equal(1, count));
        Assert.DoesNotContain(Path.Combine(directory, PexScriptWalker.PexPath("Utility")), lookups.Keys);
        Assert.Contains("Mod:Parameter", result.MissingScripts);
        Assert.Contains("Mod:Dynamic", result.MissingScripts);
        Assert.Contains("Mod:Receiver", result.MissingScripts);
        Assert.DoesNotContain("Mod:NotADependency", result.MissingScripts);
        Assert.DoesNotContain("ShouldNotBeWalked", result.MissingScripts);
    }

    [Fact]
    public void PluginScanFindsUnqualifiedAndNamespacedScriptsAndWalksTheirDependencies()
    {
        WriteScript("tg_mainquest", Fixture("Mod:Dependency"));
        WriteScript("Mod:Dependency", Fixture("tg_mainquest"));
        WriteScript("Mod:Qualified", Fixture("tg_mainquest"));
        string source = Path.Combine(directory, "Data", "Scripts", "Source", "SourceOnly.psc");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "Scriptname SourceOnly");
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Key("Quest")] = "Starfield.ba2",
            [Key("CoreScript")] = "Starfield.ba2"
        };
        byte[] plugin = Encoding.ASCII.GetBytes("\0tg_mainquest\0TG_MAINQUEST\0Mod:Qualified\0CoreScript\0SourceOnly\0NotAScript\0");

        var roots = Program.ExtractScriptNamesFromPlugin(plugin, directory, parents);
        var result = PexScriptWalker.Walk(roots, directory, parents);

        Assert.True(roots.SetEquals(new[] { "tg_mainquest", "Mod:Qualified", "CoreScript", "SourceOnly" }));
        Assert.Contains("tg_mainquest", result.LooseScripts);
        Assert.Contains("Mod:Qualified", result.LooseScripts);
        Assert.Contains("Mod:Dependency", result.LooseScripts);
        Assert.Equal("Starfield.ba2", result.ParentScripts["CoreScript"]);
        Assert.Contains("SourceOnly", result.MissingScripts);
        Assert.DoesNotContain("NotAScript", result.MissingScripts);
    }

    [Fact]
    public void AcceptsBodyOnlySizeButRejectsOtherSizesAndTrailingBytes()
    {
        var result = PexDependencies.Read(WriteScript("BodyOnly", Fixture(sizeAdjustment: -4)));
        Assert.Contains(result.References, r => r.Name == "Quest");
        Assert.Throws<InvalidDataException>(() => PexDependencies.Read(WriteScript("Bad", Fixture(sizeAdjustment: -2))));
        Assert.Throws<InvalidDataException>(() => PexDependencies.Read(WriteScript("Extra", [.. Fixture(sizeAdjustment: -4), 0])));
    }

    private static byte[] Record(string type, uint id, uint flags = 0, params byte[] payload)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(Encoding.ASCII.GetBytes(type));
        writer.Write(payload.Length + (type == "GRUP" ? 24 : 0));
        writer.Write(flags);
        writer.Write(id);
        writer.Write(0L);
        writer.Write(payload);
        return output.ToArray();
    }

    [Theory]
    [InlineData("Crew.esm", "Crew.esm")]
    [InlineData("Crew.esp", "Crew.esp")]
    [InlineData("Crew.esp", "Crew.esm")]
    [InlineData("Crew.esl", "Crew.esl")]
    public void FaceGenUsesActiveNpcLocalIdsAndExistingFiles(string plugin, string folder)
    {
        string root = Path.Combine(@"Data\Meshes\Actors\Character\FaceGenData\FaceGeom", folder);
        Directory.CreateDirectory(Path.Combine(directory, root));
        foreach (int id in new[] { 0x801, 0x802, 0x803, 0x804 })
            File.WriteAllBytes(Path.Combine(directory, root, $"{id:X8}.nif"), []);
        byte[] bytes = Record("GRUP", 0, 0, [
            .. Record("NPC_", 0x01000801, 0x40000),
            .. Record("NPC_", 0x01000802, 0x20),
            .. Record("ACHR", 0x01000803),
            .. Record("NPC_", 0x01000805)]);
        Assert.Equal(Path.Combine(root, "00000801.nif"), Assert.Single(Program.FaceGenNifs(bytes, plugin, directory)));
        Assert.Empty(Program.FaceGenNifs(bytes[..^1], plugin, directory));
    }

    [Fact]
    public void FaceGenOnlyProbesMatchingFoldersAndPrefersEspOverEsm()
    {
        byte[] bytes = Record("NPC_", 0x02000C69);
        Assert.Empty(Program.FaceGenNifs(bytes, "Crew.esp", directory));
        const string root = @"Data\Meshes\Actors\Character\FaceGenData\FaceGeom";
        foreach (string folder in new[] { "Crew.esp", "Crew.esm" })
        {
            string path = Path.Combine(directory, root, folder);
            Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path, "00000C69.nif"), []);
        }
        Assert.Empty(Program.FaceGenNifs(bytes, "Other.esp", directory));
        Assert.Equal(Path.Combine(root, "Crew.esp", "00000C69.nif"),
            Assert.Single(Program.FaceGenNifs(bytes, "Crew.esp", directory)));
    }

    [Fact]
    public void CompressedNpcDiscoversScriptsOnlyInsideVmad()
    {
        WriteScript("Crew:CrimeResponse", Fixture());
        WriteScript("Unrelated", Fixture());
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, true))
        {
            foreach (var (tag, text) in new[] { ("EDID", "Unrelated"), ("VMAD", "Crew:CrimeResponse") })
            {
                writer.Write(Encoding.ASCII.GetBytes(tag));
                writer.Write((ushort)(text.Length + 1));
                writer.Write(Encoding.ASCII.GetBytes(text));
                writer.Write((byte)0);
            }
        }
        using var compressed = new MemoryStream();
        compressed.Write(BitConverter.GetBytes((int)payload.Length));
        using (var z = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Optimal, true))
            z.Write(payload.ToArray());
        var bytes = Record("GRUP", 0, 0, Record("NPC_", 0x01000801, 0x40000, compressed.ToArray()));
        var roots = Program.ExtractScriptNamesFromPlugin(bytes, directory, new Dictionary<string, string>());
        Assert.Equal("Crew:CrimeResponse", Assert.Single(roots));
    }

    [Fact]
    public void TruncatedPexFailsExplicitly()
    {
        string path = WriteScript("Root", Fixture()[..^1]);
        var error = Assert.Throws<InvalidDataException>(() => PexScriptWalker.Walk(new[] { "Root" }, directory, new Dictionary<string, string>()));
        Assert.Contains(path, error.Message);
    }

    private static string Key(string name) => PexScriptWalker.PexPath(name).Replace('/', '\\').ToLowerInvariant();

    private string WriteScript(string name, byte[] bytes)
    {
        string path = Path.Combine(directory, PexScriptWalker.PexPath(name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Fixture(string? onlyType = null, int sizeAdjustment = 0)
    {
        string[] table =
        {
            "", "Root", "Quest", "name", "Mod:Slot[]", "Mod:Owner#Data", "Mod:Property",
            "Mod:Parameter", "Mod:Local", "Mod:Return", "Mod:Static", "function", "dest",
            "Mod:Cast", "Utility", "CallGlobalFunctionNoWait", "Mod:Dynamic", "Mod:NotADependency", onlyType ?? "Root",
            "CallGlobalFunction", "Mod:Sync", "CastAs", "Mod:Receiver", "CallFunctionNoWait", "Mod:Assigned", "targetVar",
            "Mod:AsTarget", "Mod:WrapperTarget"
        };
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        void Text(string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write((ushort)bytes.Length); writer.Write(bytes); }
        void Ref(int value) => writer.Write((ushort)value);
        void Value(byte type, int value = 0)
        {
            writer.Write(type);
            if (type is 1 or 2) Ref(value);
            else if (type is 3 or 4) writer.Write(value);
            else if (type == 5) writer.Write((byte)value);
        }
        void Parameter(int type) { Ref(3); Ref(type); }

        writer.Write(0xFA57C0DEu); writer.Write((byte)3); writer.Write((byte)12); writer.Write((ushort)4); writer.Write(0L);
        Text("test.psc"); Text(""); Text("");
        writer.Write((ushort)table.Length);
        foreach (string value in table) Text(value);
        writer.Write((byte)0); writer.Write((ushort)0); writer.Write((ushort)1);
        Ref(1);
        long sizePosition = output.Position;
        writer.Write(0u);
        Ref(2); Ref(0); writer.Write((byte)0); writer.Write(0u); Ref(0);
        writer.Write((ushort)0);
        writer.Write((ushort)2);
        Ref(3); Ref(onlyType is null ? 4 : 18); writer.Write(0u); Value(0); writer.Write((byte)0);
        Ref(3); Ref(5); writer.Write(0u); Value(0); writer.Write((byte)0);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        Ref(3); Ref(6); Ref(0); writer.Write(0u); writer.Write((byte)4); Ref(3);
        writer.Write((ushort)1);
        Ref(0); writer.Write((ushort)1);
        Ref(11); Ref(9); Ref(0); writer.Write(0u); writer.Write((byte)0);
        writer.Write((ushort)1); Parameter(7);
        writer.Write((ushort)2); Parameter(8); Parameter(26);
        writer.Write((ushort)11);
        writer.Write((byte)25); Value(1, 10); Value(1, 11); Value(1, 12); Value(3, 0);
        writer.Write((byte)36); Value(1, 12); Value(1, 3); Value(1, 13);
        writer.Write((byte)25); Value(1, 14); Value(1, 15); Value(1, 12); Value(3, 1); Value(2, 16);
        writer.Write((byte)25); Value(1, 14); Value(1, 19); Value(1, 12); Value(3, 1); Value(2, 20);
        writer.Write((byte)23); Value(1, 21); Value(1, 3); Value(1, 12); Value(3, 1); Value(2, 22);
        writer.Write((byte)23); Value(1, 23); Value(1, 12); Value(1, 12); Value(3, 1); Value(2, 11);
        writer.Write((byte)13); Value(1, 25); Value(2, 24);
        writer.Write((byte)25); Value(1, 14); Value(1, 15); Value(1, 12); Value(3, 1); Value(1, 25);
        writer.Write((byte)13); Value(1, 12); Value(2, 17);
        writer.Write((byte)14); Value(1, 12); Value(1, 3);
        writer.Write((byte)25); Value(1, 10); Value(1, 11); Value(1, 12); Value(3, 1); Value(2, 27);
        long end = output.Position;
        output.Position = sizePosition;
        writer.Write((uint)(end - sizePosition + sizeAdjustment));
        output.Position = end;
        return output.ToArray();
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
