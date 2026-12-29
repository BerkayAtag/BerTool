using BerTool.Shared.Contracts;

namespace BerTool.Shared.Products;

/// <summary>
/// Bir makinenin güvenli olup olmadığına karar veren tek yer. Ajan tray
/// simgesini, sunucu konsoldaki durumu aynı kodla hesaplar.
/// </summary>
public static class SecurityEvaluator
{
    public const string ServiceRiskPrefix = "Servis sorunu:";
    public const string ServiceWarningPrefix = "Servis uyarısı:";

    /// <param name="products">Değerlendirilecek ürünler; pasif olanlar atlanır.</param>
    /// <param name="bitLockerPolicy">null ise BitLocker bu cihazda uygulanmaz.</param>
    public static SecurityVerdict Evaluate(
        IEnumerable<ProductDefinitionDto> products,
        IReadOnlyCollection<ServiceSnapshotDto> services,
        BitLockerPolicyDto? bitLockerPolicy,
        IReadOnlyCollection<BitLockerVolumeDto> volumes)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(volumes);

        var statuses = ProductHealthEvaluator.EvaluateAll(products, services);
        var riskReasons = new List<string>();
        var warnings = new List<string>();

        AddProductReason(statuses, CheckLevel.Risk, ServiceRiskPrefix, riskReasons);
        AddProductReason(statuses, CheckLevel.Warning, ServiceWarningPrefix, warnings);

        var volumeStatuses = bitLockerPolicy is { Enabled: true }
            ? BitLockerRules.Evaluate(volumes, bitLockerPolicy, riskReasons, warnings)
            : BitLockerRules.CreateIgnored(volumes);

        return new SecurityVerdict(statuses, volumeStatuses, riskReasons, warnings);
    }

    private static void AddProductReason(
        IEnumerable<ProductStatusDto> statuses,
        CheckLevel level,
        string prefix,
        List<string> target)
    {
        var names = statuses.Where(status => status.Level == level).Select(status => status.DisplayName).ToList();
        if (names.Count > 0)
        {
            target.Add($"{prefix} {string.Join(", ", names)}");
        }
    }
}

/// <summary>Risk nedeni yoksa cihaz sağlıklıdır; uyarılar durumu değiştirmez.</summary>
public sealed record SecurityVerdict(
    List<ProductStatusDto> ProductStatuses,
    List<BitLockerVolumeStatusDto> BitLockerVolumes,
    List<string> RiskReasons,
    List<string> Warnings)
{
    public bool IsHealthy => RiskReasons.Count == 0;
}
