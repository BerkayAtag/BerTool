namespace BerTool.Shared.Contracts;

/// <summary>Bir kontrol sorun bulduğunda cihazın nasıl sayılacağı (yönetici ayarı).</summary>
public enum CheckSeverity
{
    /// <summary>Cihaz riskli sayılır.</summary>
    Risk = 0,

    /// <summary>Cihaz sağlıklı kalır; sorun konsolda uyarı olarak görünür.</summary>
    Warning = 1,

    /// <summary>Sorun dikkate alınmaz.</summary>
    Ignore = 2
}

/// <summary>Bir ürünün servislerinin hangi durumda olması beklendiği.</summary>
public enum ServiceExpectation
{
    /// <summary>Servis bulunmalı ve çalışmalıdır (varsayılan).</summary>
    Running = 0,

    /// <summary>Servisin kurulu olması yeterlidir; durmuş olabilir.</summary>
    Installed = 1,

    /// <summary>Servis kurulu olabilir ama çalışmamalıdır.</summary>
    NotRunning = 2,

    /// <summary>Servis makinede hiç bulunmamalıdır (yasaklı yazılım).</summary>
    NotInstalled = 3
}

/// <summary>Bir kontrolün politikaya göre hesaplanmış sonucu.</summary>
public enum CheckLevel
{
    Ok = 0,
    Warning = 1,
    Risk = 2,

    /// <summary>Kapsam dışı, muaf veya politikada yok sayılıyor.</summary>
    Ignored = 3
}

/// <summary>
/// BitLocker kontrolünün hangi durumları sorun saydığı. Varsayılan değerler
/// 1.6.0 ve öncesindeki sabit kurallarla aynı sonucu verir.
/// </summary>
public sealed class BitLockerPolicyDto
{
    /// <summary>false ise BitLocker hiç değerlendirilmez.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Kabul edilen şifreleme yöntemleri; bkz. BitLockerRules.KnownMethods.</summary>
    public List<string> AcceptedMethods { get; set; } = new() { "XTS-AES-256" };

    /// <summary>true ise yalnızca Windows'un kurulu olduğu sürücü değerlendirilir.</summary>
    public bool SystemDriveOnly { get; set; }

    /// <summary>Disk hiç şifrelenmemiş.</summary>
    public CheckSeverity UnencryptedSeverity { get; set; } = CheckSeverity.Risk;

    /// <summary>Disk şifreli ama yöntem kabul edilenler arasında değil.</summary>
    public CheckSeverity WeakMethodSeverity { get; set; } = CheckSeverity.Risk;

    /// <summary>Koruma askıya alınmış veya kapalı.</summary>
    public CheckSeverity SuspendedSeverity { get; set; } = CheckSeverity.Risk;

    /// <summary>Şifreleme tamamlanmamış, duraklatılmış veya şifre çözülüyor.</summary>
    public CheckSeverity IncompleteSeverity { get; set; } = CheckSeverity.Risk;

    /// <summary>BitLocker bilgisi okunamadı.</summary>
    public CheckSeverity UnreadableSeverity { get; set; } = CheckSeverity.Risk;

    /// <summary>
    /// Bilgisayar modeli bu metinlerden birini içeriyorsa BitLocker uygulanmaz.
    /// Varsayılan, eskiden kodda sabit olan VMware muafiyetidir.
    /// </summary>
    public List<string> ExemptModels { get; set; } = new() { "VMware" };

    public BitLockerPolicyDto Clone()
    {
        return new BitLockerPolicyDto
        {
            Enabled = Enabled,
            AcceptedMethods = (AcceptedMethods ?? new List<string>()).ToList(),
            SystemDriveOnly = SystemDriveOnly,
            UnencryptedSeverity = UnencryptedSeverity,
            WeakMethodSeverity = WeakMethodSeverity,
            SuspendedSeverity = SuspendedSeverity,
            IncompleteSeverity = IncompleteSeverity,
            UnreadableSeverity = UnreadableSeverity,
            ExemptModels = (ExemptModels ?? new List<string>()).ToList()
        };
    }
}

/// <summary>Bir istisnanın hangi makinelere uygulandığı.</summary>
public enum PolicyExceptionScope
{
    /// <summary>Tek makine (makine kimliği).</summary>
    Machine = 0,

    /// <summary>Makine adı deseni (ör. LAB-*).</summary>
    MachineName = 1,

    /// <summary>Domain veya çalışma grubu deseni.</summary>
    Domain = 2,

    /// <summary>Bilgisayar modeli deseni.</summary>
    Model = 3
}

/// <summary>
/// Belirli makinelerde bir veya birkaç kontrolü yok sayan ya da uyarıya
/// düşüren kural. Yalnızca sunucuda saklanır; ajana istisna listesi değil, o
/// makine için hesaplanmış sonuç gönderilir.
/// </summary>
public class PolicyExceptionDto
{
    public const string AllTargets = "*";
    public const string BitLockerTarget = "bitlocker";
    public const string ProductTargetPrefix = "product:";

    public string Id { get; set; } = string.Empty;
    public PolicyExceptionScope Scope { get; set; } = PolicyExceptionScope.MachineName;

    /// <summary>Makine kimliği veya * ve ? içerebilen desen.</summary>
    public string Pattern { get; set; } = string.Empty;

    /// <summary>Scope = Machine ise istisna oluşturulurkenki makine adı (yalnızca gösterim).</summary>
    public string MachineName { get; set; } = string.Empty;

    /// <summary>"*" (tüm kontroller), "bitlocker" veya "product:&lt;ürün kimliği&gt;".</summary>
    public List<string> Targets { get; set; } = new();

    /// <summary>Ignore: kontrol uygulanmaz. Warning: riskli yerine uyarı sayılır.</summary>
    public CheckSeverity Effect { get; set; } = CheckSeverity.Ignore;

    public string Reason { get; set; } = string.Empty;

    /// <summary>Bu andan sonra istisna uygulanmaz. null: süresiz.</summary>
    public DateTimeOffset? ExpiresUtc { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    /// <summary>İstisnayı en son kaydeden yönetici.</summary>
    public string UpdatedBy { get; set; } = string.Empty;
}

/// <summary>Konsolda gösterilen istisna: kayıt + güncel etkisi.</summary>
public sealed class PolicyExceptionViewDto : PolicyExceptionDto
{
    public bool Expired { get; set; }

    /// <summary>İstisnanın eşleştiği kayıtlı makine sayısı.</summary>
    public int MatchingMachineCount { get; set; }
}

public sealed class SecurityPolicyDto
{
    public BitLockerPolicyDto BitLocker { get; set; } = new();

    /// <summary>Seçilebilen BitLocker yöntemleri.</summary>
    public List<string> KnownBitLockerMethods { get; set; } = new();
    public List<PolicyExceptionViewDto> Exceptions { get; set; } = new();
    public int ConfigVersion { get; set; }
}

public sealed class PolicyExceptionUpsertRequest
{
    public PolicyExceptionScope Scope { get; set; } = PolicyExceptionScope.MachineName;
    public string Pattern { get; set; } = string.Empty;
    public List<string> Targets { get; set; } = new();
    public CheckSeverity Effect { get; set; } = CheckSeverity.Ignore;
    public string Reason { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresUtc { get; set; }
}

/// <summary>
/// Kaydedilmemiş bir değişikliğin etkisini hesaplatır. Yalnızca verilen
/// alanlar taslak olarak uygulanır, diğerleri kayıtlı haliyle kalır.
/// </summary>
public sealed class PolicyPreviewRequest
{
    public BitLockerPolicyDto? BitLocker { get; set; }

    /// <summary>Düzenlenen ürün; yeni ürün için boş.</summary>
    public string? ProductId { get; set; }
    public ProductUpsertRequest? Product { get; set; }

    /// <summary>Düzenlenen istisna; yeni istisna için boş.</summary>
    public string? ExceptionId { get; set; }
    public PolicyExceptionUpsertRequest? Exception { get; set; }
}

/// <summary>Makinelerin son raporlarına göre değişiklik öncesi ve sonrası.</summary>
public sealed class PolicyPreviewDto
{
    public int Total { get; set; }
    public int CurrentRisky { get; set; }
    public int NewRisky { get; set; }
    public int CurrentWarning { get; set; }
    public int NewWarning { get; set; }
    public int BecomesRiskyCount { get; set; }
    public int BecomesHealthyCount { get; set; }

    /// <summary>Risk nedeni veya uyarısı değişen makine sayısı.</summary>
    public int AffectedCount { get; set; }

    /// <summary>En fazla 20 makine adı.</summary>
    public List<string> BecomesRisky { get; set; } = new();
    public List<string> BecomesHealthy { get; set; } = new();
}
