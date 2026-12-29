using BerTool.Shared.Contracts;

namespace BerTool.Shared.Products;

/// <summary>
/// BitLocker sağlık kuralları. Hangi durumun riskli sayılacağı
/// <see cref="BitLockerPolicyDto"/> ile yönetilir. Ajan ve sunucu aynı kuralları
/// ve aynı risk metinlerini kullanır; böylece sunucuda yeniden hesaplanan sonuç
/// ajanın gösterdiğiyle tutarlı kalır.
/// </summary>
public static class BitLockerRules
{
    public const string RequiredMethod = "XTS-AES-256";
    public const string FullyEncrypted = "FullyEncrypted";
    public const string HardwareMethod = "Donanım Şifreleme";

    // Bütün metinler "BitLocker" içerir; eski sunucular ajanın gönderdiği
    // BitLocker nedenlerini bu kelimeden tanıyıp kendi sonuçlarıyla değiştirir.
    public const string UnreadableReason = "BitLocker bilgisi okunamadı.";
    public const string UnencryptedReasonPrefix = "BitLocker ile şifrelenmemiş disk:";
    public const string WeakMethodReasonPrefix = "BitLocker şifreleme yöntemi kabul edilmiyor:";
    public const string ProtectionOffReasonPrefix = "BitLocker koruması askıya alınmış veya kapalı:";
    public const string ConversionReasonPrefix = "BitLocker şifrelemesi tamamlanmamış:";

    /// <summary>Konsolda seçilebilen yöntemler, güçlüden zayıfa.</summary>
    public static readonly IReadOnlyList<string> KnownMethods = new[]
    {
        RequiredMethod,
        "XTS-AES-128",
        "AES-CBC-256",
        "AES-CBC-128",
        HardwareMethod
    };

    private const string DiffuserSuffix = " (Diffuser)";
    private static readonly BitLockerPolicyDto DefaultPolicy = new();

    /// <summary>
    /// WMI, manage-bde ve önbellekten gelen yöntem adlarını tek yazıma getirir.
    /// manage-bde "XTS-AES 256" yazar; tire kaldırılmadan aranırsa bu değer
    /// "AES 256" sanılıp disk daha zayıf bir yöntemle şifreli görünürdü.
    /// </summary>
    public static string NormalizeMethod(string? method)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            return "N/A";
        }

        var trimmed = method.Trim();
        var normalized = trimmed
            .ToUpperInvariant()
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);

        if (normalized.Contains("XTSAES256", StringComparison.Ordinal))
        {
            return RequiredMethod;
        }

        if (normalized.Contains("XTSAES128", StringComparison.Ordinal))
        {
            return "XTS-AES-128";
        }

        if (normalized is "NONE" or "N/A" || normalized.Contains("YOK", StringComparison.Ordinal))
        {
            return "N/A";
        }

        // Değişmez kültürde "ı" büyük harfe çevrilmez.
        if (normalized.Contains("HARDWARE", StringComparison.Ordinal) ||
            normalized.Contains("DONAN", StringComparison.Ordinal))
        {
            return HardwareMethod;
        }

        var suffix = normalized.Contains("DIFFUSER", StringComparison.Ordinal) ? DiffuserSuffix : string.Empty;
        if (normalized.Contains("AESCBC256", StringComparison.Ordinal) ||
            normalized.Contains("AES256", StringComparison.Ordinal))
        {
            return "AES-CBC-256" + suffix;
        }

        if (normalized.Contains("AESCBC128", StringComparison.Ordinal) ||
            normalized.Contains("AES128", StringComparison.Ordinal))
        {
            return "AES-CBC-128" + suffix;
        }

        return normalized.Contains("UNKNOWN", StringComparison.Ordinal) ? "Unknown" : trimmed;
    }

    public static bool IsUnknownMethod(string? encryptionMethod)
    {
        return string.IsNullOrWhiteSpace(encryptionMethod) ||
            string.Equals(encryptionMethod.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnencrypted(string? encryptionMethod)
    {
        var method = encryptionMethod?.Trim();
        return string.Equals(method, "N/A", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(method, "None", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAcceptedMethod(string? encryptionMethod, BitLockerPolicyDto policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var method = (encryptionMethod ?? string.Empty).Trim();
        if (method.EndsWith(DiffuserSuffix, StringComparison.OrdinalIgnoreCase))
        {
            method = method[..^DiffuserSuffix.Length];
        }

        return method.Length > 0 &&
            (policy.AcceptedMethods ?? new List<string>())
                .Any(accepted => string.Equals(accepted?.Trim(), method, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Dönüştürme durumu bilinmiyorsa (eski ajan, okunamadı) ceza verilmez;
    /// yalnızca açıkça tamamlanmamış olduğu bildirilen birim sorunludur.
    /// </summary>
    public static bool IsConversionComplete(string? conversionStatus)
    {
        return string.IsNullOrWhiteSpace(conversionStatus) ||
            string.Equals(conversionStatus.Trim(), FullyEncrypted, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(conversionStatus.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Politika bu bilgisayar modelini BitLocker kontrolünden muaf tutuyor mu.</summary>
    public static bool IsExemptModel(string? computerModel, BitLockerPolicyDto policy, out string matchedModel)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var model = computerModel ?? string.Empty;
        matchedModel = (policy.ExemptModels ?? new List<string>())
            .FirstOrDefault(item => !string.IsNullOrWhiteSpace(item) &&
                model.Contains(item.Trim(), StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        return matchedModel.Length > 0;
    }

    public static bool IsSystemDrive(BitLockerVolumeDto volume)
    {
        ArgumentNullException.ThrowIfNull(volume);

        // Eski ajanlar sistem sürücüsünü bildirmez; Windows pratikte C: üzerindedir.
        return volume.IsSystemDrive ??
            (volume.DriveLetter ?? string.Empty).Trim().StartsWith("C", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Varsayılan politikaya göre birim sağlıklı mı: yöntem XTS-AES-256, koruma
    /// açık (veya bilinmiyor) ve şifreleme tamamlanmış (veya bilinmiyor).
    /// </summary>
    public static bool IsHealthy(string? encryptionMethod, bool? protectionOn, string? conversionStatus)
    {
        return IsAcceptedMethod(encryptionMethod, DefaultPolicy) &&
            protectionOn != false &&
            IsConversionComplete(conversionStatus);
    }

    /// <summary>
    /// Birimleri politikaya göre değerlendirir. Risk ve uyarı metinleri ilgili
    /// listelere eklenir; dönüş değeri her birimin kendi sonucudur.
    /// </summary>
    public static List<BitLockerVolumeStatusDto> Evaluate(
        IReadOnlyCollection<BitLockerVolumeDto> volumes,
        BitLockerPolicyDto policy,
        List<string> riskReasons,
        List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(riskReasons);
        ArgumentNullException.ThrowIfNull(warnings);

        var results = new List<BitLockerVolumeStatusDto>(volumes.Count);
        var unreadable = false;
        var unencrypted = new List<string>();
        var weak = new List<string>();
        var suspended = new List<string>();
        var incomplete = new List<string>();
        var evaluatedCount = 0;

        foreach (var volume in volumes)
        {
            var result = CreateStatus(volume);
            results.Add(result);

            if (policy.SystemDriveOnly && !IsSystemDrive(volume))
            {
                result.Level = CheckLevel.Ignored;
                continue;
            }

            evaluatedCount++;

            if (IsUnknownMethod(volume.EncryptionMethod))
            {
                unreadable = true;
                result.Level = ToLevel(policy.UnreadableSeverity);
                continue;
            }

            if (IsUnencrypted(volume.EncryptionMethod))
            {
                unencrypted.Add(volume.DriveLetter);
                result.Level = ToLevel(policy.UnencryptedSeverity);
                continue;
            }

            var level = CheckLevel.Ok;
            if (!IsAcceptedMethod(volume.EncryptionMethod, policy))
            {
                weak.Add($"{volume.DriveLetter} ({volume.EncryptionMethod})");
                level = Worst(level, ToLevel(policy.WeakMethodSeverity));
            }

            if (volume.ProtectionOn == false)
            {
                suspended.Add(volume.DriveLetter);
                level = Worst(level, ToLevel(policy.SuspendedSeverity));
            }

            if (!IsConversionComplete(volume.ConversionStatus))
            {
                incomplete.Add($"{volume.DriveLetter} ({DescribeConversion(volume.ConversionStatus)})");
                level = Worst(level, ToLevel(policy.IncompleteSeverity));
            }

            result.Level = level;
        }

        // Hiç birim yoksa (veya kapsamdaki sistem sürücüsü raporlanmadıysa)
        // şifreleme doğrulanamamış demektir.
        if (evaluatedCount == 0)
        {
            unreadable = true;
        }

        Add(policy.UnencryptedSeverity, unencrypted, UnencryptedReasonPrefix, string.Empty);
        Add(
            policy.WeakMethodSeverity,
            weak,
            WeakMethodReasonPrefix,
            $" · kabul edilen: {string.Join(", ", policy.AcceptedMethods ?? new List<string>())}");
        if (unreadable)
        {
            AddReason(policy.UnreadableSeverity, UnreadableReason);
        }

        Add(policy.SuspendedSeverity, suspended, ProtectionOffReasonPrefix, string.Empty);
        Add(policy.IncompleteSeverity, incomplete, ConversionReasonPrefix, string.Empty);
        return results;

        void Add(CheckSeverity severity, List<string> drives, string prefix, string suffix)
        {
            if (drives.Count > 0)
            {
                AddReason(severity, $"{prefix} {string.Join(", ", drives)}{suffix}");
            }
        }

        void AddReason(CheckSeverity severity, string text)
        {
            if (severity == CheckSeverity.Risk)
            {
                riskReasons.Add(text);
            }
            else if (severity == CheckSeverity.Warning)
            {
                warnings.Add(text);
            }
        }
    }

    /// <summary>Değerlendirilmeyen (kapalı veya muaf) cihazda birimler yalnızca bilgi olarak listelenir.</summary>
    public static List<BitLockerVolumeStatusDto> CreateIgnored(IReadOnlyCollection<BitLockerVolumeDto> volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        return volumes
            .Select(volume =>
            {
                var status = CreateStatus(volume);
                status.Level = CheckLevel.Ignored;
                return status;
            })
            .ToList();
    }

    private static BitLockerVolumeStatusDto CreateStatus(BitLockerVolumeDto volume)
    {
        return new BitLockerVolumeStatusDto
        {
            DriveLetter = volume.DriveLetter,
            EncryptionMethod = volume.EncryptionMethod,
            ProtectionOn = volume.ProtectionOn,
            ConversionStatus = volume.ConversionStatus
        };
    }

    /// <summary>Sorunlu bir kontrolün, yönetici ayarına göre sonucu.</summary>
    public static CheckLevel ToLevel(CheckSeverity severity)
    {
        return severity switch
        {
            CheckSeverity.Warning => CheckLevel.Warning,
            CheckSeverity.Ignore => CheckLevel.Ignored,
            _ => CheckLevel.Risk
        };
    }

    private static CheckLevel Worst(CheckLevel left, CheckLevel right)
    {
        return Rank(left) >= Rank(right) ? left : right;

        // Yok sayılan sorun, sorunsuzdan ayırt edilsin ama uyarının altında kalsın.
        static int Rank(CheckLevel level) => level switch
        {
            CheckLevel.Risk => 3,
            CheckLevel.Warning => 2,
            CheckLevel.Ignored => 1,
            _ => 0
        };
    }

    /// <summary>Win32_EncryptableVolume ConversionStatus kodunu ada çevirir.</summary>
    public static string MapConversionStatus(uint code)
    {
        return code switch
        {
            0 => "FullyDecrypted",
            1 => FullyEncrypted,
            2 => "EncryptionInProgress",
            3 => "DecryptionInProgress",
            4 => "EncryptionPaused",
            5 => "DecryptionPaused",
            _ => "Unknown"
        };
    }

    public static string DescribeConversion(string? conversionStatus)
    {
        return (conversionStatus ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "FULLYENCRYPTED" => "tamamen şifreli",
            "FULLYDECRYPTED" => "şifresiz",
            "ENCRYPTIONINPROGRESS" => "şifreleniyor",
            "DECRYPTIONINPROGRESS" => "şifre çözülüyor",
            "ENCRYPTIONPAUSED" => "şifreleme duraklatıldı",
            "DECRYPTIONPAUSED" => "şifre çözme duraklatıldı",
            _ => "bilinmiyor"
        };
    }

    /// <summary>Ajanın kendi ürettiği BitLocker risk metni mi (sunucu yeniden hesaplar).</summary>
    public static bool IsBitLockerReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        return reason.Contains("BitLocker", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains(RequiredMethod, StringComparison.OrdinalIgnoreCase);
    }
}
