using BerTool.Shared.Contracts;
using BerTool.Shared.Products;
using System.Security.Cryptography;

namespace BerTool.Server.Storage;

/// <summary>Güvenlik politikası, istisnalar ve makineye özel ajan yapılandırması.</summary>
internal sealed partial class ServerStore
{
    private const int MaxExceptions = 500;
    private const int MaxExemptModels = 50;
    private const int MaxPatternLength = 256;
    private const int MaxReasonLength = 300;
    private const int PreviewNameLimit = 20;

    /// <param name="machineId">
    /// 1.7.0+ ajanın bildirdiği makine kimliği. Bilinen makinede istisnalar
    /// uygulanmış sonuç döner; istisna listesinin kendisi hiçbir zaman ajana
    /// gönderilmez (API anahtarını standart kullanıcılar da okuyabilir).
    /// Kimlik yoksa istemci eski ajandır.
    /// </param>
    public async Task<AgentConfigurationDto> GetAgentConfigurationAsync(
        CancellationToken cancellationToken = default,
        string? machineId = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var supportsPolicy = machineId is not null && MachineIdPattern.IsMatch(machineId);
            IEnumerable<ProductDefinitionDto> products;
            BitLockerPolicyDto? bitLocker = null;

            if (!supportsPolicy)
            {
                // Eski ajan yalnızca "çalışmıyorsa riskli" kuralını bilir. Başka
                // kuralı olan ürünü gönderirsek kullanıcıya yanlış risk gösterir;
                // sunucu bu ürünleri kendi başına doğru değerlendirir.
                products = _data.Products.Where(product =>
                    product.Enabled &&
                    product.Expectation == ServiceExpectation.Running &&
                    product.Severity == CheckSeverity.Risk);
            }
            else if (_machines.TryGetValue(machineId!, out var record))
            {
                var effective = PolicyEngine.Resolve(
                    record.LatestReport,
                    _data.Products,
                    _data.Policy,
                    DateTimeOffset.UtcNow);
                products = effective.Products.Where(product => product.Severity != CheckSeverity.Ignore);
                bitLocker = effective.BitLocker.Clone();
            }
            else
            {
                products = _data.Products.Where(product => product.Enabled);
                bitLocker = _data.Policy.BitLocker.Clone();
            }

            return new AgentConfigurationDto
            {
                ConfigVersion = _data.ConfigVersion,
                ReportIntervalSeconds = _data.ReportIntervalSeconds,
                OfflineThresholdMinutes = _data.OfflineThresholdMinutes,
                Products = products
                    .OrderBy(product => product.SortOrder)
                    .ThenBy(product => product.DisplayName, StringComparer.CurrentCulture)
                    .Select(CloneProduct)
                    .ToList(),
                BitLocker = bitLocker
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SecurityPolicyDto> GetPolicyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return CreatePolicyViewUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SecurityPolicyDto> UpdateBitLockerPolicyAsync(
        BitLockerPolicyDto request,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeBitLockerPolicy(request);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!AreEqual(_data.Policy.BitLocker, normalized))
            {
                await SavePolicyUnsafeAsync(
                    new StoredSecurityPolicy { BitLocker = normalized, Exceptions = _data.Policy.Exceptions },
                    cancellationToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "BitLocker politikası güncellendi. Etkin: {Enabled}, kabul edilen yöntemler: {Methods}, yalnızca sistem sürücüsü: {SystemOnly}, yapılandırma sürümü: {ConfigVersion}",
                    normalized.Enabled,
                    string.Join(", ", normalized.AcceptedMethods),
                    normalized.SystemDriveOnly,
                    _data.ConfigVersion);
            }

            return CreatePolicyViewUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <param name="exceptionId">null: yeni istisna.</param>
    public async Task<SecurityPolicyDto> SaveExceptionAsync(
        string? exceptionId,
        PolicyExceptionUpsertRequest request,
        string updatedBy,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var existing = exceptionId is null ? null : FindExceptionUnsafe(exceptionId);
            if (existing is null && _data.Policy.Exceptions.Count >= MaxExceptions)
            {
                throw new StoreValidationException($"En fazla {MaxExceptions} istisna tanımlanabilir.");
            }

            var normalized = NormalizeException(request, existing, now);
            normalized.UpdatedBy = Truncate(updatedBy.Trim(), 256);

            await SavePolicyUnsafeAsync(
                WithException(_data.Policy, normalized),
                cancellationToken).ConfigureAwait(false);
            _logger.LogInformation(
                "Güvenlik istisnası kaydedildi: {ExceptionId}. Kapsam: {Scope} {Pattern}, hedef: {Targets}, etki: {Effect}, bitiş: {ExpiresUtc}, kaydeden: {UpdatedBy}",
                normalized.Id,
                normalized.Scope,
                normalized.Pattern,
                string.Join(", ", normalized.Targets),
                normalized.Effect,
                normalized.ExpiresUtc,
                normalized.UpdatedBy);

            return CreatePolicyViewUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SecurityPolicyDto> DeleteExceptionAsync(
        string exceptionId,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = FindExceptionUnsafe(exceptionId);
            await SavePolicyUnsafeAsync(
                new StoredSecurityPolicy
                {
                    BitLocker = _data.Policy.BitLocker,
                    Exceptions = _data.Policy.Exceptions.Where(item => item.Id != existing.Id).ToList()
                },
                cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Güvenlik istisnası silindi: {ExceptionId}", existing.Id);
            return CreatePolicyViewUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Taslak değişikliği kaydetmeden bütün makinelerin son raporuna uygular ve
    /// kaç makinenin durumunun değişeceğini hesaplar.
    /// </summary>
    public async Task<PolicyPreviewDto> PreviewPolicyAsync(
        PolicyPreviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var products = request.Product is null
                ? _data.Products
                : CreateDraftProductsUnsafe(request.ProductId, request.Product);
            var policy = new StoredSecurityPolicy
            {
                BitLocker = request.BitLocker is null
                    ? _data.Policy.BitLocker
                    : NormalizeBitLockerPolicy(request.BitLocker),
                Exceptions = _data.Policy.Exceptions
            };
            if (request.Exception is not null)
            {
                var existing = string.IsNullOrWhiteSpace(request.ExceptionId)
                    ? null
                    : FindExceptionUnsafe(request.ExceptionId);
                policy = WithException(policy, NormalizeException(request.Exception, existing, now));
            }

            var preview = new PolicyPreviewDto { Total = _machines.Count };
            foreach (var record in _machines.Values.OrderBy(
                item => item.LatestReport.MachineName,
                StringComparer.CurrentCultureIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var current = GetEvaluation(record, now);
                var draft = PolicyEngine.Evaluate(record.LatestReport, products, policy, now);
                preview.CurrentRisky += current.IsHealthy ? 0 : 1;
                preview.NewRisky += draft.IsHealthy ? 0 : 1;
                preview.CurrentWarning += current.Warnings.Count > 0 ? 1 : 0;
                preview.NewWarning += draft.Warnings.Count > 0 ? 1 : 0;

                if (!current.RiskReasons.SequenceEqual(draft.RiskReasons) ||
                    !current.Warnings.SequenceEqual(draft.Warnings))
                {
                    preview.AffectedCount++;
                }

                if (current.IsHealthy == draft.IsHealthy)
                {
                    continue;
                }

                var names = draft.IsHealthy ? preview.BecomesHealthy : preview.BecomesRisky;
                if (names.Count < PreviewNameLimit)
                {
                    names.Add(record.LatestReport.MachineName);
                }

                if (draft.IsHealthy)
                {
                    preview.BecomesHealthyCount++;
                }
                else
                {
                    preview.BecomesRiskyCount++;
                }
            }

            return preview;
        }
        finally
        {
            _gate.Release();
        }
    }

    private MachineEvaluation GetEvaluation(StoredMachine record, DateTimeOffset now)
    {
        // Rapor, ürün tanımları ve politika değişmediyse önceki sonuç
        // kullanılır; pano her istekte bütün filoyu yeniden değerlendirmez.
        if (record.Evaluation is { } cached &&
            cached.IsValidFor(record.LatestReport, _data.Products, _data.Policy, now))
        {
            return cached;
        }

        var evaluation = PolicyEngine.Evaluate(record.LatestReport, _data.Products, _data.Policy, now);
        ApplyEvaluation(record, evaluation);
        return evaluation;
    }

    /// <summary>
    /// Sonucu kayda işler. Rapordaki sağlık alanları da eşitlenir; aksi halde
    /// ajanın eski politikaya göre gönderdiği değerler konsolla çelişirdi.
    /// </summary>
    private static void ApplyEvaluation(StoredMachine record, MachineEvaluation evaluation)
    {
        record.Evaluation = evaluation;

        var report = record.LatestReport;
        report.ServiceStatuses = evaluation.ProductStatuses;
        report.IsHealthy = evaluation.IsHealthy;
        var volumes = report.BitLockerVolumes ?? new List<BitLockerVolumeDto>();
        for (var index = 0; index < volumes.Count && index < evaluation.BitLocker.Volumes.Count; index++)
        {
            volumes[index].IsHealthy = evaluation.BitLocker.Volumes[index].Level is CheckLevel.Ok or CheckLevel.Ignored;
        }
    }

    private async Task SavePolicyUnsafeAsync(StoredSecurityPolicy policy, CancellationToken cancellationToken)
    {
        var previousPolicy = _data.Policy;
        var previousVersion = _data.ConfigVersion;
        _data.Policy = policy;
        _data.ConfigVersion++;
        _data.UpdatedAtUtc = DateTimeOffset.UtcNow;

        try
        {
            await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _data.Policy = previousPolicy;
            _data.ConfigVersion = previousVersion;
            throw;
        }
    }

    private SecurityPolicyDto CreatePolicyViewUnsafe()
    {
        var now = DateTimeOffset.UtcNow;
        return new SecurityPolicyDto
        {
            BitLocker = _data.Policy.BitLocker.Clone(),
            KnownBitLockerMethods = BitLockerRules.KnownMethods.ToList(),
            ConfigVersion = _data.ConfigVersion,
            Exceptions = _data.Policy.Exceptions
                .OrderByDescending(item => item.UpdatedAtUtc)
                .Select(item => new PolicyExceptionViewDto
                {
                    Id = item.Id,
                    Scope = item.Scope,
                    Pattern = item.Pattern,
                    MachineName = item.MachineName,
                    Targets = item.Targets.ToList(),
                    Effect = item.Effect,
                    Reason = item.Reason,
                    ExpiresUtc = item.ExpiresUtc,
                    CreatedAtUtc = item.CreatedAtUtc,
                    UpdatedAtUtc = item.UpdatedAtUtc,
                    UpdatedBy = item.UpdatedBy,
                    Expired = PolicyEngine.IsExpired(item, now),
                    MatchingMachineCount = _machines.Values.Count(record =>
                        PolicyEngine.Matches(item, record.LatestReport))
                })
                .ToList()
        };
    }

    private PolicyExceptionDto FindExceptionUnsafe(string exceptionId)
    {
        return _data.Policy.Exceptions.FirstOrDefault(item =>
                string.Equals(item.Id, exceptionId, StringComparison.OrdinalIgnoreCase))
            ?? throw new StoreNotFoundException("İstisna bulunamadı.");
    }

    private static StoredSecurityPolicy WithException(StoredSecurityPolicy policy, PolicyExceptionDto exception)
    {
        return new StoredSecurityPolicy
        {
            BitLocker = policy.BitLocker,
            Exceptions = policy.Exceptions
                .Where(item => item.Id != exception.Id)
                .Append(exception)
                .ToList()
        };
    }

    private static StoredSecurityPolicy RemoveProductFromExceptions(StoredSecurityPolicy policy, string productId)
    {
        var target = PolicyExceptionDto.ProductTargetPrefix + productId;
        if (!policy.Exceptions.Any(item => item.Targets.Contains(target, StringComparer.OrdinalIgnoreCase)))
        {
            return policy;
        }

        var exceptions = new List<PolicyExceptionDto>();
        foreach (var item in policy.Exceptions)
        {
            var targets = item.Targets
                .Where(value => !string.Equals(value, target, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (targets.Count > 0)
            {
                var copy = CloneException(item);
                copy.Targets = targets;
                exceptions.Add(copy);
            }
        }

        return new StoredSecurityPolicy { BitLocker = policy.BitLocker, Exceptions = exceptions };
    }

    private List<ProductDefinitionDto> CreateDraftProductsUnsafe(string? productId, ProductUpsertRequest request)
    {
        var normalized = NormalizeProductRequest(request);
        var existing = string.IsNullOrWhiteSpace(productId)
            ? null
            : _data.Products.FirstOrDefault(product =>
                string.Equals(product.Id, productId, StringComparison.OrdinalIgnoreCase))
                ?? throw new StoreNotFoundException("Ürün tanımı bulunamadı.");

        var draft = new ProductDefinitionDto
        {
            // Yeni ürünün kimliği henüz yoktur; gerçek kimliklerle çakışmaz.
            Id = existing?.Id ?? "#taslak",
            DisplayName = normalized.DisplayName,
            ServiceNames = normalized.ServiceNames,
            MatchMode = normalized.MatchMode,
            Expectation = normalized.Expectation ?? existing?.Expectation ?? ServiceExpectation.Running,
            Severity = normalized.Severity ?? existing?.Severity ?? CheckSeverity.Risk,
            Enabled = normalized.Enabled,
            SortOrder = normalized.SortOrder
        };

        return _data.Products
            .Where(product => !ReferenceEquals(product, existing))
            .Append(draft)
            .ToList();
    }

    private static PolicyExceptionDto CloneException(PolicyExceptionDto item)
    {
        return new PolicyExceptionDto
        {
            Id = item.Id,
            Scope = item.Scope,
            Pattern = item.Pattern,
            MachineName = item.MachineName,
            Targets = item.Targets.ToList(),
            Effect = item.Effect,
            Reason = item.Reason,
            ExpiresUtc = item.ExpiresUtc,
            CreatedAtUtc = item.CreatedAtUtc,
            UpdatedAtUtc = item.UpdatedAtUtc,
            UpdatedBy = item.UpdatedBy
        };
    }

    private PolicyExceptionDto NormalizeException(
        PolicyExceptionUpsertRequest request,
        PolicyExceptionDto? existing,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Enum.IsDefined(request.Scope))
        {
            throw new StoreValidationException("Geçersiz istisna kapsamı.");
        }

        if (request.Effect is not (CheckSeverity.Ignore or CheckSeverity.Warning))
        {
            throw new StoreValidationException("İstisna etkisi \"yok say\" veya \"yalnızca uyarı\" olmalıdır.");
        }

        var pattern = (request.Pattern ?? string.Empty).Trim();
        if (pattern.Length is 0 or > MaxPatternLength)
        {
            throw new StoreValidationException(
                $"İstisnanın uygulanacağı makine veya desen girilmelidir (en fazla {MaxPatternLength} karakter).");
        }

        var machineName = string.Empty;
        if (request.Scope == PolicyExceptionScope.Machine)
        {
            pattern = pattern.ToLowerInvariant();
            if (_machines.TryGetValue(pattern, out var record))
            {
                machineName = record.LatestReport.MachineName;
            }
            else if (existing is not null &&
                string.Equals(existing.Pattern, pattern, StringComparison.OrdinalIgnoreCase))
            {
                // Makine kaydı silinmiş olabilir; istisna yine de düzenlenebilir.
                machineName = existing.MachineName;
            }
            else
            {
                throw new StoreValidationException("İstisna için seçilen makine bulunamadı.");
            }
        }
        else if (pattern.All(character => character is '*' or '?'))
        {
            throw new StoreValidationException(
                "Bütün makineleri kapsayan bir istisna oluşturulamaz. Bunun yerine ürünün etkisini veya BitLocker kuralını değiştirin.");
        }

        var requestedTargets = (request.Targets ?? new List<string>())
            .Where(target => !string.IsNullOrWhiteSpace(target))
            .Select(target => target.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (requestedTargets.Count == 0)
        {
            throw new StoreValidationException("İstisnanın hangi kontrole uygulanacağı seçilmelidir.");
        }

        var targets = requestedTargets.Contains(PolicyExceptionDto.AllTargets)
            ? new List<string> { PolicyExceptionDto.AllTargets }
            : requestedTargets.Select(NormalizeTarget).ToList();

        var reason = (request.Reason ?? string.Empty).Trim();
        if (reason.Length is 0 or > MaxReasonLength)
        {
            throw new StoreValidationException(
                $"İstisnanın gerekçesi yazılmalıdır (en fazla {MaxReasonLength} karakter).");
        }

        // Süresi geçmiş bir istisna, bitiş tarihi aynı bırakılarak düzenlenebilir.
        if (request.ExpiresUtc is { } expires && expires <= now && expires != existing?.ExpiresUtc)
        {
            throw new StoreValidationException("İstisnanın bitiş zamanı gelecekte olmalıdır.");
        }

        return new PolicyExceptionDto
        {
            Id = existing?.Id ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(),
            Scope = request.Scope,
            Pattern = pattern,
            MachineName = machineName,
            Targets = targets,
            Effect = request.Effect,
            Reason = reason,
            ExpiresUtc = request.ExpiresUtc,
            CreatedAtUtc = existing?.CreatedAtUtc ?? now,
            UpdatedAtUtc = now,
            UpdatedBy = existing?.UpdatedBy ?? string.Empty
        };
    }

    private string NormalizeTarget(string target)
    {
        if (string.Equals(target, PolicyExceptionDto.BitLockerTarget, StringComparison.OrdinalIgnoreCase))
        {
            return PolicyExceptionDto.BitLockerTarget;
        }

        if (target.StartsWith(PolicyExceptionDto.ProductTargetPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var productId = target[PolicyExceptionDto.ProductTargetPrefix.Length..];
            var product = _data.Products.FirstOrDefault(item =>
                string.Equals(item.Id, productId, StringComparison.OrdinalIgnoreCase));
            if (product is not null)
            {
                return PolicyExceptionDto.ProductTargetPrefix + product.Id;
            }
        }

        throw new StoreValidationException("İstisna, artık bulunmayan bir kontrole işaret ediyor.");
    }

    private static BitLockerPolicyDto NormalizeBitLockerPolicy(BitLockerPolicyDto request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var severities = new[]
        {
            request.UnencryptedSeverity,
            request.WeakMethodSeverity,
            request.SuspendedSeverity,
            request.IncompleteSeverity,
            request.UnreadableSeverity
        };
        if (severities.Any(severity => !Enum.IsDefined(severity)))
        {
            throw new StoreValidationException("Geçersiz BitLocker kural değeri.");
        }

        var requestedMethods = (request.AcceptedMethods ?? new List<string>())
            .Where(method => !string.IsNullOrWhiteSpace(method))
            .Select(method => method.Trim())
            .ToList();
        var unknownMethod = requestedMethods.FirstOrDefault(method =>
            !BitLockerRules.KnownMethods.Contains(method, StringComparer.OrdinalIgnoreCase));
        if (unknownMethod is not null)
        {
            throw new StoreValidationException($"Bilinmeyen BitLocker şifreleme yöntemi: {Truncate(unknownMethod, 64)}");
        }

        if (request.Enabled && requestedMethods.Count == 0 && request.WeakMethodSeverity != CheckSeverity.Ignore)
        {
            throw new StoreValidationException("Kabul edilen en az bir şifreleme yöntemi seçilmelidir.");
        }

        var models = (request.ExemptModels ?? new List<string>())
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Select(model => model.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (models.Count > MaxExemptModels || models.Any(model => model.Length is < 2 or > 100))
        {
            throw new StoreValidationException(
                $"En fazla {MaxExemptModels} muaf model tanımlanabilir; her biri 2 ile 100 karakter arasında olmalıdır.");
        }

        var normalized = request.Clone();
        normalized.AcceptedMethods = BitLockerRules.KnownMethods
            .Where(method => requestedMethods.Contains(method, StringComparer.OrdinalIgnoreCase))
            .ToList();
        normalized.ExemptModels = models;
        return normalized;
    }

    private static bool AreEqual(BitLockerPolicyDto left, BitLockerPolicyDto right)
    {
        return left.Enabled == right.Enabled &&
            left.SystemDriveOnly == right.SystemDriveOnly &&
            left.UnencryptedSeverity == right.UnencryptedSeverity &&
            left.WeakMethodSeverity == right.WeakMethodSeverity &&
            left.SuspendedSeverity == right.SuspendedSeverity &&
            left.IncompleteSeverity == right.IncompleteSeverity &&
            left.UnreadableSeverity == right.UnreadableSeverity &&
            left.AcceptedMethods.SequenceEqual(right.AcceptedMethods, StringComparer.Ordinal) &&
            left.ExemptModels.SequenceEqual(right.ExemptModels, StringComparer.Ordinal);
    }

    /// <summary>
    /// Elle düzenlenmiş veya eski server.json içindeki politikayı kullanılabilir
    /// hale getirir. Geçersiz BitLocker kuralı varsayılana (en sıkı) döner;
    /// eksik istisna atlanır. İkisi de güvenli tarafta hata yapar.
    /// </summary>
    private StoredSecurityPolicy NormalizeLoadedPolicy(StoredSecurityPolicy? policy)
    {
        var bitLocker = new BitLockerPolicyDto();
        if (policy?.BitLocker is { } stored)
        {
            try
            {
                bitLocker = NormalizeBitLockerPolicy(stored);
            }
            catch (StoreValidationException exception)
            {
                _logger.LogWarning(
                    "Kayıtlı BitLocker politikası geçersiz, varsayılan kurallar kullanılıyor: {Error}",
                    exception.Message);
            }
        }

        var exceptions = new List<PolicyExceptionDto>();
        foreach (var item in policy?.Exceptions ?? new List<PolicyExceptionDto>())
        {
            var targets = (item?.Targets ?? new List<string>())
                .Where(target => !string.IsNullOrWhiteSpace(target))
                .ToList();
            if (item is null ||
                string.IsNullOrWhiteSpace(item.Id) ||
                string.IsNullOrWhiteSpace(item.Pattern) ||
                targets.Count == 0 ||
                !Enum.IsDefined(item.Scope) ||
                item.Effect is not (CheckSeverity.Ignore or CheckSeverity.Warning) ||
                exceptions.Any(existing => existing.Id == item.Id))
            {
                _logger.LogWarning("Geçersiz güvenlik istisnası atlandı: {ExceptionId}", item?.Id);
                continue;
            }

            item.Targets = targets;
            item.Reason ??= string.Empty;
            item.MachineName ??= string.Empty;
            item.UpdatedBy ??= string.Empty;
            exceptions.Add(item);
        }

        return new StoredSecurityPolicy { BitLocker = bitLocker, Exceptions = exceptions };
    }
}
