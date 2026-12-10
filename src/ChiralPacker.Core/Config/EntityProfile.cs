using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChiralPacker.Core.Config;

public sealed record StateMachineProfile(
    string ComponentType,
    string StateClassPrefix,
    string PlayAnimVtableOffset,
    string CurrentAnimFieldOffset,
    int MaxAnimIndex = 256);

public sealed record EntityProfile(
    string Name,
    string? Description,
    List<string> Roots,
    List<StateMachineProfile>? StateMachineProfiles)
{
    private static readonly JsonSerializerOptions LoadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public static EntityProfile Load(string pathOrName)
    {
        var path = pathOrName;
        if (!File.Exists(path))
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, "profiles", $"{pathOrName}.json");
            if (File.Exists(candidate)) path = candidate;
        }
        if (!File.Exists(path))
            throw new FileNotFoundException($"Profile not found: {pathOrName}");

        return JsonSerializer.Deserialize<EntityProfile>(File.ReadAllText(path), LoadOpts)
               ?? throw new InvalidDataException($"Invalid profile JSON: {path}");
    }
}
