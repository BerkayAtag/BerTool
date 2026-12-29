using BerTool.Server.Configuration;
using BerTool.Server.Security;
using BerTool.Shared.Contracts;
using BerTool.Shared.Products;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BerTool.Server.Storage;

internal sealed partial class ServerStore
{
    private const int MaxHistoryReplacementSeconds = 10;
    private const int MaxMachines = 10_000;
    private const int MaxStoredMachineFileBytes = 4 * 1024 * 1024;
    private const int MaxOfflineThresholdMinutes = 2_880;

    // Çevrimdışı eşiği rapor aralığından en az bu kadar uzun olmalıdır; aksi
    // halde sağlıklı makineler iki rapor arasında "Çevrimdışı" görünür.
    private const int OfflineGraceSeconds = 60;
    private static readonly Regex MachineIdPattern = new("^[a-fA-F0-9]{16,64}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    // Makine kayıtları ~300 servislik anlık görüntü içerir ve her raporda yeniden
    // yazılır; girintisiz biçim dosyayı ve disk yükünü belirgin biçimde küçültür.
    // server.json elle düzenlenebilsin diye girintili kalır.
    private static readonly JsonSerializerOptions MachineJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<ServerStore> _logger;
    private readonly ServerOptions _options;
    private readonly IDataProtector _adPasswordProtector;
    private readonly string _dataDirectory;
    private readonly string _machinesDirectory;
    private readonly string _serverFilePath;
    private readonly Dictionary<string, StoredMachine> _machines = new(StringComparer.OrdinalIgnoreCase);

    private StoredServerData _data = new();
    private AdOptions _adOptions = new();
    private string? _adPasswordError;
    private bool _initialized;

    public ServerStore(ServerOptions options, string resolvedDataDirectory, ILogger<ServerStore> logger)
        : this(
            options,
            resolvedDataDirectory,
            logger,
            new EphemeralDataProtectionProvider())
    {
    }

    public ServerStore(
        ServerOptions options,
        string resolvedDataDirectory,
        ILogger<ServerStore> logger,
        IDataProtectionProvider dataProtectionProvider)
    {
        _options = options;
        _logger = logger;
        _dataDirectory = resolvedDataDirectory;
        _machinesDirectory = Path.Combine(_dataDirectory, "machines");
        _serverFilePath = Path.Combine(_dataDirectory, "server.json");
        _adPasswordProtector = dataProtectionProvider.CreateProtector("BerTool.Ad.BindPassword.v1");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(_dataDirectory);
            Directory.CreateDirectory(_machinesDirectory);
            DeleteStaleTempFiles();

            if (File.Exists(_serverFilePath) || File.Exists(ServerBackupFilePath))
            {
                await LoadServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await CreateInitialDataAsync(cancellationToken).ConfigureAwait(false);
            }

            await InitializeAdSettingsAsync(cancellationToken).ConfigureAwait(false);
            await LoadMachinesAsync(cancellationToken).ConfigureAwait(false);
            _initialized = true;

            _logger.LogInformation(
                "BerTool sunucusu {MachineCount} makine kaydı ve {ProductCount} ürün tanımıyla hazır. Veri dizini: {DataDirectory}",
                _machines.Count,
                _data.Products.Count,
                _dataDirectory);
        }
        catch (Exception exception)
        {
            _logger.LogCritical(exception, "Sunucu veri deposu başlatılamadı.");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public const int DefaultApiKeyGraceHours = 168;
    public const int MaxApiKeyGraceHours = 720;

    /// <summary>Aynı anda geçiş süresinde tutulabilecek en fazla önceki anahtar.</summary>
    public const int MaxPreviousApiKeys = 3;

    public bool ValidateAgentApiKey(string? apiKey)
    {
        return MatchAgentApiKey(apiKey) != AgentKeyMatch.None;
    }

    /// <summary>
    /// Anahtarı güncel anahtarla, ardından geçiş süresi dolmamış önceki
    /// anahtarlarla karşılaştırır. Karşılaştırmalar sabit zamanlıdır.
    /// </summary>
    public AgentKeyMatch MatchAgentApiKey(string? apiKey)
    {
        var data = _data;
        var key = apiKey ?? string.Empty;
        if (PasswordHasher.VerifyAgentApiKey(key, data.AgentApiKeyHash))
        {
            return AgentKeyMatch.Current;
        }

        var now = DateTimeOffset.UtcNow;
        var matched = false;
        foreach (var previous in data.PreviousAgentApiKeys ?? new List<StoredPreviousAgentKey>())
        {
            // Erken çıkılmaz; eşleşme konumu zamanlamadan anlaşılmasın.
            if (previous is not null &&
                previous.ExpiresUtc > now &&
                PasswordHasher.VerifyAgentApiKey(key, previous.Hash))
            {
                matched = true;
            }
        }

        return matched ? AgentKeyMatch.Previous : AgentKeyMatch.None;
    }

    private List<StoredPreviousAgentKey> GetActivePreviousKeys(DateTimeOffset now)
    {
        return (_data.PreviousAgentApiKeys ?? new List<StoredPreviousAgentKey>())
            .Where(previous => previous is not null &&
                !string.IsNullOrEmpty(previous.Hash) &&
                previous.ExpiresUtc > now)
            .OrderBy(previous => previous.ExpiresUtc)
            .ToList();
    }

    private bool UsesOutdatedApiKey(StoredMachine record)
    {
        return record.UsesPreviousApiKey ||
            (_data.AgentApiKeyRotatedUtc is { } rotatedUtc && record.LastSeenUtc < rotatedUtc);
    }

    /// <summary>
    /// Geçerli AD ayarlarının kopyasını döndürür. Parola yalnızca sunucu
    /// belleğinde tutulur; HTTP yanıtlarına veya loglara yazılmaz.
    /// </summary>
    public AdOptions GetAdOptions()
    {
        return _adOptions.Clone();
    }

    public AdStatusDto GetAdStatus()
    {
        var status = _adOptions.ToStatus();
        if (!string.IsNullOrEmpty(_adPasswordError))
        {
            status.Configured = false;
            status.ConfigurationError = _adPasswordError;
        }

        return status;
    }

    /// <summary>
    /// Konsoldaki form değerlerinden kaydetmeden bir AD taslağı üretir.
    /// Boş parola alanı mevcut kayıtlı parolayı korur; ancak parola yalnızca
    /// kaydedildiği sunucu ve hizmet hesabı için kullanılır.
    /// </summary>
    /// <param name="passwordRequired">
    /// Sunucu, port, şifreleme veya hizmet hesabı değişti ve yeni parola
    /// girilmedi. Taslakta kayıtlı parola yoktur.
    /// </param>
    public AdOptions CreateAdDraft(AdSettingsUpdateRequest request, out bool passwordRequired)
    {
        ArgumentNullException.ThrowIfNull(request);

        var draft = _adOptions.Clone();
        ApplyAdRequest(draft, request, out passwordRequired);
        return draft;
    }

    public const string AdPasswordRequiredMessage =
        "Sunucu, port, şifreleme veya hizmet hesabı değişti. Kayıtlı parola yeni hedefe gönderilmez; " +
        "hizmet hesabı parolasını yeniden girin.";

    public async Task<AdOptions> UpdateAdSettingsAsync(
        AdSettingsUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Şifresiz LDAP yalnızca yapılandırma dosyasından açılabilir. Konsol
        // formu LDAPS veya StartTLS dışında bir seçenek sunmaz; API üzerinden
        // de şifrelemesiz kayıt yapılmasına izin verilmez.
        // AD'yi kapatan kayıt şifreleme seçiminden bağımsız kabul edilir. Sunucu
        // yapılandırma dosyasıyla şifresiz LDAP'a ayarlanmışsa konsol formu bu
        // seçeneği gösteremediği için AD'yi kapatmak bile mümkün olmuyordu.
        if (request.Enabled && !request.UseSsl && !request.UseStartTls)
        {
            throw new StoreValidationException(
                "Konsoldan yalnızca LDAPS veya StartTLS seçilebilir. " +
                "Şifresiz LDAP yalnızca appsettings.json üzerinden yapılandırılabilir.");
        }

        var candidate = CreateAdDraft(request, out var passwordRequired);
        if (request.Enabled && passwordRequired)
        {
            throw new StoreValidationException(AdPasswordRequiredMessage);
        }

        var validationError = candidate.Validate();
        if (validationError is not null)
        {
            throw new StoreValidationException(validationError);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previousStored = _data.Ad;
            var previousOptions = _adOptions;
            var previousPasswordError = _adPasswordError;

            _data.Ad = CreateStoredAdSettings(candidate);
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.Ad = previousStored;
                _adOptions = previousOptions;
                _adPasswordError = previousPasswordError;
                throw;
            }

            _adOptions = candidate;
            _adPasswordError = null;

            _logger.LogInformation(
                "Active Directory ayarları güncellendi. Durum: {Enabled}, sunucu: {Host}:{Port}, şifreleme: {Encryption}, " +
                "yerel yedek giriş: {LocalFallback}",
                candidate.Enabled ? "etkin" : "kapalı",
                candidate.Host,
                candidate.EffectivePort,
                candidate.EncryptionName,
                candidate.AllowLocalFallback ? "açık" : "kapalı");

            return candidate.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <param name="apiKey">
    /// Verilirse anahtar eşleşmesi kilit altında, kaydedilmeden hemen önce
    /// yeniden hesaplanır. Ön kontrolden sonra anahtar yenilenip eski anahtar
    /// iptal edildiyse rapor reddedilir; aksi halde makine bir kez daha
    /// "güncel anahtar" olarak işaretlenip konsolda yanlış görünüyordu.
    /// </param>
    public async Task<AgentReportAckDto> SaveReportAsync(
        AgentReportDto report,
        CancellationToken cancellationToken = default,
        AgentKeyMatch keyMatch = AgentKeyMatch.Current,
        string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (!MachineIdPattern.IsMatch(report.MachineId))
        {
            throw new StoreValidationException("Geçersiz makine kimliği.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (apiKey is not null)
            {
                keyMatch = MatchAgentApiKey(apiKey);
                if (keyMatch == AgentKeyMatch.None)
                {
                    throw new StoreUnauthorizedException("Geçersiz veya eksik ajan API anahtarı.");
                }
            }

            var now = DateTimeOffset.UtcNow;
            var machineId = report.MachineId.ToLowerInvariant();

            report.MachineId = machineId;

            var evaluation = PolicyEngine.Evaluate(report, _data.Products, _data.Policy, now);
            var isHealthy = evaluation.IsHealthy;
            var riskReasons = evaluation.RiskReasons;

            if (report.CollectedAtUtc == default)
            {
                report.CollectedAtUtc = now;
            }

            if (report.CheckedAtUtc == default)
            {
                report.CheckedAtUtc = report.CollectedAtUtc;
            }

            if (!_machines.ContainsKey(machineId) && _machines.Count >= MaxMachines)
            {
                throw new StoreValidationException(
                    "Sunucu makine kayıt sınırına ulaştı. Yeni makine raporları kabul edilemiyor.");
            }

            _machines.TryGetValue(machineId, out var previous);
            var isNewMachine = previous is null;

            // Bellekteki kayıt yerine kopyası güncellenir ve ancak diske
            // yazıldıktan sonra geçerli olur. Eskiden disk doluyken ajan hata
            // alıyor ama konsol raporu alınmış gibi gösteriyordu.
            var record = new StoredMachine
            {
                MachineId = machineId,
                FirstSeenUtc = previous?.FirstSeenUtc ?? now,
                LastSeenUtc = now,
                LatestReport = report,
                UsesPreviousApiKey = keyMatch == AgentKeyMatch.Previous,
                History = (previous?.History ?? new List<MachineHistoryEntryDto>())
                    .Where(item => item is not null)
                    .ToList()
            };
            ApplyEvaluation(record, evaluation);

            var historyEntry = new MachineHistoryEntryDto
            {
                CollectedAtUtc = report.CollectedAtUtc,
                ReceivedAtUtc = now,
                IsHealthy = isHealthy,
                RiskReasons = riskReasons.ToList(),
                ConfigVersion = report.ConfigVersion
            };

            if (record.History.Count > 0 &&
                now - record.History[^1].ReceivedAtUtc < TimeSpan.FromSeconds(MaxHistoryReplacementSeconds))
            {
                record.History[^1] = historyEntry;
            }
            else
            {
                record.History.Add(historyEntry);
            }

            if (record.History.Count > _data.HistoryLimit)
            {
                record.History.RemoveRange(0, record.History.Count - _data.HistoryLimit);
            }

            await WriteMachineAsync(record, cancellationToken).ConfigureAwait(false);
            _machines[machineId] = record;

            if (isNewMachine)
            {
                _logger.LogInformation(
                    "Yeni makine raporu alındı: {MachineName} ({MachineId})",
                    report.MachineName,
                    machineId);
            }

            return new AgentReportAckDto
            {
                Accepted = true,
                NextReportAfterSeconds = _data.ReportIntervalSeconds,
                ConfigVersion = _data.ConfigVersion,
                ServerTimeUtc = now
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DashboardResponseDto> GetDashboardAsync(
        string? status,
        string? search,
        string? productId,
        string? productState,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var summaries = BuildAllSummaries(now);

            var summary = new DashboardSummaryDto
            {
                Total = summaries.Count,
                Healthy = summaries.Count(item => item.Status == "healthy"),
                Risky = summaries.Count(item => item.Status == "risky"),
                Offline = summaries.Count(item => item.Status == "offline"),
                Warning = summaries.Count(HasActiveWarning),
                OutdatedConfiguration = summaries.Count(item => !item.IsConfigCurrent)
            };

            // Ürün başına sorunlu makine sayısı tek geçişte toplanır.
            var unhealthyCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in summaries)
            {
                if (item.Status == "offline")
                {
                    continue;
                }

                foreach (var productStatus in item.ProductStatuses)
                {
                    if (!productStatus.IsHealthy)
                    {
                        unhealthyCounts[productStatus.ProductId] =
                            unhealthyCounts.GetValueOrDefault(productStatus.ProductId) + 1;
                    }
                }
            }

            var productFilters = _data.Products
                .OrderBy(product => product.SortOrder)
                .ThenBy(product => product.DisplayName, StringComparer.CurrentCulture)
                .Select(product => new ProductFilterDto
                {
                    Id = product.Id,
                    DisplayName = product.DisplayName,
                    Enabled = product.Enabled,
                    UnhealthyMachineCount = unhealthyCounts.GetValueOrDefault(product.Id)
                })
                .ToList();

            var ordered = FilterAndOrder(summaries, status, search, productId, productState);

            var filteredCount = ordered.Count;
            page = Math.Clamp(page, 1, 1_000_000);
            pageSize = Math.Clamp(pageSize, 1, 100);
            var pageItems = ordered
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            return new DashboardResponseDto
            {
                Summary = summary,
                FilteredCount = filteredCount,
                Machines = pageItems,
                Products = productFilters,
                GeneratedAtUtc = now
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<MachineSummaryDto> BuildAllSummaries(DateTimeOffset now)
    {
        var summaries = new List<MachineSummaryDto>(_machines.Count);
        foreach (var record in _machines.Values)
        {
            summaries.Add(BuildSummary(record, now));
        }

        return summaries;
    }

    private static bool HasActiveWarning(MachineSummaryDto item)
    {
        return !item.IsOffline && item.Warnings.Count > 0;
    }

    private static List<MachineSummaryDto> FilterAndOrder(
        List<MachineSummaryDto> summaries,
        string? status,
        string? search,
        string? productId,
        string? productState)
    {
        IEnumerable<MachineSummaryDto> query = summaries;

        if (string.Equals(status, "warning", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(HasActiveWarning);
        }
        else if (!string.IsNullOrWhiteSpace(status) &&
            !string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(item => string.Equals(item.Status, status, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(productId))
        {
            query = query.Where(item => item.ProductStatuses.Any(productStatus =>
                string.Equals(productStatus.ProductId, productId, StringComparison.OrdinalIgnoreCase)));

            if (string.Equals(productState, "unhealthy", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(item => item.ProductStatuses.Any(productStatus =>
                    string.Equals(productStatus.ProductId, productId, StringComparison.OrdinalIgnoreCase) &&
                    !productStatus.IsHealthy));
            }
            else if (string.Equals(productState, "healthy", StringComparison.OrdinalIgnoreCase))
            {
                query = query.Where(item => item.ProductStatuses.Any(productStatus =>
                    string.Equals(productStatus.ProductId, productId, StringComparison.OrdinalIgnoreCase) &&
                    productStatus.IsHealthy));
            }
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = SearchText.Fold(search.Trim());
            query = query.Where(item => MatchesSearch(item, term));
        }

        return query
            .OrderBy(item => item.Status switch
            {
                "risky" => 0,
                "healthy" => 1,
                _ => 2
            })
            .ThenByDescending(item => item.LastSeenUtc)
            .ThenBy(item => item.MachineName, StringComparer.CurrentCulture)
            .ToList();
    }

    public async Task<MachineDetailDto?> GetMachineDetailAsync(
        string machineId,
        CancellationToken cancellationToken = default)
    {
        if (!MachineIdPattern.IsMatch(machineId))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_machines.TryGetValue(machineId, out var record))
            {
                return null;
            }

            var now = DateTimeOffset.UtcNow;
            var summary = BuildSummary(record, now);
            var evaluation = GetEvaluation(record, now);
            return new MachineDetailDto
            {
                Summary = summary,
                LatestReport = record.LatestReport,
                BitLocker = evaluation.BitLocker,
                Exceptions = evaluation.Exceptions,
                History = record.History
                    .OrderByDescending(item => item.ReceivedAtUtc)
                    .Take(_data.HistoryLimit)
                    .ToList()
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Makine kaydını ve rapor geçmişini siler (ör. hizmet dışı bırakılan
    /// cihazlar). Ajan yeniden rapor gönderirse makine tekrar oluşturulur.
    /// </summary>
    public async Task<bool> DeleteMachineAsync(string machineId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(machineId) || !MachineIdPattern.IsMatch(machineId))
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_machines.TryGetValue(machineId, out var record))
            {
                return false;
            }

            // Önce dosya silinir. Silinemezse kayıt bellekte de kalır; aksi halde
            // sunucu yeniden başladığında makine listeye geri dönerdi.
            var filePath = Path.Combine(_machinesDirectory, $"{record.MachineId.ToLowerInvariant()}.json");
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }

            _machines.Remove(machineId);
            _logger.LogInformation(
                "Makine kaydı silindi: {MachineName} ({MachineId})",
                record.LatestReport?.MachineName,
                record.MachineId);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<ProductDefinitionDto>> GetProductsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _data.Products
                .OrderBy(product => product.SortOrder)
                .ThenBy(product => product.DisplayName, StringComparer.CurrentCulture)
                .Select(CloneProduct)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProductDefinitionDto> CreateProductAsync(
        ProductUpsertRequest request,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var normalized = NormalizeProductRequest(request);
            EnsureUniqueProductName(normalized.DisplayName, null);

            var product = new ProductDefinitionDto
            {
                Id = CreateUniqueProductId(normalized.DisplayName),
                DisplayName = normalized.DisplayName,
                ServiceNames = normalized.ServiceNames,
                MatchMode = normalized.MatchMode,
                Expectation = normalized.Expectation ?? ServiceExpectation.Running,
                Severity = normalized.Severity ?? CheckSeverity.Risk,
                Enabled = normalized.Enabled,
                SortOrder = normalized.SortOrder > 0
                    ? normalized.SortOrder
                    : (_data.Products.Count == 0 ? 10 : _data.Products.Max(item => item.SortOrder) + 10),
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            var previousProducts = _data.Products;
            var previousVersion = _data.ConfigVersion;
            _data.Products = previousProducts.Append(product).ToList();
            _data.ConfigVersion++;
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.Products = previousProducts;
                _data.ConfigVersion = previousVersion;
                throw;
            }

            _logger.LogInformation("Ürün tanımı oluşturuldu: {ProductName} ({ProductId})", product.DisplayName, product.Id);
            return CloneProduct(product);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ProductDefinitionDto> UpdateProductAsync(
        string productId,
        ProductUpsertRequest request,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var normalized = NormalizeProductRequest(request);
            var existing = _data.Products.FirstOrDefault(product =>
                string.Equals(product.Id, productId, StringComparison.OrdinalIgnoreCase))
                ?? throw new StoreNotFoundException("Ürün tanımı bulunamadı.");

            EnsureUniqueProductName(normalized.DisplayName, existing.Id);

            var expectation = normalized.Expectation ?? existing.Expectation;
            var severity = normalized.Severity ?? existing.Severity;
            var unchanged =
                string.Equals(existing.DisplayName, normalized.DisplayName, StringComparison.Ordinal) &&
                existing.MatchMode == normalized.MatchMode &&
                existing.Expectation == expectation &&
                existing.Severity == severity &&
                existing.Enabled == normalized.Enabled &&
                existing.SortOrder == normalized.SortOrder &&
                existing.ServiceNames.SequenceEqual(normalized.ServiceNames, StringComparer.Ordinal);
            if (unchanged)
            {
                // Değer değişmediyse sürüm artırılmaz; ajanlar gereksiz yere
                // yapılandırma indirip yeniden raporlamaz.
                return CloneProduct(existing);
            }

            var previousProducts = _data.Products;
            var previousVersion = _data.ConfigVersion;
            var updated = CloneProduct(existing);
            updated.DisplayName = normalized.DisplayName;
            updated.ServiceNames = normalized.ServiceNames;
            updated.MatchMode = normalized.MatchMode;
            updated.Expectation = expectation;
            updated.Severity = severity;
            updated.Enabled = normalized.Enabled;
            updated.SortOrder = normalized.SortOrder;
            updated.UpdatedAtUtc = DateTimeOffset.UtcNow;

            _data.Products = previousProducts
                .Select(product => string.Equals(product.Id, existing.Id, StringComparison.OrdinalIgnoreCase) ? updated : product)
                .ToList();
            _data.ConfigVersion++;
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.Products = previousProducts;
                _data.ConfigVersion = previousVersion;
                throw;
            }

            _logger.LogInformation("Ürün tanımı güncellendi: {ProductName} ({ProductId})", updated.DisplayName, updated.Id);
            return CloneProduct(updated);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteProductAsync(string productId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = _data.Products.FirstOrDefault(product =>
                string.Equals(product.Id, productId, StringComparison.OrdinalIgnoreCase))
                ?? throw new StoreNotFoundException("Ürün tanımı bulunamadı.");

            var previousProducts = _data.Products;
            var previousPolicy = _data.Policy;
            var previousVersion = _data.ConfigVersion;
            _data.Products = previousProducts
                .Where(product => !string.Equals(product.Id, existing.Id, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Ürün kimliği addan üretilir; aynı adla yeniden eklenen ürüne eski
            // istisnalar kendiliğinden uygulanmasın.
            _data.Policy = RemoveProductFromExceptions(previousPolicy, existing.Id);
            _data.ConfigVersion++;
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.Products = previousProducts;
                _data.Policy = previousPolicy;
                _data.ConfigVersion = previousVersion;
                throw;
            }

            _logger.LogInformation("Ürün tanımı silindi: {ProductName} ({ProductId})", existing.DisplayName, existing.Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AdminSettingsDto> GetAdminSettingsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return CreateAdminSettingsSnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AdminSettingsDto> UpdateSettingsAsync(
        UpdateAdminSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.ReportIntervalSeconds is < 30 or > 86_400)
        {
            throw new StoreValidationException("Rapor aralığı 30 ile 86400 saniye arasında olmalıdır.");
        }

        if (request.OfflineThresholdMinutes is < 1 or > MaxOfflineThresholdMinutes)
        {
            throw new StoreValidationException(
                $"Çevrimdışı eşiği 1 ile {MaxOfflineThresholdMinutes} dakika arasında olmalıdır.");
        }

        var minimumOfflineMinutes = (request.ReportIntervalSeconds + OfflineGraceSeconds + 59) / 60;
        if (request.OfflineThresholdMinutes < minimumOfflineMinutes)
        {
            throw new StoreValidationException(
                "Çevrimdışı eşiği rapor aralığından en az 1 dakika uzun olmalıdır; aksi halde makineler " +
                $"iki rapor arasında çevrimdışı görünür. {request.ReportIntervalSeconds} saniyelik rapor " +
                $"aralığı için en az {minimumOfflineMinutes} dakika girin.");
        }

        if (request.HistoryLimit is < 5 or > 500)
        {
            throw new StoreValidationException("Geçmiş kayıt sayısı 5 ile 500 arasında olmalıdır.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settingsChanged =
                request.ReportIntervalSeconds != _data.ReportIntervalSeconds ||
                request.OfflineThresholdMinutes != _data.OfflineThresholdMinutes ||
                request.HistoryLimit != _data.HistoryLimit;

            if (!settingsChanged)
            {
                return await GetAdminSettingsSnapshotUnsafeAsync().ConfigureAwait(false);
            }

            var previousInterval = _data.ReportIntervalSeconds;
            var previousOffline = _data.OfflineThresholdMinutes;
            var previousHistory = _data.HistoryLimit;
            var previousVersion = _data.ConfigVersion;

            _data.ReportIntervalSeconds = request.ReportIntervalSeconds;
            _data.OfflineThresholdMinutes = request.OfflineThresholdMinutes;
            _data.HistoryLimit = request.HistoryLimit;
            _data.ConfigVersion++;
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.ReportIntervalSeconds = previousInterval;
                _data.OfflineThresholdMinutes = previousOffline;
                _data.HistoryLimit = previousHistory;
                _data.ConfigVersion = previousVersion;
                throw;
            }

            if (request.HistoryLimit < previousHistory)
            {
                await TrimMachineHistoriesAsync(cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation(
                "Sunucu ayarları güncellendi. Rapor aralığı: {ReportInterval}s, çevrimdışı eşiği: {OfflineThreshold}dk, " +
                "geçmiş sınırı: {HistoryLimit}, yapılandırma sürümü: {ConfigVersion}",
                _data.ReportIntervalSeconds,
                _data.OfflineThresholdMinutes,
                _data.HistoryLimit,
                _data.ConfigVersion);

            return await GetAdminSettingsSnapshotUnsafeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var policyError = PasswordPolicy.Validate(newPassword);
        if (policyError is not null)
        {
            throw new StoreValidationException(policyError);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!PasswordHasher.Verify(currentPassword, _data.AdminPassword))
            {
                throw new StoreUnauthorizedException("Mevcut yönetici şifresi doğru değil.");
            }

            if (PasswordHasher.Verify(newPassword, _data.AdminPassword))
            {
                throw new StoreValidationException("Yeni şifre mevcut şifreyle aynı olamaz.");
            }

            var previousPassword = _data.AdminPassword;
            var previousSessionVersion = _data.SessionVersion;
            _data.AdminPassword = PasswordHasher.Hash(newPassword);
            _data.SessionVersion = Math.Max(1, _data.SessionVersion + 1);
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.AdminPassword = previousPassword;
                _data.SessionVersion = previousSessionVersion;
                throw;
            }

            _logger.LogInformation("Yönetici şifresi değiştirildi.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> RotateAgentApiKeyAsync(CancellationToken cancellationToken = default)
    {
        var result = await RotateAgentApiKeyAsync(
            keepPreviousKey: false,
            DefaultApiKeyGraceHours,
            cancellationToken).ConfigureAwait(false);
        return result.ApiKey;
    }

    /// <summary>
    /// Yeni ajan anahtarı üretir. <paramref name="keepPreviousKey"/> true ise
    /// mevcut anahtar <paramref name="graceHours"/> saat daha kabul edilir;
    /// geçiş süresi dolmamış daha eski anahtarlar da kendi bitişlerine kadar
    /// geçerli kalır (en fazla <see cref="MaxPreviousApiKeys"/>). Böylece
    /// anahtar yenilemek, geçiş süresi içinde tekrar yenilense bile filonun
    /// raporlamasını kesmez. Anahtar sızdıysa false verilir; güncel anahtar ve
    /// geçiş süresindeki tüm önceki anahtarlar hemen reddedilir.
    /// </summary>
    public async Task<(string ApiKey, DateTimeOffset? PreviousKeyExpiresUtc)> RotateAgentApiKeyAsync(
        bool keepPreviousKey,
        int graceHours,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var apiKey = PasswordHasher.GenerateSecret(32);
            var previousHash = _data.AgentApiKeyHash;
            var previousKeys = _data.PreviousAgentApiKeys;
            var previousRotated = _data.AgentApiKeyRotatedUtc;

            DateTimeOffset? previousKeyExpiresUtc = null;
            if (keepPreviousKey)
            {
                previousKeyExpiresUtc = now.AddHours(Math.Clamp(graceHours, 1, MaxApiKeyGraceHours));
                var kept = GetActivePreviousKeys(now);
                kept.Add(new StoredPreviousAgentKey { Hash = previousHash, ExpiresUtc = previousKeyExpiresUtc.Value });

                // En uzun süre geçerli kalacaklar tutulur; sınır aşılırsa en erken
                // bitecek anahtar düşer ve loga yazılır.
                var ordered = kept.OrderByDescending(item => item.ExpiresUtc).ToList();
                if (ordered.Count > MaxPreviousApiKeys)
                {
                    _logger.LogWarning(
                        "Geçiş süresindeki önceki anahtar sayısı {Max} sınırını aştı; en erken bitecek {Dropped} anahtar hemen geçersiz oldu.",
                        MaxPreviousApiKeys,
                        ordered.Count - MaxPreviousApiKeys);
                }

                _data.PreviousAgentApiKeys = ordered
                    .Take(MaxPreviousApiKeys)
                    .OrderBy(item => item.ExpiresUtc)
                    .ToList();
            }
            else
            {
                _data.PreviousAgentApiKeys = new List<StoredPreviousAgentKey>();
            }

            _data.AgentApiKeyHash = PasswordHasher.HashAgentApiKey(apiKey);
            _data.AgentApiKeyRotatedUtc = now;
            _data.UpdatedAtUtc = now;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.AgentApiKeyHash = previousHash;
                _data.PreviousAgentApiKeys = previousKeys;
                _data.AgentApiKeyRotatedUtc = previousRotated;
                throw;
            }

            if (keepPreviousKey)
            {
                _logger.LogWarning(
                    "Ajan API anahtarı yenilendi. Önceki anahtar {ExpiresUtc:u} tarihine kadar geçerli; ajanların ayarları bu süre içinde güncellenmelidir. Geçiş süresindeki önceki anahtar sayısı: {Count}",
                    previousKeyExpiresUtc,
                    _data.PreviousAgentApiKeys.Count);
            }
            else
            {
                _logger.LogWarning("Ajan API anahtarı yenilendi ve önceki anahtarlar hemen iptal edildi. Tüm ajanların ayarları güncellenmelidir.");
            }

            return (apiKey, previousKeyExpiresUtc);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Geçiş süresindeki tüm önceki anahtarları hemen geçersiz kılar.</summary>
    public async Task<bool> RevokePreviousAgentApiKeyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previousKeys = _data.PreviousAgentApiKeys;
            if (GetActivePreviousKeys(DateTimeOffset.UtcNow).Count == 0)
            {
                return false;
            }

            _data.PreviousAgentApiKeys = new List<StoredPreviousAgentKey>();
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                _data.PreviousAgentApiKeys = previousKeys;
                throw;
            }

            _logger.LogWarning("Geçiş süresindeki önceki ajan API anahtarları yönetici tarafından iptal edildi.");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool VerifyAdminCredentials(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return false;
        }

        // Şifre, kullanıcı adı yanlışken de hesaplanır. Aksi halde yanıt süresi
        // kullanıcı adının doğru olup olmadığını ele veriyordu.
        var usernameMatches = string.Equals(
            username.Trim(),
            _data.AdminUsername,
            StringComparison.OrdinalIgnoreCase);
        var passwordMatches = PasswordHasher.Verify(password, _data.AdminPassword);
        return usernameMatches && passwordMatches;
    }

    public int GetSessionVersion()
    {
        return Math.Max(1, _data.SessionVersion);
    }

    public async Task<List<MachineSummaryDto>> GetFilteredMachinesForExportAsync(
        string? status,
        string? search,
        string? productId,
        string? productState,
        CancellationToken cancellationToken = default)
    {
        // Tüm sonuç tek geçişte üretilir. Eskiden 100'lük sayfalar halinde pano
        // sorgusu tekrarlanıyor, her sayfa için bütün filo yeniden değerlendiriliyordu.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var summaries = BuildAllSummaries(DateTimeOffset.UtcNow);
            return FilterAndOrder(summaries, status, search, productId, productState);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task TrimMachineHistoriesAsync(CancellationToken cancellationToken)
    {
        foreach (var record in _machines.Values)
        {
            record.History ??= new List<MachineHistoryEntryDto>();
            record.History.RemoveAll(item => item is null);

            if (record.History.Count <= _data.HistoryLimit)
            {
                continue;
            }

            record.History.RemoveRange(0, record.History.Count - _data.HistoryLimit);

            try
            {
                await WriteMachineAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Makine geçmişi yeni sınıra göre kaydedilemedi: {MachineId}",
                    record.MachineId);
            }
        }
    }

    private async Task InitializeAdSettingsAsync(CancellationToken cancellationToken)
    {
        if (_data.Ad is null)
        {
            // Eski server.json dosyalarında AD bölümü yoktur. İlk geçişte
            // appsettings.json değerleri şifreli olarak veri deposuna taşınır.
            var seed = _options.Ad?.Clone() ?? new AdOptions();
            _data.Ad = CreateStoredAdSettings(seed);
            _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

            await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            _adOptions = seed;
            _adPasswordError = null;

            _logger.LogInformation(
                "Active Directory ayarları veri deposuna taşındı. Durum: {Enabled}, sunucu: {Host}:{Port}",
                seed.Enabled ? "etkin" : "kapalı",
                seed.Host,
                seed.EffectivePort);
            return;
        }

        NormalizeStoredAdSettings(_data.Ad);
        _adOptions = CreateAdOptionsFromStored(_data.Ad, out var passwordError);
        _adPasswordError = passwordError;

        if (!string.IsNullOrEmpty(passwordError))
        {
            _logger.LogError(
                "Active Directory hizmet hesabı parolası çözülemedi. Konsoldan yeni parola girilmesi gerekiyor: {Error}",
                passwordError);
        }

        if (_adOptions.Enabled && _adOptions.Validate() is { } configurationError)
        {
            _logger.LogError(
                "Active Directory yapılandırması geçersiz olduğu için AD girişi kullanılamıyor: {Error}",
                configurationError);
        }
    }

    private StoredAdSettings CreateStoredAdSettings(AdOptions options)
    {
        return new StoredAdSettings
        {
            Enabled = options.Enabled,
            Host = options.Host?.Trim() ?? string.Empty,
            Port = Math.Clamp(options.Port, 0, 65_535),
            UseSsl = options.UseSsl,
            UseStartTls = options.UseStartTls,
            BaseDn = options.BaseDn?.Trim() ?? string.Empty,
            BindDn = options.BindDn?.Trim() ?? string.Empty,
            ProtectedBindPassword = _adPasswordProtector.Protect(options.BindPassword ?? string.Empty),
            AdminGroup = options.AdminGroup?.Trim() ?? string.Empty,
            AllowLocalFallback = options.AllowLocalFallback,
            TimeoutSeconds = Math.Clamp(options.TimeoutSeconds, 3, 60)
        };
    }

    private AdOptions CreateAdOptionsFromStored(StoredAdSettings stored, out string? passwordError)
    {
        passwordError = null;
        var password = string.Empty;

        if (!string.IsNullOrEmpty(stored.ProtectedBindPassword))
        {
            try
            {
                password = _adPasswordProtector.Unprotect(stored.ProtectedBindPassword);
            }
            catch (Exception exception)
            {
                passwordError =
                    "Kayıtlı AD hizmet hesabı parolası çözülemedi. Konsoldan hizmet hesabı parolasını yeniden girin.";
                _logger.LogError(exception, "AD hizmet hesabı parolası Data Protection ile çözülemedi.");
            }
        }

        return new AdOptions
        {
            Enabled = stored.Enabled,
            Host = stored.Host ?? string.Empty,
            Port = stored.Port,
            UseSsl = stored.UseSsl,
            UseStartTls = stored.UseStartTls,

            // Güvenlik açısından riskli iki ayar yalnızca yapılandırma
            // dosyasından okunur; veri deposundaki eski değerler yok sayılır.
            IgnoreCertificateErrors = _options.Ad?.IgnoreCertificateErrors == true,
            AllowInsecureLdap = _options.Ad?.AllowInsecureLdap == true,

            BaseDn = stored.BaseDn ?? string.Empty,
            BindDn = stored.BindDn ?? string.Empty,
            BindPassword = password,
            AdminGroup = stored.AdminGroup ?? string.Empty,
            AllowLocalFallback = stored.AllowLocalFallback,
            TimeoutSeconds = stored.TimeoutSeconds
        };
    }

    private static void ApplyAdRequest(
        AdOptions target,
        AdSettingsUpdateRequest request,
        out bool passwordRequired)
    {
        var previousHost = target.Host;
        var previousPort = target.EffectivePort;
        var previousSsl = target.UseSsl;
        var previousStartTls = target.UseStartTls;
        var previousBindDn = target.BindDn;

        target.Enabled = request.Enabled;
        target.Host = (request.Host ?? string.Empty).Trim();
        target.Port = request.Port;
        target.UseSsl = request.UseSsl;
        target.UseStartTls = request.UseStartTls;
        target.BaseDn = (request.BaseDn ?? string.Empty).Trim();
        target.BindDn = (request.BindDn ?? string.Empty).Trim();

        // Boş parola, mevcut kayıtlı parolanın korunması anlamına gelir. Hedef
        // değiştiyse korunmaz: konsola erişen biri adresi kendi sunucusuyla
        // değiştirip "Bağlantıyı test et" diyerek, ekranda hiç gösterilmeyen
        // hizmet hesabı parolasını kendi sunucusuna gönderttirebiliyordu.
        var targetChanged =
            !string.Equals(previousHost?.Trim(), target.Host, StringComparison.OrdinalIgnoreCase) ||
            previousPort != target.EffectivePort ||
            previousSsl != target.UseSsl ||
            previousStartTls != target.UseStartTls ||
            !string.Equals(previousBindDn?.Trim(), target.BindDn, StringComparison.OrdinalIgnoreCase);

        passwordRequired = false;
        if (!string.IsNullOrEmpty(request.BindPassword))
        {
            target.BindPassword = request.BindPassword;
        }
        else if (targetChanged && !string.IsNullOrEmpty(target.BindPassword))
        {
            target.BindPassword = string.Empty;
            passwordRequired = true;
        }

        target.AdminGroup = (request.AdminGroup ?? string.Empty).Trim();
        target.AllowLocalFallback = request.AllowLocalFallback;
        target.TimeoutSeconds = request.TimeoutSeconds;

        // Sertifika doğrulamasını devre dışı bırakma ve şifresiz LDAP izni
        // yalnızca appsettings.json üzerinden yönetilir; konsol bu değerleri
        // değiştiremez.
    }

    private static void NormalizeStoredAdSettings(StoredAdSettings stored)
    {
        stored.Host = Truncate(stored.Host?.Trim() ?? string.Empty, 255);
        stored.BaseDn = Truncate(stored.BaseDn?.Trim() ?? string.Empty, 1024);
        stored.BindDn = Truncate(stored.BindDn?.Trim() ?? string.Empty, 1024);
        stored.AdminGroup = Truncate(stored.AdminGroup?.Trim() ?? string.Empty, 1024);
        stored.Port = Math.Clamp(stored.Port, 0, 65_535);
        stored.TimeoutSeconds = Math.Clamp(stored.TimeoutSeconds, 3, 60);

        if (stored.ProtectedBindPassword?.Length > 16_384)
        {
            stored.ProtectedBindPassword = string.Empty;
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private async Task CreateInitialDataAsync(CancellationToken cancellationToken)
    {
        var generatedItems = new List<(string Label, string Value)>();
        var adminUsername = string.IsNullOrWhiteSpace(_options.AdminUsername)
            ? "admin"
            : _options.AdminUsername.Trim();

        string adminPassword;
        if (string.IsNullOrWhiteSpace(_options.AdminPassword))
        {
            adminPassword = PasswordHasher.GenerateSecret(18);
            generatedItems.Add(("Admin şifre", adminPassword));
        }
        else
        {
            adminPassword = _options.AdminPassword;
        }

        string agentApiKey;
        if (string.IsNullOrWhiteSpace(_options.AgentApiKey))
        {
            agentApiKey = PasswordHasher.GenerateSecret(32);
            generatedItems.Add(("Ajan API anahtarı", agentApiKey));
        }
        else
        {
            agentApiKey = _options.AgentApiKey;
        }

        // Varsayılan ürünler ilk kurulum anında oluşturulmuş sayılır; konsoldaki
        // "Güncellendi" sütunu aksi halde boş görünür.
        var createdAtUtc = DateTimeOffset.UtcNow;
        var defaultProducts = DefaultProductCatalog.Create().ToList();
        foreach (var product in defaultProducts)
        {
            product.UpdatedAtUtc = createdAtUtc;
        }

        _data = new StoredServerData
        {
            AdminUsername = adminUsername,
            AdminPassword = PasswordHasher.Hash(adminPassword),
            AgentApiKeyHash = PasswordHasher.HashAgentApiKey(agentApiKey),
            ReportIntervalSeconds = DefaultProductCatalog.DefaultReportIntervalSeconds,
            OfflineThresholdMinutes = DefaultProductCatalog.DefaultOfflineThresholdMinutes,
            HistoryLimit = DefaultProductCatalog.DefaultHistoryLimit,
            ConfigVersion = DefaultProductCatalog.DefaultConfigVersion,
            Products = defaultProducts,
            UpdatedAtUtc = createdAtUtc
        };

        await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);

        if (generatedItems.Count > 0)
        {
            var bootstrapPath = BootstrapCredentialsPath;
            var builder = new StringBuilder()
                .AppendLine("BerTool Sunucu - İlk Kurulum Bilgileri")
                .AppendLine($"Oluşturulma: {DateTimeOffset.Now:dd.MM.yyyy HH:mm:ss}")
                .AppendLine($"Admin kullanıcı: {adminUsername}");

            foreach (var item in generatedItems)
            {
                builder.AppendLine($"{item.Label}: {item.Value}");
            }

            builder.AppendLine()
                .AppendLine("Bu dosyayı güvenli bir yere kopyalayıp sunucudan silin.");

            // Linux'ta dosyayı yalnızca sunucuyu çalıştıran hesap okuyabilir.
            // Windows'ta veri klasörü kullanıcı profilinin izinlerini devralır.
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
            {
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var writer = new StreamWriter(
                bootstrapPath,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                fileOptions))
            {
                await writer.WriteAsync(builder, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogWarning(
                "İlk kurulum kimlik bilgileri oluşturuldu. Dosya: {BootstrapPath}. İçeriği güvenli bir yere taşıyıp dosyayı silin.",
                bootstrapPath);
        }

        _logger.LogInformation("Varsayılan ürün tanımları ve sunucu ayarları oluşturuldu.");
    }

    private void ValidateLoadedData(StoredServerData data)
    {
        if (string.IsNullOrWhiteSpace(data.AdminUsername) || data.AdminPassword is null)
        {
            throw new InvalidOperationException("Sunucu yapılandırmasında yönetici bilgileri eksik.");
        }

        if (string.IsNullOrWhiteSpace(data.AgentApiKeyHash))
        {
            throw new InvalidOperationException("Sunucu yapılandırmasında ajan API anahtarı eksik.");
        }

        data.AdminUsername = data.AdminUsername.Trim();
        if (data.AdminUsername.Length > 256)
        {
            data.AdminUsername = data.AdminUsername[..256];
        }

        data.Products = (data.Products ?? new List<ProductDefinitionDto>())
            .Where(product => product is not null)
            .ToList();
        data.PreviousAgentApiKeys = (data.PreviousAgentApiKeys ?? new List<StoredPreviousAgentKey>())
            .Where(previous => previous is not null && !string.IsNullOrWhiteSpace(previous.Hash))
            .ToList();
        data.RevokedSessions = (data.RevokedSessions ?? new List<StoredRevokedSession>())
            .Where(session => session is not null && !string.IsNullOrWhiteSpace(session.Id))
            .ToList();
        data.ReportIntervalSeconds = Math.Clamp(data.ReportIntervalSeconds, 30, 86_400);
        data.OfflineThresholdMinutes = Math.Clamp(data.OfflineThresholdMinutes, 1, MaxOfflineThresholdMinutes);
        data.HistoryLimit = Math.Clamp(data.HistoryLimit, 5, 500);
        data.ConfigVersion = Math.Max(1, data.ConfigVersion);
        data.SessionVersion = Math.Max(1, data.SessionVersion);

        foreach (var product in data.Products)
        {
            product.ServiceNames = (product.ServiceNames ?? new List<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList();
            product.DisplayName = product.DisplayName?.Trim() ?? string.Empty;
            product.Id = product.Id?.Trim() ?? string.Empty;
        }

        data.Products.RemoveAll(product =>
            string.IsNullOrWhiteSpace(product.Id) ||
            string.IsNullOrWhiteSpace(product.DisplayName));

        var seenProductIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        data.Products.RemoveAll(product => !seenProductIds.Add(product.Id));
        data.Policy = NormalizeLoadedPolicy(data.Policy);
    }

    private async Task LoadMachinesAsync(CancellationToken cancellationToken)
    {
        _machines.Clear();

        foreach (var filePath in Directory.EnumerateFiles(_machinesDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var fileInfo = new FileInfo(filePath);
                if (fileInfo.Length > MaxStoredMachineFileBytes)
                {
                    _logger.LogWarning("Boyut sınırını aşan makine kaydı atlandı: {FilePath}", filePath);
                    continue;
                }

                StoredMachine? record;
                await using (var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 16 * 1024,
                    useAsync: true))
                {
                    record = await JsonSerializer
                        .DeserializeAsync<StoredMachine>(stream, MachineJsonOptions, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (record is null ||
                    string.IsNullOrWhiteSpace(record.MachineId) ||
                    !MachineIdPattern.IsMatch(record.MachineId) ||
                    record.LatestReport is null)
                {
                    _logger.LogWarning("Geçersiz makine kaydı atlandı: {FilePath}", filePath);
                    continue;
                }

                record.MachineId = record.MachineId.ToLowerInvariant();
                NormalizeStoredReport(record.LatestReport);
                if (record.LastSeenUtc == default)
                {
                    record.LastSeenUtc = record.LatestReport.CollectedAtUtc;
                }

                if (record.FirstSeenUtc == default)
                {
                    record.FirstSeenUtc = record.LastSeenUtc;
                }

                record.History = (record.History ?? new List<MachineHistoryEntryDto>())
                    .Where(item => item is not null)
                    .OrderBy(item => item.ReceivedAtUtc)
                    .ToList();

                if (record.History.Count > _data.HistoryLimit)
                {
                    record.History.RemoveRange(0, record.History.Count - _data.HistoryLimit);
                }

                _machines[record.MachineId] = record;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Makine kaydı okunamadı, atlandı: {FilePath}", filePath);
            }
        }
    }

    private async Task WriteMachineAsync(StoredMachine record, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_machinesDirectory);
        var filePath = Path.Combine(_machinesDirectory, $"{record.MachineId.ToLowerInvariant()}.json");
        await WriteJsonAtomicAsync(filePath, record, MachineJsonOptions, cancellationToken).ConfigureAwait(false);
    }

    private string ServerBackupFilePath => _serverFilePath + ".bak";

    /// <summary>
    /// server.json okunamazsa (ör. elle düzenleme hatası, disk hatası) son
    /// kaydedilen içeriğin aynı olan server.json.bak kullanılır. Eskiden bozuk
    /// dosya sunucunun hiç açılmamasına, dolayısıyla tüm filonun izlenememesine
    /// yol açıyordu.
    /// </summary>
    private async Task LoadServerDataAsync(CancellationToken cancellationToken)
    {
        Exception? primaryError = null;
        if (File.Exists(_serverFilePath))
        {
            try
            {
                _data = await ReadServerDataAsync(_serverFilePath, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                primaryError = exception;
                _logger.LogError(
                    exception,
                    "Sunucu yapılandırma dosyası okunamadı: {FilePath}. Yedek kopya deneniyor.",
                    _serverFilePath);
            }
        }

        if (!File.Exists(ServerBackupFilePath))
        {
            throw primaryError ?? new InvalidOperationException("Sunucu yapılandırma dosyası bulunamadı.");
        }

        try
        {
            _data = await ReadServerDataAsync(ServerBackupFilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                "Sunucu yapılandırma dosyası ve yedeği okunamadı. Veri dizinindeki server.json dosyasını kontrol edin.",
                primaryError ?? exception);
        }

        if (File.Exists(_serverFilePath))
        {
            var corruptCopy = $"{_serverFilePath}.bozuk-{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Copy(_serverFilePath, corruptCopy, overwrite: true);

            // Bozuk dosya incelenmek üzere ayrıldı; aşağıdaki kayıt server.json
            // ve yedeği sağlam içerikle yeniden yazar.
            File.Delete(_serverFilePath);
            _logger.LogWarning("Okunamayan yapılandırma dosyası incelenmek üzere saklandı: {FilePath}", corruptCopy);
        }

        await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogWarning(
            "Sunucu yapılandırması yedek kopyadan geri yüklendi: {BackupPath}. Okunamayan dosyadaki elle yapılmış değişiklikler uygulanmadı.",
            ServerBackupFilePath);
    }

    private async Task<StoredServerData> ReadServerDataAsync(string filePath, CancellationToken cancellationToken)
    {
        var json = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidOperationException($"Sunucu yapılandırma dosyası boş: {filePath}");
        }

        var data = JsonSerializer.Deserialize<StoredServerData>(json, JsonOptions)
            ?? throw new InvalidOperationException("Sunucu yapılandırma dosyası okunamadı.");
        ValidateLoadedData(data);
        return data;
    }

    /// <summary>
    /// Yarıda kesilen atomik yazmalardan kalan geçici dosyaları siler. Veri
    /// dizinini tek bir sunucu örneği kullandığı için başlangıçta güvenlidir.
    /// </summary>
    private void DeleteStaleTempFiles()
    {
        foreach (var directory in new[] { _dataDirectory, _machinesDirectory })
        {
            try
            {
                foreach (var tempFile in Directory.EnumerateFiles(directory, "*.json.*.tmp", SearchOption.TopDirectoryOnly))
                {
                    File.Delete(tempFile);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(exception, "Geçici dosyalar temizlenemedi: {Directory}", directory);
            }
        }
    }

    private async Task SaveServerDataAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_dataDirectory);
        var content = JsonSerializer.SerializeToUtf8Bytes(_data, JsonOptions);
        await WriteFileAtomicAsync(
            _serverFilePath,
            (stream, token) => stream.WriteAsync(content, token).AsTask(),
            durable: true,
            cancellationToken).ConfigureAwait(false);

        // Yedek, az önce yazılan içeriğin aynısıdır (bir önceki sürüm değil).
        // server.json sonradan bozulursa (elle düzenleme, disk hatası) yedekten
        // açılış son kaydedilen değişikliği (ör. sızan anahtarın iptali, şifre
        // değişikliği) geri almaz. Yedek yazılamazsa asıl kayıt geçerli kalır.
        try
        {
            await WriteFileAtomicAsync(
                ServerBackupFilePath,
                (stream, token) => stream.WriteAsync(content, token).AsTask(),
                durable: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Sunucu yapılandırmasının yedek kopyası yazılamadı: {BackupPath}", ServerBackupFilePath);
        }
    }

    private static Task WriteJsonAtomicAsync<T>(
        string filePath,
        T value,
        JsonSerializerOptions options,
        CancellationToken cancellationToken)
    {
        // Doğrudan UTF-8 akışına yazılır; büyük makine kayıtlarında on
        // binlerce karakterlik ara metin (ve büyük nesne yığını yükü) oluşmaz.
        // Makine kayıtları her raporda yeniden yazıldığından diske zorlanmaz.
        return WriteFileAtomicAsync(
            filePath,
            (stream, token) => JsonSerializer.SerializeAsync(stream, value, options, token),
            durable: false,
            cancellationToken);
    }

    /// <param name="durable">
    /// true ise içerik yeniden adlandırmadan önce diske zorlanır. server.json
    /// gibi kaybı sunucuyu açılmaz hale getiren dosyalar için kullanılır.
    /// </param>
    private static async Task WriteFileAtomicAsync(
        string filePath,
        Func<Stream, CancellationToken, Task> write,
        bool durable,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024,
                useAsync: true))
            {
                await write(stream, cancellationToken).ConfigureAwait(false);
                if (durable)
                {
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    stream.Flush(flushToDisk: true);
                }
            }

            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Geçici dosya temizliği başarısız olsa da asıl işlem sonucu değişmez.
            }
        }
    }

    private static void NormalizeStoredReport(AgentReportDto report)
    {
        report.MachineId = (report.MachineId ?? string.Empty).Trim().ToLowerInvariant();
        report.MachineName = string.IsNullOrWhiteSpace(report.MachineName) ? "Bilinmiyor" : report.MachineName.Trim();
        report.DomainOrWorkgroup = report.DomainOrWorkgroup?.Trim() ?? string.Empty;
        report.LoggedInUser = report.LoggedInUser?.Trim() ?? string.Empty;
        report.OperatingSystem = report.OperatingSystem?.Trim() ?? string.Empty;
        report.ComputerModel = report.ComputerModel?.Trim() ?? string.Empty;
        report.CpuModel = report.CpuModel?.Trim() ?? string.Empty;
        report.AgentVersion = report.AgentVersion?.Trim() ?? string.Empty;
        report.PhysicalDiskDetails = (report.PhysicalDiskDetails ?? new List<string>())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToList();
        report.IpAddresses = (report.IpAddresses ?? new List<IpAddressDto>())
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Address))
            .ToList();
        report.Services = (report.Services ?? new List<ServiceSnapshotDto>())
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Name))
            .ToList();
        foreach (var service in report.Services)
        {
            // Servis adları filo genelinde tekrar eder; bellekte tek kopya tutulur.
            service.Name = StringPool.Intern(service.Name);
            service.DisplayName = StringPool.Intern(service.DisplayName);
            service.Status = StringPool.Intern(service.Status);
        }

        report.ServiceStatuses = new List<ProductStatusDto>();
        report.BitLockerVolumes = (report.BitLockerVolumes ?? new List<BitLockerVolumeDto>())
            .Where(item => item is not null)
            .ToList();
        report.RiskReasons = (report.RiskReasons ?? new List<string>())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToList();
        report.NetworkQuality ??= new NetworkQualityDto();
    }

    private MachineSummaryDto BuildSummary(StoredMachine record, DateTimeOffset now)
    {
        var report = record.LatestReport;
        var ipAddresses = report.IpAddresses ?? new List<IpAddressDto>();
        var evaluation = GetEvaluation(record, now);
        var lastSeen = record.LastSeenUtc == default ? report.CollectedAtUtc : record.LastSeenUtc;
        var firstSeen = record.FirstSeenUtc == default ? lastSeen : record.FirstSeenUtc;
        var isOffline = now - lastSeen > TimeSpan.FromMinutes(_data.OfflineThresholdMinutes);

        return new MachineSummaryDto
        {
            MachineId = record.MachineId,
            MachineName = string.IsNullOrWhiteSpace(report.MachineName) ? "Bilinmiyor" : report.MachineName,
            DomainOrWorkgroup = report.DomainOrWorkgroup ?? string.Empty,
            LoggedInUser = report.LoggedInUser ?? string.Empty,
            OperatingSystem = report.OperatingSystem ?? string.Empty,
            ComputerModel = report.ComputerModel ?? string.Empty,
            IpAddresses = ipAddresses
                .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Address))
                .Select(item => item.Address)
                .ToList(),
            Status = isOffline ? "offline" : evaluation.IsHealthy ? "healthy" : "risky",
            StatusText = isOffline ? "Çevrimdışı" : evaluation.IsHealthy ? "Sağlıklı" : "Riskli",
            IsHealthy = evaluation.IsHealthy,
            IsOffline = isOffline,
            RiskReasons = evaluation.RiskReasons,
            Warnings = evaluation.Warnings,
            HasExceptions = evaluation.Exceptions.Count > 0,
            ProductStatuses = evaluation.ProductStatuses,
            FirstSeenUtc = firstSeen,
            LastSeenUtc = lastSeen,
            CollectedAtUtc = report.CollectedAtUtc,
            ConfigVersion = report.ConfigVersion,
            IsConfigCurrent = report.ConfigVersion == _data.ConfigVersion,
            AgentVersion = report.AgentVersion ?? string.Empty,
            UsesPreviousApiKey = UsesOutdatedApiKey(record)
        };
    }

    private static bool MatchesSearch(MachineSummaryDto item, string term)
    {
        return Contains(item.MachineName, term) ||
            Contains(item.DomainOrWorkgroup, term) ||
            Contains(item.LoggedInUser, term) ||
            Contains(item.OperatingSystem, term) ||
            Contains(item.ComputerModel, term) ||
            item.IpAddresses.Any(address => Contains(address, term)) ||
            item.RiskReasons.Any(reason => Contains(reason, term)) ||
            item.Warnings.Any(warning => Contains(warning, term)) ||
            item.ProductStatuses.Any(status =>
                Contains(status.DisplayName, term) || Contains(status.Details, term));
    }

    private static bool Contains(string? value, string foldedTerm)
    {
        return SearchText.Contains(value, foldedTerm);
    }

    private static ProductUpsertRequest NormalizeProductRequest(ProductUpsertRequest request)
    {
        var displayName = request.DisplayName?.Trim() ?? string.Empty;
        if (displayName.Length == 0)
        {
            throw new StoreValidationException("Ürün adı boş olamaz.");
        }

        if (displayName.Length > 100)
        {
            throw new StoreValidationException("Ürün adı en fazla 100 karakter olabilir.");
        }

        var services = (request.ServiceNames ?? new List<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (services.Count == 0)
        {
            throw new StoreValidationException("En az bir servis adı girilmelidir.");
        }

        if (services.Count > 20)
        {
            throw new StoreValidationException("Bir ürün için en fazla 20 servis adı tanımlanabilir.");
        }

        if (services.Any(name => name.Length > 256))
        {
            throw new StoreValidationException("Servis adları en fazla 256 karakter olabilir.");
        }

        if (request.MatchMode is not (ServiceMatchMode.All or ServiceMatchMode.Any))
        {
            throw new StoreValidationException("Geçersiz servis eşleşme modu.");
        }

        if (request.Expectation is { } expectation && !Enum.IsDefined(expectation))
        {
            throw new StoreValidationException("Geçersiz beklenen durum.");
        }

        if (request.Severity is not (null or CheckSeverity.Risk or CheckSeverity.Warning))
        {
            throw new StoreValidationException(
                "Ürün için \"riskli say\" veya \"yalnızca uyarı\" seçilmelidir. Hiç değerlendirmemek için ürünü pasif yapın.");
        }

        return new ProductUpsertRequest
        {
            DisplayName = displayName,
            ServiceNames = services,
            MatchMode = request.MatchMode,
            Expectation = request.Expectation,
            Severity = request.Severity,
            Enabled = request.Enabled,
            SortOrder = request.SortOrder
        };
    }

    private void EnsureUniqueProductName(string displayName, string? excludedProductId)
    {
        var exists = _data.Products.Any(product =>
            !string.Equals(product.Id, excludedProductId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(product.DisplayName, displayName, StringComparison.CurrentCultureIgnoreCase));

        if (exists)
        {
            throw new StoreValidationException("Bu ada sahip bir ürün zaten var.");
        }
    }

    private string CreateUniqueProductId(string displayName)
    {
        var slug = CreateSlug(displayName);
        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "urun";
        }

        if (slug.Length > 48)
        {
            slug = slug[..48].Trim('-');
        }

        var candidate = slug;
        var suffix = 2;
        while (_data.Products.Any(product => string.Equals(product.Id, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{slug}-{suffix++}";
        }

        return candidate;
    }

    private static string CreateSlug(string value)
    {
        var normalized = value
            .Replace('ı', 'i')
            .Replace('İ', 'I')
            .Replace('ş', 's')
            .Replace('Ş', 'S')
            .Replace('ğ', 'g')
            .Replace('Ğ', 'G')
            .Replace('ü', 'u')
            .Replace('Ü', 'U')
            .Replace('ö', 'o')
            .Replace('Ö', 'O')
            .Replace('ç', 'c')
            .Replace('Ç', 'C')
            .Normalize(NormalizationForm.FormD);

        var builder = new StringBuilder();
        foreach (var character in normalized)
        {
            if (character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else if (character is ' ' or '-' or '_')
            {
                if (builder.Length > 0 && builder[^1] != '-')
                {
                    builder.Append('-');
                }
            }
        }

        return builder.ToString().Trim('-');
    }

    internal static ProductDefinitionDto CloneProduct(ProductDefinitionDto product)
    {
        return new ProductDefinitionDto
        {
            Id = product.Id,
            DisplayName = product.DisplayName,
            ServiceNames = product.ServiceNames.ToList(),
            MatchMode = product.MatchMode,
            Expectation = product.Expectation,
            Severity = product.Severity,
            Enabled = product.Enabled,
            SortOrder = product.SortOrder,
            UpdatedAtUtc = product.UpdatedAtUtc
        };
    }

    private Task<AdminSettingsDto> GetAdminSettingsSnapshotUnsafeAsync()
    {
        return Task.FromResult(CreateAdminSettingsSnapshotUnsafe());
    }

    private AdminSettingsDto CreateAdminSettingsSnapshotUnsafe()
    {
        var activePreviousKeys = GetActivePreviousKeys(DateTimeOffset.UtcNow);
        var outdatedKeyMachines = 0;
        if (_data.AgentApiKeyRotatedUtc is not null)
        {
            foreach (var record in _machines.Values)
            {
                if (UsesOutdatedApiKey(record))
                {
                    outdatedKeyMachines++;
                }
            }
        }

        return new AdminSettingsDto
        {
            AdminUsername = _data.AdminUsername,
            ReportIntervalSeconds = _data.ReportIntervalSeconds,
            OfflineThresholdMinutes = _data.OfflineThresholdMinutes,
            HistoryLimit = _data.HistoryLimit,
            ConfigVersion = _data.ConfigVersion,
            AgentApiKeyConfigured = !string.IsNullOrWhiteSpace(_data.AgentApiKeyHash),
            PreviousAgentApiKeyExpiresUtc = activePreviousKeys.Count > 0 ? activePreviousKeys[^1].ExpiresUtc : null,
            PreviousAgentApiKeyEarliestExpiresUtc = activePreviousKeys.Count > 0 ? activePreviousKeys[0].ExpiresUtc : null,
            PreviousAgentApiKeyCount = activePreviousKeys.Count,
            MachinesUsingPreviousApiKey = outdatedKeyMachines,
            BootstrapCredentialsPresent = File.Exists(BootstrapCredentialsPath),
            Ad = GetAdStatus(),
            ServerTimeUtc = DateTimeOffset.UtcNow
        };
    }
}

internal sealed class StoreValidationException : Exception
{
    public StoreValidationException(string message) : base(message)
    {
    }
}

internal sealed class StoreNotFoundException : Exception
{
    public StoreNotFoundException(string message) : base(message)
    {
    }
}

internal sealed class StoreUnauthorizedException : Exception
{
    public StoreUnauthorizedException(string message) : base(message)
    {
    }
}
