using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pipette.Keyto.Models;

/// <summary>백업 파일의 레지스터 하나. 값은 채널 번호(1부터) → 값이고, 스프레더 노드 · 시스템 레지스터는 키 "0" 하나다.</summary>
public sealed class KeytoSp13RegisterBackupEntry
{
    public KeytoSp13RegisterTarget Target { get; set; }

    /// <summary>오브젝트 딕셔너리 인덱스(16진수 글자). 시스템 레지스터는 "0".</summary>
    public string Index { get; set; } = "0";

    public int Sub { get; set; }

    /// <summary>사람이 파일을 읽을 때 보는 이름. 불러올 때는 쓰지 않는다.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>읽지 못한 채널은 null.</summary>
    public Dictionary<string, long?> Values { get; set; } = new();

    public int IndexValue =>
        int.TryParse(Index, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int value) ? value : 0;
}

/// <summary>
/// SP13 헤드의 레지스터 값을 PC 에 둔 파일. <see cref="KeytoSp13RegisterCatalog"/> 의 읽을 수 있는 레지스터 전부를 담는다.
/// 파일을 읽는 것만으로는 기기가 바뀌지 않는다. 기기에 쓰는 것은 제어 화면의 [기기 적용] 이 따로 한다.
/// </summary>
public sealed class KeytoSp13RegisterBackup
{
    /// <summary>스프레더 노드 · 시스템 레지스터 값의 키.</summary>
    public const string SingleKey = "0";

    public DateTime SavedAt { get; set; }

    public string Port { get; set; } = string.Empty;

    public int ChannelCount { get; set; }

    public List<KeytoSp13RegisterBackupEntry> Registers { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public KeytoSp13RegisterBackupEntry? Find(KeytoSp13RegisterDefinition definition) =>
        Registers.FirstOrDefault(e => e.Target == definition.Target && e.Sub == definition.SubIndex &&
                                      (definition.Target == KeytoSp13RegisterTarget.System || e.IndexValue == definition.Index));

    public void Save(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    /// <exception cref="InvalidDataException">파일이 레지스터 백업 형식이 아니다.</exception>
    public static KeytoSp13RegisterBackup Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<KeytoSp13RegisterBackup>(File.ReadAllText(path), JsonOptions)
                   ?? throw new InvalidDataException("파일이 비어 있습니다.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"레지스터 백업 파일을 읽을 수 없습니다: {ex.Message}", ex);
        }
    }
}
