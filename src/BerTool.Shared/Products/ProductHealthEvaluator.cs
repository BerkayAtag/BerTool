using BerTool.Shared.Contracts;

namespace BerTool.Shared.Products;

/// <summary>
/// Ürün tanımı ile servis anlık görüntüsünü karşılaştırır.
/// Ajan ve sunucu aynı değerlendirme kodunu kullanır; böylece ürün
/// tanımı sunucudan değiştirildiğinde sonuçlar tutarlı kalır.
/// </summary>
public static class ProductHealthEvaluator
{
    public static ProductStatusDto Evaluate(
        ProductDefinitionDto product,
        IEnumerable<ServiceSnapshotDto> services)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(services);

        var expectedNames = product.ServiceNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (expectedNames.Count == 0)
        {
            return new ProductStatusDto
            {
                ProductId = product.Id,
                DisplayName = product.DisplayName,
                IsHealthy = false,
                StatusText = "Tanımsız",
                Details = "Ürün için izlenecek servis adı tanımlanmamış.",
                Level = BitLockerRules.ToLevel(product.Severity)
            };
        }

        var serviceList = services as IReadOnlyCollection<ServiceSnapshotDto> ?? services.ToList();

        // Çalışan her Windows'ta onlarca servis vardır; boş liste servislerin
        // okunamadığını gösterir. "Bulunmamalı" beklentisi bu durumda
        // kendiliğinden karşılanmış sayılmaz.
        if (serviceList.Count == 0 && IsForbidding(product.Expectation))
        {
            return Unhealthy(product, "Okunamadı", "Windows servis listesi raporlanmadığı için doğrulanamadı.");
        }

        // Yasak bir ad başka bir servisin adında geçiyor diye alarm üretilmez;
        // ör. yasaklanan "Zabbix Agent", beklenen "Zabbix Agent 2" değildir.
        var allowPartial = !IsForbidding(product.Expectation);
        var states = expectedNames
            .Select(name => new ServiceState(name, FindService(serviceList, name, allowPartial)))
            .ToList();

        if (product.Expectation == ServiceExpectation.NotInstalled)
        {
            var present = states.Where(state => state.Service is not null).Select(state => state.Service!.Name).ToList();
            return present.Count == 0
                ? Healthy(product, "İzin verilmeyen servis bulunmadı.", "Uygun")
                : Unhealthy(product, "Bulunmamalı", $"Bulunmaması gereken servis(ler): {JoinDistinct(present)}");
        }

        if (product.Expectation == ServiceExpectation.NotRunning)
        {
            var running = states
                .Where(state => state.Service is not null && !IsStopped(state.Service))
                .Select(state => state.Service!.Name)
                .ToList();
            return running.Count == 0
                ? Healthy(product, "Çalışmaması gereken servis çalışmıyor.", "Uygun")
                : Unhealthy(product, "Çalışmamalı", $"Çalışmaması gereken servis(ler) çalışıyor: {JoinDistinct(running)}");
        }

        if (product.Expectation == ServiceExpectation.Installed)
        {
            var installed = states.Where(state => state.Service is not null).ToList();
            var notInstalled = states.Where(state => state.Service is null).Select(state => state.ExpectedName).ToList();
            var satisfied = product.MatchMode == ServiceMatchMode.Any ? installed.Count > 0 : notInstalled.Count == 0;
            return satisfied
                ? Healthy(product, $"Kurulu servis(ler): {JoinDistinct(installed.Select(state => state.Service!.Name))}", "Kurulu")
                : Missing(product, notInstalled);
        }

        if (product.MatchMode == ServiceMatchMode.Any)
        {
            var runningState = states.FirstOrDefault(state => state.Service is not null && IsRunning(state.Service));
            if (runningState is not null)
            {
                return Healthy(product, $"Çalışan servis: {runningState.Service!.Name}");
            }

            var foundStates = states.Where(state => state.Service is not null).ToList();
            if (foundStates.Count == 0)
            {
                return Missing(product, expectedNames);
            }

            return Unhealthy(
                product,
                "Çalışmıyor",
                $"Bulunan ancak çalışmayan servis(ler): {JoinDistinct(foundStates.Select(state => state.Service!.Name))}");
        }

        var missingNames = states
            .Where(state => state.Service is null)
            .Select(state => state.ExpectedName)
            .ToList();

        if (missingNames.Count > 0)
        {
            return Missing(product, missingNames);
        }

        var stoppedServices = states
            .Where(state => state.Service is not null && !IsRunning(state.Service))
            .Select(state => state.Service!.Name)
            .ToList();

        if (stoppedServices.Count > 0)
        {
            return Unhealthy(
                product,
                "Çalışmıyor",
                $"Çalışmayan servis(ler): {JoinDistinct(stoppedServices)}");
        }

        return Healthy(product, $"Çalışan servis(ler): {JoinDistinct(states.Select(state => state.Service!.Name))}");
    }

    public static List<ProductStatusDto> EvaluateAll(
        IEnumerable<ProductDefinitionDto> products,
        IEnumerable<ServiceSnapshotDto> services)
    {
        var serviceList = services.ToList();
        return products
            .Where(product => product.Enabled)
            .OrderBy(product => product.SortOrder)
            .ThenBy(product => product.DisplayName, StringComparer.CurrentCulture)
            .Select(product => Evaluate(product, serviceList))
            .ToList();
    }

    /// <summary>Beklenti servisin bulunmamasını veya çalışmamasını mı istiyor.</summary>
    public static bool IsForbidding(ServiceExpectation expectation)
    {
        return expectation is ServiceExpectation.NotRunning or ServiceExpectation.NotInstalled;
    }

    private static ProductStatusDto Healthy(
        ProductDefinitionDto product,
        string details,
        string statusText = "Çalışıyor")
    {
        return new ProductStatusDto
        {
            ProductId = product.Id,
            DisplayName = product.DisplayName,
            IsHealthy = true,
            StatusText = statusText,
            Details = details,
            Level = CheckLevel.Ok
        };
    }

    private static ProductStatusDto Unhealthy(ProductDefinitionDto product, string statusText, string details)
    {
        return new ProductStatusDto
        {
            ProductId = product.Id,
            DisplayName = product.DisplayName,
            IsHealthy = false,
            StatusText = statusText,
            Details = details,
            Level = BitLockerRules.ToLevel(product.Severity)
        };
    }

    private static ProductStatusDto Missing(ProductDefinitionDto product, IEnumerable<string> missingNames)
    {
        return new ProductStatusDto
        {
            ProductId = product.Id,
            DisplayName = product.DisplayName,
            IsHealthy = false,
            StatusText = "Bulunamadı",
            Details = $"Bulunamayan servis(ler): {string.Join(", ", missingNames)}",
            Level = BitLockerRules.ToLevel(product.Severity)
        };
    }

    // Farklı yazımlar (ör. "Zabbix Agent 2" ve "ZabbixAgent2") aynı servise
    // eşleşebilir; sonuç metninde servis bir kez gösterilir.
    private static string JoinDistinct(IEnumerable<string> names)
    {
        return string.Join(", ", names.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsStopped(ServiceSnapshotDto service)
    {
        return string.Equals(service.Status, "Stopped", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRunning(ServiceSnapshotDto service)
    {
        return string.Equals(service.Status, "Running", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Beklenen servisi en güçlü eşleşmeden en zayıfa doğru arar: önce birebir
    /// servis adı, sonra birebir görünen ad, sonra noktalama/boşluk farkı
    /// gözetmeyen eşitlik, en son içerme. Eskiden listedeki ilk zayıf eşleşme
    /// döndürülüyordu; görünen adında beklenen adı içeren başka (çoğu zaman
    /// durmuş) bir servis alfabetik olarak önce geldiğinde ürün, asıl servis
    /// çalışırken "Çalışmıyor" görünüyordu. Aynı düzeydeki adaylar arasında
    /// çalışan servis tercih edilir.
    /// </summary>
    private static ServiceSnapshotDto? FindService(
        IReadOnlyCollection<ServiceSnapshotDto> services,
        string expectedServiceName,
        bool allowPartial)
    {
        var expectedNormalized = NormalizeServiceIdentifier(expectedServiceName);
        ServiceSnapshotDto? best = null;
        var bestRank = int.MaxValue;
        var bestRunning = false;

        foreach (var service in services)
        {
            var rank = MatchRank(service, expectedServiceName, expectedNormalized);
            if (rank == NoMatch || (rank >= FirstPartialRank && !allowPartial))
            {
                continue;
            }

            var running = IsRunning(service);
            if (rank < bestRank || (rank == bestRank && running && !bestRunning))
            {
                best = service;
                bestRank = rank;
                bestRunning = running;

                if (rank == 0 && running)
                {
                    break;
                }
            }
        }

        return best;
    }

    private const int NoMatch = int.MaxValue;

    /// <summary>Bu düzeyden itibaren eşleşme yalnızca adın içinde geçmesine dayanır.</summary>
    private const int FirstPartialRank = 4;

    private static int MatchRank(ServiceSnapshotDto service, string expectedServiceName, string expectedNormalized)
    {
        if (string.Equals(service.Name, expectedServiceName, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(service.DisplayName, expectedServiceName, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (expectedNormalized.Length == 0)
        {
            return NoMatch;
        }

        var serviceNameNormalized = NormalizeServiceIdentifier(service.Name);
        if (serviceNameNormalized == expectedNormalized)
        {
            return 2;
        }

        var displayNameNormalized = NormalizeServiceIdentifier(service.DisplayName);
        if (displayNameNormalized == expectedNormalized)
        {
            return 3;
        }

        // Kısa adlarda (örn. "DLP") yanlış eşleşmeyi önlemek için
        // yalnızca yeterince uzun adlarda içerme kontrolü yapılır.
        if (expectedNormalized.Length >= 8)
        {
            if (serviceNameNormalized.Contains(expectedNormalized, StringComparison.Ordinal))
            {
                return 4;
            }

            if (displayNameNormalized.Contains(expectedNormalized, StringComparison.Ordinal))
            {
                return 5;
            }
        }

        return NoMatch;
    }

    private static string NormalizeServiceIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var characters = value
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray();

        return new string(characters);
    }

    private sealed record ServiceState(string ExpectedName, ServiceSnapshotDto? Service);
}
