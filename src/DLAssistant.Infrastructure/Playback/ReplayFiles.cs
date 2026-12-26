using System.Text.Json;
using System.Text.Json.Serialization;
using DLAssistant.Core.Alerts;
using DLAssistant.Core.Sessions;

namespace DLAssistant.Infrastructure.Playback;

public sealed record Profile(string Model, Dictionary<Sensitivity, Thresholds> Levels);
public sealed record ReplayFiles(Recording Recording, Profile Profile, string PreviewDirectory)
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    private static T Read<T>(string file) where T : class
    {
        using var input = File.OpenRead(file);
        if (input.Length > 64 * 1024 * 1024) throw new InvalidDataException("文件过大。");
        return JsonSerializer.Deserialize<T>(input, Json) ?? throw new InvalidDataException("文件为空。");
    }

    public static ReplayFiles Open(string file, string profilesDirectory)
    {
        var recording = Read<Recording>(file);
        return Pair(file, recording, ProfileFor(recording.Model, profilesDirectory));
    }

    public static Profile ProfileFor(string model, string profilesDirectory)
    {
        var name = RiskModels.Variant(model) + ".preview.json";
        var profile = LoadProfile(Path.Combine(profilesDirectory, name));
        if (profile.Model != model) throw new InvalidDataException("预警配置与模型版本不匹配。");
        return profile;
    }

    public static ReplayFiles Load(string file, string profilePath) =>
        Pair(file, Read<Recording>(file), LoadProfile(profilePath));

    private static ReplayFiles Pair(string file, Recording recording, Profile profile)
    {
        recording.Validate();
        if (recording.Model != profile.Model)
            throw new InvalidDataException("预警配置与模型版本不匹配。");
        return new(recording, profile, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, "preview"));
    }

    public static Profile LoadProfile(string profilePath)
    {
        var profile = Read<Profile>(profilePath);
        if (profile.Model is not (RiskModels.A1 or RiskModels.A2) || profile.Levels == null)
            throw new InvalidDataException("缺少预警档位或模型编号。");
        foreach (var level in Enum.GetValues<Sensitivity>())
        {
            if (!profile.Levels.TryGetValue(level, out var band) || band == null)
                throw new InvalidDataException("缺少灵敏度配置。");
            band.Validate();
            if ((profile.Model == RiskModels.A2) != (band.Critical == null))
                throw new InvalidDataException("预警规则与模型版本不匹配。");
        }
        return profile;
    }
}
