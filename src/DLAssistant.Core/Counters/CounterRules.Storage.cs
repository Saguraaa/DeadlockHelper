using System.Text.Json;
using System.Text.Json.Serialization;

namespace DLAssistant.Core.Counters;

public sealed partial class CounterRules
{
    private sealed record Snapshot(int Version, CounterRule[] Overrides);
    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<RulePriority>(JsonNamingPolicy.SnakeCaseLower, false) }
    };

    public static CounterRules Load(string path)
    {
        try
        {
            var file = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(path), Settings);
            if (file is not { Version: 1, Overrides: not null })
                throw new InvalidDataException("反制规则版本不兼容，已保留原文件。");
            var rules = new CounterRules();
            foreach (var edit in file.Overrides) rules.Set(edit);
            if (rules.Overrides.Count != file.Overrides.Length)
                throw new InvalidDataException("反制规则存在重复配置，已保留原文件。");
            return rules;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (JsonException ex)
        {
            throw new InvalidDataException("反制规则格式无效，已保留原文件。", ex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new IOException("无法读取反制规则。", ex);
        }
    }

    public void Save(string path)
    {
        try
        {
            var sorted = Overrides.OrderBy(r => r.SelfId).ThenBy(r => r.EnemyId)
                .ThenBy(r => r.ItemId, StringComparer.Ordinal).ToArray();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(1, sorted), Settings);
            var destination = Path.GetFullPath(path);
            var directory = Path.GetDirectoryName(destination) ?? throw new IOException("反制规则路径无效。");
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, $".counter-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                // Never replace a damaged or newer-schema file after falling back
                // to built-ins. A new file also must not clobber a concurrent save.
                bool replace = File.Exists(destination);
                if (replace) _ = Load(destination);
                File.Move(temporary, destination, overwrite: replace);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new IOException("无法保存反制规则。", ex);
        }
    }
}
