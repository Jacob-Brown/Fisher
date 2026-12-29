namespace Fable.Roblox;

/// <summary>The engine's class tree and enums, read from the embedded API dump.</summary>
public static class ApiData
{
    public sealed record Property(string Name, char Category, string Type, string? Default);
    public sealed class Class
    {
        public required string Name { get; init; }
        public Class? Super { get; internal set; }
        public bool IsService { get; init; }
        public bool IsCreatable { get; init; }
        public Dictionary<string, Property> Properties { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Functions { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Events { get; } = new(StringComparer.Ordinal);
        public bool Is(string name) { for (var at = this; at is not null; at = at.Super) if (at.Name == name) return true; return false; }
        public Property? Find(string name) { for (var at = this; at is not null; at = at.Super) if (at.Properties.TryGetValue(name, out var p)) return p; return null; }
        public bool HasFunction(string name) { for (var at = this; at is not null; at = at.Super) if (at.Functions.Contains(name)) return true; return false; }
        public bool HasEvent(string name) { for (var at = this; at is not null; at = at.Super) if (at.Events.Contains(name)) return true; return false; }
    }

    public static Dictionary<string, Class> Classes { get; } = new(StringComparer.Ordinal);
    public static Dictionary<string, (string Name, int Value)[]> Enums { get; } = new(StringComparer.Ordinal);

    static ApiData()
    {
        using var reader = new StreamReader(typeof(ApiData).Assembly.GetManifestResourceStream("api.txt")!);
        var supers = new Dictionary<string, string>();
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('|');
            if (parts[0] == "E") { Enums[parts[1]] = parts.Skip(2).Where(p => p.Length > 0).Select(p => p.Split('=')).Select(p => (p[0], int.Parse(p[1]))).ToArray(); continue; }
            var entry = new Class { Name = parts[1], IsService = parts[3].Contains('S'), IsCreatable = !parts[3].Contains('N') };
            supers[entry.Name] = parts[2];
            foreach (var member in parts.Skip(4).Where(p => p.Length > 0))
            {
                if (member[0] == 'e') { entry.Events.Add(member[1..]); continue; }
                if (member[0] != 'p') { entry.Functions.Add(member[1..]); continue; }
                var equals = member.IndexOf('='); var type = member[(equals + 1)..]; var tilde = type.IndexOf('~');
                entry.Properties[member[1..equals]] = new(member[1..equals], type[0], tilde < 0 ? type[2..] : type[2..tilde], tilde < 0 ? null : type[(tilde + 1)..]);
            }
            Classes[entry.Name] = entry;
        }
        foreach (var (name, super) in supers) if (super.Length > 0) Classes[name].Super = Classes.GetValueOrDefault(super);
    }
}
