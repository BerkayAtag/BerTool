using BerTool.Shared.Contracts;
using System.Text;

namespace BerTool.TrayAgent.Reporting;

/// <summary>Sunucudan veya önbellekten gelen yapılandırmayı doğrular ve karşılaştırır.</summary>
internal static class AgentConfigurationRules
{
    public static AgentConfigurationDto Normalize(AgentConfigurationDto configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var products = new List<ProductDefinitionDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var product in configuration.Products ?? new List<ProductDefinitionDto>())
        {
            if (product is null)
            {
                continue;
            }

            var id = (product.Id ?? string.Empty).Trim();
            var displayName = (product.DisplayName ?? string.Empty).Trim();
            if (id.Length == 0 || displayName.Length == 0 || !seenIds.Add(id))
            {
                continue;
            }

            var serviceNames = (product.ServiceNames ?? new List<string>())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList();

            if (serviceNames.Count == 0)
            {
                continue;
            }

            products.Add(new ProductDefinitionDto
            {
                Id = id,
                DisplayName = displayName,
                ServiceNames = serviceNames,
                MatchMode = product.MatchMode == ServiceMatchMode.Any ? ServiceMatchMode.Any : ServiceMatchMode.All,
                Expectation = Enum.IsDefined(product.Expectation) ? product.Expectation : ServiceExpectation.Running,
                Severity = NormalizeSeverity(product.Severity),
                Enabled = product.Enabled,
                SortOrder = product.SortOrder,
                UpdatedAtUtc = product.UpdatedAtUtc
            });
        }

        return new AgentConfigurationDto
        {
            ConfigVersion = Math.Max(0, configuration.ConfigVersion),
            ReportIntervalSeconds = Math.Clamp(configuration.ReportIntervalSeconds, 30, 86_400),

            // Sunucunun izin verdiği üst sınırla aynıdır (eskiden 1.440'a
            // kırpılıyor, 1-2 gün arası eşik ajanda farklı görünüyordu).
            OfflineThresholdMinutes = Math.Clamp(configuration.OfflineThresholdMinutes, 1, 2_880),
            Products = products
                .OrderBy(product => product.SortOrder)
                .ThenBy(product => product.DisplayName, StringComparer.CurrentCulture)
                .ToList(),
            BitLocker = NormalizeBitLocker(configuration.BitLocker)
        };
    }

    /// <summary>
    /// Yapılandırmanın içeriğini temsil eder. İçerik değiştiğinde ajan durumu
    /// yeni kurallarla hesaplayıp hemen raporlar. Süresi dolan bir istisna
    /// sürüm numarasını artırmadığı için kuralların kendisi de karşılaştırılır.
    /// </summary>
    public static string CreateSignature(AgentConfigurationDto configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var builder = new StringBuilder()
            .Append(configuration.ConfigVersion)
            .Append('|')
            .Append(configuration.ReportIntervalSeconds)
            .Append('|')
            .Append(configuration.OfflineThresholdMinutes);

        foreach (var product in configuration.Products)
        {
            builder
                .Append('|')
                .AppendJoin(
                    ':',
                    product.Id,
                    product.DisplayName,
                    product.Enabled,
                    product.MatchMode,
                    product.Expectation,
                    product.Severity,
                    product.SortOrder,
                    string.Join(',', product.ServiceNames));
        }

        if (configuration.BitLocker is { } policy)
        {
            builder
                .Append("|bitlocker:")
                .AppendJoin(
                    ':',
                    policy.Enabled,
                    policy.SystemDriveOnly,
                    policy.UnencryptedSeverity,
                    policy.WeakMethodSeverity,
                    policy.SuspendedSeverity,
                    policy.IncompleteSeverity,
                    policy.UnreadableSeverity,
                    string.Join(',', policy.AcceptedMethods),
                    string.Join(',', policy.ExemptModels));
        }

        return builder.ToString();
    }

    /// <summary>null, politikayı bilmeyen eski sunucu demektir ve korunur.</summary>
    private static BitLockerPolicyDto? NormalizeBitLocker(BitLockerPolicyDto? policy)
    {
        if (policy is null)
        {
            return null;
        }

        return new BitLockerPolicyDto
        {
            Enabled = policy.Enabled,
            SystemDriveOnly = policy.SystemDriveOnly,
            AcceptedMethods = CleanList(policy.AcceptedMethods),
            ExemptModels = CleanList(policy.ExemptModels),
            UnencryptedSeverity = NormalizeSeverity(policy.UnencryptedSeverity),
            WeakMethodSeverity = NormalizeSeverity(policy.WeakMethodSeverity),
            SuspendedSeverity = NormalizeSeverity(policy.SuspendedSeverity),
            IncompleteSeverity = NormalizeSeverity(policy.IncompleteSeverity),
            UnreadableSeverity = NormalizeSeverity(policy.UnreadableSeverity)
        };
    }

    private static CheckSeverity NormalizeSeverity(CheckSeverity severity)
    {
        return Enum.IsDefined(severity) ? severity : CheckSeverity.Risk;
    }

    private static List<string> CleanList(IEnumerable<string>? values)
    {
        return (values ?? Array.Empty<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(50)
            .ToList();
    }
}
