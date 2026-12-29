using BerTool.Shared.Contracts;
using System.Text.Json.Serialization;

namespace BerTool.TrayAgent.Models;

internal sealed record BitLockerVolumeInfo
{
    public string DriveLetter { get; init; } = "N/A";
    public string EncryptionMethod { get; init; } = "Unknown";

    /// <summary>true: koruma açık, false: askıya alınmış/kapalı, null: okunamadı.</summary>
    public bool? ProtectionOn { get; init; }

    /// <summary>FullyEncrypted, EncryptionInProgress, ... Boş: okunamadı.</summary>
    public string ConversionStatus { get; init; } = string.Empty;

    /// <summary>Windows'un kurulu olduğu sürücü mü.</summary>
    [JsonIgnore]
    public bool IsSystemDrive { get; init; }

    /// <summary>Politikaya göre sonuç; ölçüm sonrası hesaplanır, önbelleğe yazılmaz.</summary>
    [JsonIgnore]
    public CheckLevel Level { get; init; } = CheckLevel.Risk;

    [JsonIgnore]
    public bool IsHealthy => Level is CheckLevel.Ok or CheckLevel.Ignored;

    [JsonIgnore]
    public string StatusIcon => CheckLevelStyle.GetIcon(Level);
}
