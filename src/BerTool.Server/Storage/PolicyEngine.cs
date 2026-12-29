using BerTool.Shared.Contracts;
using BerTool.Shared.Products;
using System.IO.Enumeration;

namespace BerTool.Server.Storage;

/// <summary>
/// Güvenlik politikasını ve makineye özel istisnaları bir rapora uygular.
/// Durumsuzdur; kayıtlı politika kadar, konsolun önizlediği taslak politika
/// için de kullanılır.
/// </summary>
internal static class PolicyEngine
{
    private const string ExemptStatusText = "Muaf";

    public static MachineEvaluation Evaluate(
        AgentReportDto report,
        List<ProductDefinitionDto> products,
        StoredSecurityPolicy policy,
        DateTimeOffset now)
    {
        var effective = Resolve(report, products, policy, now);
        var volumes = report.BitLockerVolumes ?? new List<BitLockerVolumeDto>();
        var services = report.Services ?? new List<ServiceSnapshotDto>();

        var bitLockerNote = effective.BitLockerNote;
        var bitLockerPolicy = effective.BitLocker;

        // 1.7.0 öncesi ajan sanal makinede BitLocker'ı hiç okumaz ve
        // "uygulanamaz" bildirir. Veri olmadan "okunamadı" riski üretilmez;
        // birim bilgisi geldiyse ajanın beyanına bakılmadan değerlendirilir.
        if (bitLockerPolicy.Enabled && !report.IsBitLockerApplicable && volumes.Count == 0)
        {
            bitLockerPolicy = Disabled(bitLockerPolicy);
            bitLockerNote = "Ajan bu cihazda BitLocker bilgisi toplamıyor.";
        }

        var verdict = SecurityEvaluator.Evaluate(
            effective.Products.Where(product => product.Severity != CheckSeverity.Ignore),
            services,
            bitLockerPolicy,
            volumes);

        var statuses = MergeExemptProducts(verdict.ProductStatuses, effective, services);
        AddOtherAgentReasons(report, verdict, effective.OtherReasonsSeverity);

        return new MachineEvaluation(
            report,
            products,
            policy,
            effective.ValidUntilUtc,
            statuses,
            verdict.RiskReasons,
            verdict.Warnings,
            new MachineBitLockerDto
            {
                Applicable = bitLockerPolicy.Enabled,
                Note = bitLockerNote,
                Volumes = verdict.BitLockerVolumes
            },
            effective.AppliedExceptions);
    }

    /// <summary>
    /// Politikanın bu makine için son hali: istisnalar ürün önemlerine ve
    /// BitLocker kurallarına işlenmiştir. Ajana da bu sonuç gönderilir.
    /// </summary>
    public static EffectivePolicy Resolve(
        AgentReportDto report,
        List<ProductDefinitionDto> products,
        StoredSecurityPolicy policy,
        DateTimeOffset now)
    {
        var applied = new List<PolicyExceptionDto>();
        var validUntil = DateTimeOffset.MaxValue;
        foreach (var exception in policy.Exceptions)
        {
            if (IsExpired(exception, now) || !Matches(exception, report))
            {
                continue;
            }

            applied.Add(exception);
            if (exception.ExpiresUtc is { } expires && expires < validUntil)
            {
                validUntil = expires;
            }
        }

        var exemptProducts = new Dictionary<string, PolicyExceptionDto>(StringComparer.OrdinalIgnoreCase);
        var effectiveProducts = new List<ProductDefinitionDto>(products.Count);
        foreach (var product in products.Where(product => product.Enabled))
        {
            var exception = Strongest(applied, PolicyExceptionDto.ProductTargetPrefix + product.Id);
            if (exception is null || exception.Effect < product.Severity)
            {
                effectiveProducts.Add(product);
                continue;
            }

            var copy = ServerStore.CloneProduct(product);
            copy.Severity = exception.Effect;
            effectiveProducts.Add(copy);
            if (exception.Effect == CheckSeverity.Ignore)
            {
                exemptProducts[product.Id] = exception;
            }
        }

        var bitLocker = policy.BitLocker;
        var note = string.Empty;
        var bitLockerException = Strongest(applied, PolicyExceptionDto.BitLockerTarget);
        if (!bitLocker.Enabled)
        {
            note = "BitLocker kontrolü güvenlik politikasında kapalı.";
        }
        else if (bitLockerException?.Effect == CheckSeverity.Ignore)
        {
            bitLocker = Disabled(bitLocker);
            note = $"İstisna: {bitLockerException.Reason}";
        }
        else if (BitLockerRules.IsExemptModel(report.ComputerModel, bitLocker, out var model))
        {
            bitLocker = Disabled(bitLocker);
            note = $"Muaf model: {model}";
        }
        else if (bitLockerException is not null)
        {
            bitLocker = CapAtWarning(bitLocker);
        }

        return new EffectivePolicy(
            effectiveProducts,
            exemptProducts,
            bitLocker,
            note,
            Strongest(applied, PolicyExceptionDto.AllTargets)?.Effect ?? CheckSeverity.Risk,
            applied,
            validUntil);
    }

    public static bool IsExpired(PolicyExceptionDto exception, DateTimeOffset now)
    {
        return exception.ExpiresUtc is { } expires && expires <= now;
    }

    public static bool Matches(PolicyExceptionDto exception, AgentReportDto report)
    {
        return exception.Scope switch
        {
            PolicyExceptionScope.Machine =>
                string.Equals(exception.Pattern, report.MachineId, StringComparison.OrdinalIgnoreCase),
            PolicyExceptionScope.MachineName => MatchesPattern(exception.Pattern, report.MachineName),
            PolicyExceptionScope.Domain => MatchesPattern(exception.Pattern, report.DomainOrWorkgroup),
            PolicyExceptionScope.Model => MatchesPattern(exception.Pattern, report.ComputerModel),
            _ => false
        };
    }

    /// <summary>
    /// * (herhangi bir metin) ve ? (tek karakter) destekler. Büyük/küçük harf,
    /// Türkçe I/İ ve aksan farkı konsoldaki aramayla aynı biçimde yok sayılır.
    /// </summary>
    public static bool MatchesPattern(string? pattern, string? value)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        // Ters eğik çizgi FileSystemName'de kaçış karakteridir; desende düz
        // karakter olarak yorumlanması için ikilenir.
        var expression = SearchText.Fold(pattern.Trim()).Replace("\\", "\\\\", StringComparison.Ordinal);
        return FileSystemName.MatchesSimpleExpression(expression, SearchText.Fold(value.Trim()), ignoreCase: false);
    }

    /// <summary>Hedefi kapsayan istisnalardan en gevşeği (yok say, uyarıdan önce gelir).</summary>
    private static PolicyExceptionDto? Strongest(IEnumerable<PolicyExceptionDto> exceptions, string target)
    {
        PolicyExceptionDto? strongest = null;
        foreach (var exception in exceptions)
        {
            var covers = exception.Targets.Any(item =>
                item == PolicyExceptionDto.AllTargets ||
                string.Equals(item, target, StringComparison.OrdinalIgnoreCase));
            if (covers && (strongest is null || exception.Effect > strongest.Effect))
            {
                strongest = exception;
            }
        }

        return strongest;
    }

    private static BitLockerPolicyDto Disabled(BitLockerPolicyDto policy)
    {
        var copy = policy.Clone();
        copy.Enabled = false;
        return copy;
    }

    private static BitLockerPolicyDto CapAtWarning(BitLockerPolicyDto policy)
    {
        var copy = policy.Clone();
        copy.UnencryptedSeverity = Cap(copy.UnencryptedSeverity);
        copy.WeakMethodSeverity = Cap(copy.WeakMethodSeverity);
        copy.SuspendedSeverity = Cap(copy.SuspendedSeverity);
        copy.IncompleteSeverity = Cap(copy.IncompleteSeverity);
        copy.UnreadableSeverity = Cap(copy.UnreadableSeverity);
        return copy;

        static CheckSeverity Cap(CheckSeverity severity) =>
            severity == CheckSeverity.Risk ? CheckSeverity.Warning : severity;
    }

    /// <summary>
    /// Muaf ürünler sonuçtan düşürülmez; konsolda gerçek durumlarıyla birlikte
    /// "Muaf" görünür ki istisnanın neyi gizlediği anlaşılsın.
    /// </summary>
    private static List<ProductStatusDto> MergeExemptProducts(
        List<ProductStatusDto> evaluated,
        EffectivePolicy effective,
        IReadOnlyCollection<ServiceSnapshotDto> services)
    {
        if (effective.ExemptProducts.Count == 0)
        {
            return evaluated;
        }

        var byId = evaluated.ToDictionary(status => status.ProductId, StringComparer.OrdinalIgnoreCase);
        foreach (var product in effective.Products.Where(product => effective.ExemptProducts.ContainsKey(product.Id)))
        {
            var actual = ProductHealthEvaluator.Evaluate(product, services);
            byId[product.Id] = new ProductStatusDto
            {
                ProductId = product.Id,
                DisplayName = product.DisplayName,
                IsHealthy = true,
                StatusText = ExemptStatusText,
                Details = $"İstisna: {effective.ExemptProducts[product.Id].Reason} (gerçek durum: {actual.StatusText})",
                Level = CheckLevel.Ignored
            };
        }

        return effective.Products
            .OrderBy(product => product.SortOrder)
            .ThenBy(product => product.DisplayName, StringComparer.CurrentCulture)
            .Where(product => byId.ContainsKey(product.Id))
            .Select(product => byId[product.Id])
            .ToList();
    }

    /// <summary>
    /// Ajanın servis ve BitLocker dışında bildirdiği nedenler korunur. Servis ve
    /// BitLocker nedenleri ajanın eski tanımına göre üretilmiş olabileceğinden
    /// alınmaz; yukarıda güncel politikayla yeniden hesaplanmıştır.
    /// </summary>
    private static void AddOtherAgentReasons(AgentReportDto report, SecurityVerdict verdict, CheckSeverity severity)
    {
        if (severity == CheckSeverity.Ignore)
        {
            return;
        }

        var target = severity == CheckSeverity.Warning ? verdict.Warnings : verdict.RiskReasons;
        foreach (var reason in report.RiskReasons ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                continue;
            }

            var trimmed = reason.Trim();
            if (trimmed.StartsWith("Servis kontrollerinden", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(SecurityEvaluator.ServiceRiskPrefix, StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith(SecurityEvaluator.ServiceWarningPrefix, StringComparison.OrdinalIgnoreCase) ||
                BitLockerRules.IsBitLockerReason(trimmed))
            {
                continue;
            }

            if (!target.Contains(trimmed, StringComparer.CurrentCultureIgnoreCase))
            {
                target.Add(trimmed);
            }
        }
    }
}

/// <param name="Products">Etkin ürünler; istisnayla gelen önem uygulanmıştır.</param>
/// <param name="ExemptProducts">Yok sayılan ürünler ve bunu sağlayan istisna.</param>
/// <param name="OtherReasonsSeverity">Ajanın diğer nedenlerine uygulanacak önem.</param>
internal sealed record EffectivePolicy(
    List<ProductDefinitionDto> Products,
    Dictionary<string, PolicyExceptionDto> ExemptProducts,
    BitLockerPolicyDto BitLocker,
    string BitLockerNote,
    CheckSeverity OtherReasonsSeverity,
    List<PolicyExceptionDto> AppliedExceptions,
    DateTimeOffset ValidUntilUtc);
