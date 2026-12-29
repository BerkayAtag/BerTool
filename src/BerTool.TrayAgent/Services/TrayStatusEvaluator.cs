using BerTool.Shared.Contracts;
using BerTool.Shared.Products;
using BerTool.TrayAgent.Logging;
using BerTool.TrayAgent.Models;
using BerTool.TrayAgent.Reporting;

namespace BerTool.TrayAgent.Services;

internal sealed class TrayStatusEvaluator
{
    private readonly ServiceHealthChecker _serviceHealthChecker;
    private readonly BitLockerChecker _bitLockerChecker;
    private readonly SystemInfoProvider _systemInfoProvider;
    private readonly NetworkQualityChecker _networkQualityChecker;
    private readonly AgentConfigurationProvider _configurationProvider;

    public TrayStatusEvaluator(
        ServiceHealthChecker serviceHealthChecker,
        BitLockerChecker bitLockerChecker,
        SystemInfoProvider systemInfoProvider,
        NetworkQualityChecker networkQualityChecker,
        AgentConfigurationProvider configurationProvider)
    {
        _serviceHealthChecker = serviceHealthChecker;
        _bitLockerChecker = bitLockerChecker;
        _systemInfoProvider = systemInfoProvider;
        _networkQualityChecker = networkQualityChecker;
        _configurationProvider = configurationProvider;
    }

    public HealthStatus Evaluate()
    {
        try
        {
            var configuration = _configurationProvider.Current;
            var policy = configuration.BitLocker ?? new BitLockerPolicyDto();

            var services = _serviceHealthChecker.TryGetServices();
            if (services is null)
            {
                // Ölçüm yapılamadan "servisler kurulu değil" denmez. Sorun
                // sürerse makine konsolda çevrimdışı görünür.
                return HealthStatus.CreateFallback("Windows servis listesi okunamadı.");
            }

            var systemInfo = _systemInfoProvider.GetSystemInfo();
            var networkQuality = _networkQualityChecker.GetNetworkQuality();
            var isBitLockerApplicable = policy.Enabled &&
                !BitLockerRules.IsExemptModel(systemInfo.ComputerModel, policy, out _);
            var volumes = GetVolumes(isBitLockerApplicable);

            // Sunucuyla aynı kod: hangi durumun riskli olduğuna konsoldaki
            // güvenlik politikası karar verir.
            var verdict = SecurityEvaluator.Evaluate(
                configuration.Products,
                services,
                isBitLockerApplicable ? policy : null,
                volumes.Select(volume => new BitLockerVolumeDto
                {
                    DriveLetter = volume.DriveLetter,
                    EncryptionMethod = volume.EncryptionMethod,
                    ProtectionOn = volume.ProtectionOn,
                    ConversionStatus = volume.ConversionStatus,
                    IsSystemDrive = volume.IsSystemDrive
                }).ToList());

            return new HealthStatus
            {
                ServiceStatuses = verdict.ProductStatuses.Select(status => new ServiceStatusItem
                {
                    ProductId = status.ProductId,
                    DisplayName = status.DisplayName,
                    StatusText = status.StatusText,
                    IsHealthy = status.IsHealthy,
                    Details = status.Details,
                    Level = status.Level
                }).ToList(),
                ServiceSnapshots = services,
                BitLockerVolumes = volumes
                    .Select((volume, index) => volume with { Level = verdict.BitLockerVolumes[index].Level })
                    .ToList(),
                SystemInfo = systemInfo,
                NetworkQuality = networkQuality,

                // Sorunlu servisler listede zaten işaretlidir; pencerede
                // adlarıyla ikinci kez yazılmaz.
                RiskReasons = verdict.RiskReasons
                    .Select(reason => reason.StartsWith(SecurityEvaluator.ServiceRiskPrefix, StringComparison.Ordinal)
                        ? "Servis kontrollerinden en az biri başarısız."
                        : reason)
                    .ToList(),
                IsBitLockerApplicable = isBitLockerApplicable,
                IsHealthy = verdict.IsHealthy,
                CheckedAt = DateTime.Now
            };
        }
        catch (Exception exception)
        {
            Logger.Error("Genel durum hesaplanamadı.", exception);
            return HealthStatus.CreateFallback("Genel durum hesaplanamadı.");
        }
    }

    /// <summary>
    /// BitLocker bu cihazda uygulanmasa da okunur ve raporlanır: konsoldaki
    /// yönetici, muafiyeti kaldırmanın etkisini kaydetmeden önce görebilsin.
    /// </summary>
    private IReadOnlyList<BitLockerVolumeInfo> GetVolumes(bool isApplicable)
    {
        try
        {
            return _bitLockerChecker.GetVolumeStatuses();
        }
        catch (Exception exception) when (!isApplicable)
        {
            Logger.Warn($"Muaf cihazda BitLocker bilgisi okunamadı: {exception.Message}");
            return Array.Empty<BitLockerVolumeInfo>();
        }
    }
}
