using BerTool.Shared.Contracts;
using BerTool.TrayAgent.Logging;
using System.ServiceProcess;

namespace BerTool.TrayAgent.Services;

/// <summary>
/// Windows servislerinin anlık görüntüsünü alır. Hangi durumun riskli olduğuna
/// karar vermez; bunu sunucuyla ortak kurallar yapar.
/// </summary>
internal sealed class ServiceHealthChecker
{
    /// <returns>
    /// Servis listesi; okunamadıysa null. Boş liste dönülmez: çalışan her
    /// Windows'ta servis vardır ve boş liste sunucuda bütün ürünleri
    /// "Bulunamadı" gösterirdi.
    /// </returns>
    public IReadOnlyList<ServiceSnapshotDto>? TryGetServices()
    {
        ServiceController[] services;
        try
        {
            services = ServiceController.GetServices();
        }
        catch (Exception exception)
        {
            Logger.Error("Windows servis listesi alınamadı.", exception);
            return null;
        }

        var snapshots = new List<ServiceSnapshotDto>(services.Length);
        try
        {
            foreach (var service in services)
            {
                try
                {
                    snapshots.Add(new ServiceSnapshotDto
                    {
                        Name = service.ServiceName,
                        DisplayName = service.DisplayName,
                        Status = service.Status.ToString()
                    });
                }
                catch (Exception exception)
                {
                    // Kaldırılmakta olan bir servis durum okumasında hata verebilir;
                    // diğer servislerin raporlanmasını engellememelidir.
                    Logger.Warn($"Servis durumu okunamadı: {exception.Message}");
                }
            }
        }
        finally
        {
            foreach (var service in services)
            {
                try
                {
                    service.Dispose();
                }
                catch
                {
                    // Servis nesnesi dispose edilemese de süreç devam eder.
                }
            }
        }

        if (snapshots.Count == 0)
        {
            Logger.Error("Windows servis listesi boş döndü; durum hesaplanamıyor.");
            return null;
        }

        return snapshots;
    }
}
