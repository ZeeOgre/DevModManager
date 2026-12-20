using System.Text;

namespace DmmDep;

internal readonly record struct PexReference(string Name, bool MayBeStruct, bool IsDynamic = false, bool IsCandidate = false);
internal sealed record PexReadResult(IReadOnlyCollection<PexReference> References, IReadOnlyCollection<string> Warnings);

internal static class PexDependencies
{
    public static PexReadResult Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
        return new Parser(reader).Read();
    }

    private sealed class Parser(BinaryReader reader)
    {
        private readonly HashSet<PexReference> references = new();
        private readonly HashSet<string> warnings = new(StringComparer.OrdinalIgnoreCase);
        private string[] strings = Array.Empty<string>();

        private string Text()
        {
            int length = reader.ReadUInt16();
            byte[] data = reader.ReadBytes(length);
            if (data.Length != length)
                throw new EndOfStreamException();
            return new UTF8Encoding(false, true).GetString(data);
        }

        private string StringRef()
        {
            int index = reader.ReadUInt16();
            if (index >= strings.Length)
                throw new InvalidDataException($"Invalid PEX string index {index}.");
            return strings[index];
        }

        private void TypeRef()
        {
            string name = StringRef();
            if (name.EndsWith("[]", StringComparison.Ordinal))
                name = name[..^2];
            if (name.Length != 0 && !PrimitiveTypes.Contains(name))
                references.Add(new PexReference(name, true));
        }

        private static readonly HashSet<string> PrimitiveTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "none", "bool", "int", "float", "string", "var"
        };

        private (byte Type, string? Text, int Number) Value()
        {
            byte type = reader.ReadByte();
            return type switch
            {
                0 => (type, null, 0),
                1 or 2 => (type, StringRef(), 0),
                3 => (type, null, reader.ReadInt32()),
                4 => (type, null, reader.ReadInt32()),
                5 => (type, null, reader.ReadByte()),
                _ => throw new InvalidDataException($"Unknown PEX value type {type}.")
            };
        }

        public PexReadResult Read()
        {
            if (reader.ReadUInt32() != 0xFA57C0DE || reader.ReadByte() != 3 || reader.ReadByte() != 12 || reader.ReadUInt16() != 4)
                throw new InvalidDataException("Not a supported Starfield PEX (expected version 3.12, game ID 4).");
            reader.ReadInt64();
            Text(); Text(); Text();
            strings = new string[reader.ReadUInt16()];
            for (int i = 0; i < strings.Length; i++)
                strings[i] = Text();

            if (reader.ReadByte() != 0)
                DebugInfo();
            int flags = reader.ReadUInt16();
            for (int i = 0; i < flags; i++) { StringRef(); reader.ReadByte(); }
            int objects = reader.ReadUInt16();
            for (int i = 0; i < objects; i++) Object();
            if (reader.BaseStream.Position != reader.BaseStream.Length)
                throw new InvalidDataException("Unexpected trailing data in PEX file.");
            return new PexReadResult(references, warnings);
        }

        private void DebugInfo()
        {
            reader.ReadInt64();
            int functions = reader.ReadUInt16();
            for (int i = 0; i < functions; i++)
            {
                StringRef(); StringRef(); StringRef(); reader.ReadByte();
                int lines = reader.ReadUInt16();
                for (int j = 0; j < lines; j++) reader.ReadUInt16();
            }
            int groups = reader.ReadUInt16();
            for (int i = 0; i < groups; i++)
            {
                StringRef(); StringRef(); StringRef(); reader.ReadUInt32();
                int properties = reader.ReadUInt16();
                for (int j = 0; j < properties; j++) StringRef();
            }
            int orders = reader.ReadUInt16();
            for (int i = 0; i < orders; i++)
            {
                StringRef(); StringRef();
                int members = reader.ReadUInt16();
                for (int j = 0; j < members; j++) StringRef();
            }
        }

        private void Object()
        {
            StringRef();
            uint size = reader.ReadUInt32();
            // Starfield PEX writers either count the size field itself or only the body.
            long bodyStart = reader.BaseStream.Position;
            if (size < sizeof(uint) || bodyStart + size - sizeof(uint) > reader.BaseStream.Length)
                throw new InvalidDataException("Invalid PEX object size.");
            TypeRef(); StringRef(); reader.ReadByte(); reader.ReadUInt32(); StringRef();
            int structs = reader.ReadUInt16();
            for (int i = 0; i < structs; i++)
            {
                StringRef();
                int members = reader.ReadUInt16();
                for (int j = 0; j < members; j++)
                {
                    StringRef(); TypeRef(); reader.ReadUInt32(); Value(); reader.ReadByte(); StringRef();
                }
            }
            int variables = reader.ReadUInt16();
            for (int i = 0; i < variables; i++)
            {
                StringRef(); TypeRef(); reader.ReadUInt32(); Value(); reader.ReadByte();
            }
            int guards = reader.ReadUInt16();
            for (int i = 0; i < guards; i++) StringRef();
            int properties = reader.ReadUInt16();
            for (int i = 0; i < properties; i++) Property();
            int states = reader.ReadUInt16();
            for (int i = 0; i < states; i++)
            {
                StringRef();
                int functions = reader.ReadUInt16();
                for (int j = 0; j < functions; j++) Function(false);
            }
            long consumed = reader.BaseStream.Position - bodyStart;
            if (size != consumed && size != consumed + sizeof(uint))
                throw new InvalidDataException("PEX object size does not match its contents.");
        }

        private void Property()
        {
            StringRef(); TypeRef(); StringRef(); reader.ReadUInt32();
            byte flags = reader.ReadByte();
            if ((flags & 4) != 0) StringRef();
            else
            {
                if ((flags & 1) != 0) Function(true);
                if ((flags & 2) != 0) Function(true);
            }
        }

        private void Function(bool property)
        {
            string functionName = property ? "property accessor" : StringRef();
            TypeRef(); StringRef(); reader.ReadUInt32(); reader.ReadByte();
            int parameters = reader.ReadUInt16();
            for (int i = 0; i < parameters; i++) { StringRef(); TypeRef(); }
            int locals = reader.ReadUInt16();
            for (int i = 0; i < locals; i++) { StringRef(); TypeRef(); }
            var assignments = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var dynamicTargets = new List<(byte Type, string? Text, int Number, string Call)>();
            var candidates = new List<(byte Type, string? Text, int Number)>();
            int instructions = reader.ReadUInt16();
            for (int i = 0; i < instructions; i++) Instruction(assignments, dynamicTargets, candidates, functionName);
            foreach (var candidate in candidates)
            {
                if (candidate.Type == 2 && candidate.Text is string literal)
                    references.Add(new PexReference(literal, false, IsCandidate: true));
                else if (candidate.Type == 1 && candidate.Text is string identifier && assignments.TryGetValue(identifier, out var values))
                    foreach (string value in values) references.Add(new PexReference(value, false, IsCandidate: true));
            }
            foreach (var target in dynamicTargets)
            {
                if (target.Type == 2 && target.Text is string literal)
                    references.Add(new PexReference(literal, false, true));
                else if (target.Type == 1 && target.Text is string identifier && assignments.TryGetValue(identifier, out var values))
                {
                    foreach (string value in values) references.Add(new PexReference(value, false, true));
                    warnings.Add($"{functionName}: {target.Call} uses variable '{identifier}'; additional runtime values may be missed.");
                }
                else
                    warnings.Add($"{functionName}: {target.Call} uses a script name that cannot be determined from the PEX.");
            }
        }

        private void Instruction(Dictionary<string, HashSet<string>> assignments,
            List<(byte Type, string? Text, int Number, string Call)> dynamicTargets,
            List<(byte Type, string? Text, int Number)> candidates, string functionName)
        {
            byte opcode = reader.ReadByte();
            int count = opcode switch
            {
                0 => 0,
                >= 1 and <= 9 => 3,
                >= 10 and <= 14 => 2,
                >= 15 and <= 19 => 3,
                20 => 1,
                21 or 22 => 2,
                23 or 25 => 3,
                24 => 2,
                26 => 1,
                >= 27 and <= 29 => 3,
                30 or 31 => 2,
                32 or 33 => 3,
                34 or 35 => 4,
                36 => 3,
                37 => 1,
                38 or 39 => 3,
                40 or 41 => 5,
                42 or 43 => 3,
                44 => 1,
                45 => 3,
                46 => 1,
                47 => 6,
                48 or 49 => 0,
                50 => 1,
                _ => throw new InvalidDataException($"Unknown Starfield PEX opcode {opcode}.")
            };
            var args = new (byte Type, string? Text, int Number)[count];
            for (int i = 0; i < count; i++) args[i] = Value();
            if (opcode == 25 && args[0].Type == 1 && args[0].Text is string target)
                references.Add(new PexReference(target, false));
            if (opcode == 36 && args[2].Type == 1 && args[2].Text is string isType)
                references.Add(new PexReference(isType, true));
            if (opcode == 13 && args[0].Type == 1 && args[0].Text is string destination &&
                args[1].Type == 2 && args[1].Text is string assigned)
            {
                if (!assignments.TryGetValue(destination, out var values))
                    assignments[destination] = values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                values.Add(assigned);
            }

            if (opcode is 23 or 24 or 25 or 48 or 49 or 50)
            {
                var length = Value();
                if (length.Type != 3 || length.Number < 0 || length.Number > reader.BaseStream.Length - reader.BaseStream.Position)
                    throw new InvalidDataException("Invalid PEX variadic argument count.");
                bool globalCall = opcode == 25 && args[0].Text?.Equals("utility", StringComparison.OrdinalIgnoreCase) == true &&
                    (args[1].Text?.Equals("CallGlobalFunction", StringComparison.OrdinalIgnoreCase) == true ||
                     args[1].Text?.Equals("CallGlobalFunctionNoWait", StringComparison.OrdinalIgnoreCase) == true);
                bool castAs = opcode == 23 && args[0].Text?.Equals("CastAs", StringComparison.OrdinalIgnoreCase) == true;
                bool callFunction = opcode == 23 && (args[0].Text?.Equals("CallFunction", StringComparison.OrdinalIgnoreCase) == true ||
                    args[0].Text?.Equals("CallFunctionNoWait", StringComparison.OrdinalIgnoreCase) == true);
                if (callFunction && !string.Equals(args[1].Text, "self", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"{functionName}: {args[0].Text} uses an object receiver; its runtime script type may not be statically known.");
                for (int i = 0; i < length.Number; i++)
                {
                    var argument = Value();
                    if (i == 0 && (globalCall || castAs))
                        dynamicTargets.Add((argument.Type, argument.Text, argument.Number, castAs ? "CastAs" : args[1].Text!));
                    else if (!globalCall && !castAs && !callFunction && opcode is 23 or 24 or 25)
                        candidates.Add(argument);
                }
                if ((globalCall || castAs) && length.Number == 0)
                    warnings.Add($"{functionName}: {(castAs ? "CastAs" : args[1].Text)} has no script-name argument.");
            }
        }
    }
}
