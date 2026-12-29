using BerTool.Server.Configuration;
using BerTool.Server.Endpoints;
using BerTool.Server.Security;
using BerTool.Server.Storage;
using BerTool.Shared.Contracts;
using BerTool.Shared.Products;
using BerTool.TrayAgent.Reporting;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;
using Xunit;

namespace BerTool.Tests;

/// <summary>1.7.0 güvenlik politikası ve güvenlik düzeltmeleri.</summary>
public sealed class Release170Tests : IDisposable
{
    private const string MachineId = "0123456789abcdef0123456789abcdef";
    private const string OtherMachineId = "fedcba9876543210fedcba9876543210";

    private readonly string _dataDirectory = Path.Combine(
        Path.GetTempPath(),
        "BerTool.Tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDirectory))
            {
                Directory.Delete(_dataDirectory, recursive: true);
            }
        }
        catch
        {
            // Test temizliği başarısız olsa da sonuç etkilenmez.
        }
    }

    // ---------- Servis beklentileri ----------

    [Theory]
    [InlineData(ServiceExpectation.Running, "Running", true, "Çalışıyor")]
    [InlineData(ServiceExpectation.Running, "Stopped", false, "Çalışmıyor")]
    [InlineData(ServiceExpectation.Running, null, false, "Bulunamadı")]
    [InlineData(ServiceExpectation.Installed, "Stopped", true, "Kurulu")]
    [InlineData(ServiceExpectation.Installed, null, false, "Bulunamadı")]
    [InlineData(ServiceExpectation.NotRunning, "Running", false, "Çalışmamalı")]
    [InlineData(ServiceExpectation.NotRunning, "Stopped", true, "Uygun")]
    [InlineData(ServiceExpectation.NotRunning, null, true, "Uygun")]
    [InlineData(ServiceExpectation.NotInstalled, "Stopped", false, "Bulunmamalı")]
    [InlineData(ServiceExpectation.NotInstalled, null, true, "Uygun")]
    public void Beklenti_ServisDurumunaGoreDegerlendirilir(
        ServiceExpectation expectation,
        string? serviceStatus,
        bool healthy,
        string statusText)
    {
        var product = CreateProduct("teamviewer", "TeamViewer", expectation);
        var services = new List<ServiceSnapshotDto> { Service("Spooler", "Running") };
        if (serviceStatus is not null)
        {
            services.Add(Service("TeamViewer", serviceStatus));
        }

        var status = ProductHealthEvaluator.Evaluate(product, services);

        Assert.Equal(healthy, status.IsHealthy);
        Assert.Equal(statusText, status.StatusText);
        Assert.Equal(healthy ? CheckLevel.Ok : CheckLevel.Risk, status.Level);
    }

    [Theory]
    [InlineData(ServiceExpectation.NotInstalled, "Zabbix Agent 2", true)]
    [InlineData(ServiceExpectation.NotRunning, "Zabbix Agent 2", true)]
    [InlineData(ServiceExpectation.NotInstalled, "ZabbixAgent", false)]
    [InlineData(ServiceExpectation.Running, "Zabbix Agent 2", true)]
    public void Beklenti_YasakServisBenzerAdliServislerleKaristirilmaz(
        ServiceExpectation expectation,
        string installedService,
        bool healthy)
    {
        // Eski "Zabbix Agent" yasaklandığında kurulu olması beklenen
        // "Zabbix Agent 2" yanlış alarm üretmemeli.
        var product = CreateProduct("eski-zabbix", "Zabbix Agent", expectation);

        var status = ProductHealthEvaluator.Evaluate(product, [Service(installedService, "Running")]);

        Assert.Equal(healthy, status.IsHealthy);
    }

    [Fact]
    public void Beklenti_ServisListesiBossaYasakServisUygunSayilmaz()
    {
        var product = CreateProduct("teamviewer", "TeamViewer", ServiceExpectation.NotInstalled);

        var status = ProductHealthEvaluator.Evaluate(product, new List<ServiceSnapshotDto>());

        Assert.False(status.IsHealthy);
        Assert.Equal("Okunamadı", status.StatusText);
    }

    [Fact]
    public void YalnizcaUyari_CihaziRiskliYapmaz()
    {
        var product = CreateProduct("zabbix", "Zabbix");
        product.Severity = CheckSeverity.Warning;

        var verdict = SecurityEvaluator.Evaluate(
            new[] { product },
            new List<ServiceSnapshotDto> { Service("Spooler", "Running") },
            bitLockerPolicy: null,
            new List<BitLockerVolumeDto>());

        Assert.True(verdict.IsHealthy);
        Assert.Equal(new[] { "Servis uyarısı: Zabbix" }, verdict.Warnings);
        Assert.Equal(CheckLevel.Warning, verdict.ProductStatuses[0].Level);
    }

    // ---------- BitLocker politikası ----------

    [Theory]
    [InlineData("XTS-AES 256", "XTS-AES-256")]
    [InlineData("XTS-AES-256", "XTS-AES-256")]
    [InlineData("XTS-AES 128", "XTS-AES-128")]
    [InlineData("AES 256", "AES-CBC-256")]
    [InlineData("AES 128 with Diffuser", "AES-CBC-128 (Diffuser)")]
    [InlineData("AES-CBC-256 (Diffuser)", "AES-CBC-256 (Diffuser)")]
    [InlineData("Hardware Encryption - 1.3.111.2.1619.0.1.2", "Donanım Şifreleme")]
    [InlineData("Donanım Şifreleme", "Donanım Şifreleme")]
    [InlineData("None", "N/A")]
    [InlineData("Yok", "N/A")]
    [InlineData("", "N/A")]
    [InlineData("Unknown", "Unknown")]
    public void BitLockerYontemi_TekYazimaIndirgenir(string value, string expected)
    {
        Assert.Equal(expected, BitLockerRules.NormalizeMethod(value));
    }

    [Fact]
    public void BitLocker_KabulEdilenYontemlerGenisletilebilir()
    {
        var policy = new BitLockerPolicyDto { AcceptedMethods = new() { "XTS-AES-256", "XTS-AES-128" } };

        var (risks, warnings, levels) = Evaluate(
            policy,
            Volume("C:", "XTS-AES-128"),
            Volume("D:", "AES-CBC-256"));

        Assert.Equal(new[] { CheckLevel.Ok, CheckLevel.Risk }, levels);
        Assert.Contains("D: (AES-CBC-256)", Assert.Single(risks));
        Assert.Empty(warnings);
    }

    [Fact]
    public void BitLocker_YalnizcaSistemSurucusuKontrolEdilebilir()
    {
        var policy = new BitLockerPolicyDto { SystemDriveOnly = true };

        // Eski ajan sistem sürücüsünü bildirmez; C: varsayılır.
        var (risks, _, levels) = Evaluate(policy, Volume("C:", "XTS-AES-256"), Volume("D:", "N/A"));
        Assert.Empty(risks);
        Assert.Equal(new[] { CheckLevel.Ok, CheckLevel.Ignored }, levels);

        var system = Volume("E:", "N/A");
        system.IsSystemDrive = true;
        var data = Volume("C:", "XTS-AES-256");
        data.IsSystemDrive = false;
        (risks, _, _) = Evaluate(policy, data, system);
        Assert.Contains("E:", Assert.Single(risks));

        // Sistem sürücüsü raporda yoksa şifreleme doğrulanamamıştır.
        (risks, _, _) = Evaluate(policy, Volume("D:", "XTS-AES-256"));
        Assert.Equal(new[] { BitLockerRules.UnreadableReason }, risks);
    }

    [Fact]
    public void BitLocker_HerSorununOnemiAyriSecilir()
    {
        var policy = new BitLockerPolicyDto
        {
            SuspendedSeverity = CheckSeverity.Warning,
            IncompleteSeverity = CheckSeverity.Ignore
        };
        var suspended = Volume("C:", "XTS-AES-256");
        suspended.ProtectionOn = false;
        var incomplete = Volume("D:", "XTS-AES-256");
        incomplete.ConversionStatus = "EncryptionInProgress";

        var (risks, warnings, levels) = Evaluate(policy, suspended, incomplete);

        Assert.Empty(risks);
        Assert.StartsWith(BitLockerRules.ProtectionOffReasonPrefix, Assert.Single(warnings));
        Assert.Equal(new[] { CheckLevel.Warning, CheckLevel.Ignored }, levels);
    }

    // ---------- Sunucu: varsayılan davranış ----------

    [Fact]
    public async Task VarsayilanPolitika_160KurallariniKorur()
    {
        var store = await CreateStoreAsync();
        var policy = await store.GetPolicyAsync();

        Assert.True(policy.BitLocker.Enabled);
        Assert.Equal(new[] { "XTS-AES-256" }, policy.BitLocker.AcceptedMethods);
        Assert.Equal(new[] { "VMware" }, policy.BitLocker.ExemptModels);
        Assert.False(policy.BitLocker.SystemDriveOnly);
        Assert.Empty(policy.Exceptions);

        await store.SaveReportAsync(CreateReport(volume: Volume("C:", "N/A")));
        var detail = await store.GetMachineDetailAsync(MachineId);
        Assert.False(detail!.Summary.IsHealthy);
        Assert.Contains(detail.Summary.RiskReasons, reason => reason == $"{BitLockerRules.UnencryptedReasonPrefix} C:");

        // 1.6.0 dosyasında politika alanı yoktur.
        var path = Path.Combine(_dataDirectory, "server.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        Assert.True(json.Remove("policy"));
        Assert.True(json.Remove("revokedSessions"));
        await File.WriteAllTextAsync(path, json.ToJsonString());

        var reloaded = await CreateStoreAsync();
        Assert.Equal(new[] { "XTS-AES-256" }, (await reloaded.GetPolicyAsync()).BitLocker.AcceptedMethods);
    }

    [Fact]
    public async Task EskiVmwareAjani_VeriGondermedigiIcinRiskliOlmaz()
    {
        var store = await CreateStoreAsync();
        var bitLocker = new BitLockerPolicyDto { ExemptModels = new() };
        await store.UpdateBitLockerPolicyAsync(bitLocker);

        var report = CreateReport();
        report.ComputerModel = "VMware Virtual Platform";
        report.IsBitLockerApplicable = false;
        report.BitLockerVolumes.Clear();
        await store.SaveReportAsync(report);

        var detail = await store.GetMachineDetailAsync(MachineId);
        Assert.False(detail!.BitLocker.Applicable);
        Assert.DoesNotContain(detail.Summary.RiskReasons, reason => reason.Contains("BitLocker"));

        // Yeni ajan muaf cihazda da veri gönderir; muafiyet kalkınca değerlendirilir.
        report = CreateReport(volume: Volume("C:", "N/A"));
        report.ComputerModel = "VMware Virtual Platform";
        report.IsBitLockerApplicable = false;
        await store.SaveReportAsync(report);
        detail = await store.GetMachineDetailAsync(MachineId);
        Assert.True(detail!.BitLocker.Applicable);
        Assert.Contains(detail.Summary.RiskReasons, reason => reason.StartsWith(BitLockerRules.UnencryptedReasonPrefix));
    }

    // ---------- Sunucu: politika değişikliği ----------

    [Fact]
    public async Task BitLockerPolitikasi_KaydedilinceMakinelerYenidenDegerlendirilir()
    {
        var store = await CreateStoreAsync();
        await DisableAllProductsAsync(store);
        await store.SaveReportAsync(CreateReport(volume: Volume("C:", "XTS-AES-128")));
        Assert.Equal(1, (await store.GetDashboardAsync(null, null, null, null, 1, 50)).Summary.Risky);

        var before = (await store.GetPolicyAsync()).ConfigVersion;
        var draft = new BitLockerPolicyDto { WeakMethodSeverity = CheckSeverity.Warning };

        var preview = await store.PreviewPolicyAsync(new PolicyPreviewRequest { BitLocker = draft });
        Assert.Equal(1, preview.Total);
        Assert.Equal((1, 0), (preview.CurrentRisky, preview.NewRisky));
        Assert.Equal((0, 1), (preview.CurrentWarning, preview.NewWarning));
        Assert.Equal(new[] { "TEST-PC" }, preview.BecomesHealthy);
        Assert.Equal(before, (await store.GetPolicyAsync()).ConfigVersion);
        Assert.Equal(1, (await store.GetDashboardAsync(null, null, null, null, 1, 50)).Summary.Risky);

        var saved = await store.UpdateBitLockerPolicyAsync(draft);
        Assert.Equal(before + 1, saved.ConfigVersion);
        var dashboard = await store.GetDashboardAsync("warning", null, null, null, 1, 50);
        Assert.Equal((0, 1, 1), (dashboard.Summary.Risky, dashboard.Summary.Healthy, dashboard.Summary.Warning));
        Assert.Single(dashboard.Machines);
        Assert.Single(dashboard.Machines[0].Warnings);

        // Aynı politika yeniden kaydedilirse sürüm artmaz.
        Assert.Equal(before + 1, (await store.UpdateBitLockerPolicyAsync(draft)).ConfigVersion);

        var reloaded = await CreateStoreAsync();
        Assert.Equal(CheckSeverity.Warning, (await reloaded.GetPolicyAsync()).BitLocker.WeakMethodSeverity);
    }

    [Fact]
    public async Task BitLockerPolitikasi_GecersizDegerleriReddeder()
    {
        var store = await CreateStoreAsync();

        await Assert.ThrowsAsync<StoreValidationException>(() => store.UpdateBitLockerPolicyAsync(
            new BitLockerPolicyDto { AcceptedMethods = new() { "ROT13" } }));
        await Assert.ThrowsAsync<StoreValidationException>(() => store.UpdateBitLockerPolicyAsync(
            new BitLockerPolicyDto { AcceptedMethods = new() }));
        await Assert.ThrowsAsync<StoreValidationException>(() => store.UpdateBitLockerPolicyAsync(
            new BitLockerPolicyDto { ExemptModels = new() { "a" } }));
        await Assert.ThrowsAsync<StoreValidationException>(() => store.UpdateBitLockerPolicyAsync(
            new BitLockerPolicyDto { SuspendedSeverity = (CheckSeverity)99 }));

        // Yöntem kontrolü kapalıysa liste boş olabilir.
        await store.UpdateBitLockerPolicyAsync(new BitLockerPolicyDto
        {
            AcceptedMethods = new(),
            WeakMethodSeverity = CheckSeverity.Ignore
        });
    }

    // ---------- Sunucu: istisnalar ----------

    [Fact]
    public async Task Istisna_YalnizcaEslesenMakineyeUygulanir()
    {
        var store = await CreateStoreAsync();
        await KeepOnlyProductAsync(store, "bigfix");
        await store.SaveReportAsync(CreateReport());
        await store.SaveReportAsync(CreateReport(OtherMachineId, "SUNUCU-01"));
        Assert.Equal(2, (await store.GetDashboardAsync(null, null, null, null, 1, 50)).Summary.Risky);

        var policy = await store.SaveExceptionAsync(null, new PolicyExceptionUpsertRequest
        {
            Scope = PolicyExceptionScope.MachineName,
            Pattern = "sunucu-*",
            Targets = new() { "product:bigfix" },
            Reason = "Bigfix bu sunucularda kullanılmıyor"
        }, "yonetici");

        var exception = Assert.Single(policy.Exceptions);
        Assert.Equal(1, exception.MatchingMachineCount);
        Assert.Equal("yonetici", exception.UpdatedBy);

        var exempt = await store.GetMachineDetailAsync(OtherMachineId);
        Assert.True(exempt!.Summary.IsHealthy);
        Assert.True(exempt.Summary.HasExceptions);
        Assert.Single(exempt.Exceptions);
        var status = Assert.Single(exempt.Summary.ProductStatuses);
        Assert.Equal(("Muaf", CheckLevel.Ignored), (status.StatusText, status.Level));
        Assert.Contains("gerçek durum: Bulunamadı", status.Details);
        Assert.False((await store.GetMachineDetailAsync(MachineId))!.Summary.IsHealthy);

        // Silinince makine yeniden riskli olur.
        await store.DeleteExceptionAsync(exception.Id);
        Assert.False((await store.GetMachineDetailAsync(OtherMachineId))!.Summary.IsHealthy);
        await Assert.ThrowsAsync<StoreNotFoundException>(() => store.DeleteExceptionAsync(exception.Id));
    }

    [Fact]
    public async Task Istisna_SuresiDolunca_KendiligindenKalkar()
    {
        var store = await CreateStoreAsync();
        await KeepOnlyProductAsync(store, "bigfix");
        await store.SaveReportAsync(CreateReport());
        await store.SaveExceptionAsync(null, new PolicyExceptionUpsertRequest
        {
            Scope = PolicyExceptionScope.Machine,
            Pattern = MachineId,
            Targets = new() { "product:bigfix" },
            Reason = "Geçici bakım",
            ExpiresUtc = DateTimeOffset.UtcNow.AddMilliseconds(400)
        }, "yonetici");

        Assert.True((await store.GetMachineDetailAsync(MachineId))!.Summary.IsHealthy);
        Assert.Equal("TEST-PC", (await store.GetPolicyAsync()).Exceptions[0].MachineName);

        await Task.Delay(600);

        // Önbellekteki sonuç da geçersiz sayılmalıdır.
        Assert.False((await store.GetMachineDetailAsync(MachineId))!.Summary.IsHealthy);
        Assert.True((await store.GetPolicyAsync()).Exceptions[0].Expired);
        Assert.Contains((await store.GetAgentConfigurationAsync(machineId: MachineId)).Products, item => item.Id == "bigfix");
    }

    [Fact]
    public async Task Istisna_UyariyaDusurebilirVeYokSayMadanOnceGelmez()
    {
        var store = await CreateStoreAsync();
        await KeepOnlyProductAsync(store, "bigfix");
        await store.SaveReportAsync(CreateReport(volume: Volume("C:", "N/A")));

        await store.SaveExceptionAsync(null, new PolicyExceptionUpsertRequest
        {
            Scope = PolicyExceptionScope.Domain,
            Pattern = "WORKGROUP",
            Targets = new() { "*", "bitlocker" },
            Effect = CheckSeverity.Warning,
            Reason = "Etki alanı dışı cihazlar"
        }, "yonetici");

        var detail = await store.GetMachineDetailAsync(MachineId);
        Assert.True(detail!.Summary.IsHealthy);
        Assert.Equal(2, detail.Summary.Warnings.Count);
        Assert.Equal(new[] { "*" }, (await store.GetPolicyAsync()).Exceptions[0].Targets);

        await store.SaveExceptionAsync(null, new PolicyExceptionUpsertRequest
        {
            Scope = PolicyExceptionScope.Model,
            Pattern = "Test?",
            Targets = new() { "bitlocker" },
            Reason = "Eşleşmez"
        }, "yonetici");
        Assert.Equal(2, (await store.GetMachineDetailAsync(MachineId))!.Summary.Warnings.Count);

        await store.SaveExceptionAsync(null, new PolicyExceptionUpsertRequest
        {
            Scope = PolicyExceptionScope.Model,
            Pattern = "Tes?",
            Targets = new() { "bitlocker" },
            Reason = "TPM yok"
        }, "yonetici");
        detail = await store.GetMachineDetailAsync(MachineId);
        Assert.Equal(new[] { "Servis uyarısı: Bigfix" }, detail!.Summary.Warnings);
        Assert.False(detail.BitLocker.Applicable);
        Assert.Equal("İstisna: TPM yok", detail.BitLocker.Note);
    }

    [Fact]
    public async Task Istisna_GecersizIstekleriReddeder()
    {
        var store = await CreateStoreAsync();
        await store.SaveReportAsync(CreateReport());

        PolicyExceptionUpsertRequest Valid() => new()
        {
            Scope = PolicyExceptionScope.MachineName,
            Pattern = "TEST-*",
            Targets = new() { "bitlocker" },
            Reason = "gerekçe"
        };

        async Task RejectsAsync(Action<PolicyExceptionUpsertRequest> change)
        {
            var request = Valid();
            change(request);
            await Assert.ThrowsAsync<StoreValidationException>(() => store.SaveExceptionAsync(null, request, "y"));
        }

        await RejectsAsync(request => request.Pattern = " ");
        await RejectsAsync(request => request.Pattern = "*?*");
        await RejectsAsync(request => request.Targets.Clear());
        await RejectsAsync(request => request.Targets[0] = "product:olmayan");
        await RejectsAsync(request => request.Reason = " ");
        await RejectsAsync(request => request.Effect = CheckSeverity.Risk);
        await RejectsAsync(request => request.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1));
        await RejectsAsync(request =>
        {
            request.Scope = PolicyExceptionScope.Machine;
            request.Pattern = OtherMachineId;
        });

        Assert.Empty((await store.GetPolicyAsync()).Exceptions);
        await store.SaveExceptionAsync(null, Valid(), "y");
    }

    [Fact]
    public async Task UrunSilinince_IstisnalardanDaKalkar()
    {
        var store = await CreateStoreAsync();
        await store.SaveReportAsync(CreateReport());
        var request = new PolicyExceptionUpsertRequest
        {
            Pattern = "TEST-*",
            Targets = new() { "product:bigfix" },
            Reason = "gerekçe"
        };
        await store.SaveExceptionAsync(null, request, "y");
        request.Targets = new() { "product:bigfix", "bitlocker" };
        await store.SaveExceptionAsync(null, request, "y");

        await store.DeleteProductAsync("bigfix");

        Assert.Equal(new[] { "bitlocker" }, Assert.Single((await store.GetPolicyAsync()).Exceptions).Targets);
    }

    [Theory]
    [InlineData("ist-*", "IST-PC01", true)]
    [InlineData("İST-*", "ist-pc01", true)]
    [InlineData("*laptop*", "HR-Laptop-7", true)]
    [InlineData("PC-0?", "PC-01", true)]
    [InlineData("PC-0?", "PC-010", false)]
    [InlineData("PC-01", "PC-011", false)]
    [InlineData("SIRKET\\*", "SIRKET\\ali", true)]
    [InlineData("a", "", false)]
    public void IstisnaDeseni_JokerVeTurkceHarfDestekler(string pattern, string value, bool expected)
    {
        Assert.Equal(expected, PolicyEngine.MatchesPattern(pattern, value));
    }

    // ---------- Sunucu: ürün kuralları ve önizleme ----------

    [Fact]
    public async Task Urun_BeklentiVeOnemKaydedilir_EskiIstemciDegistirmez()
    {
        var store = await CreateStoreAsync();
        var created = await store.CreateProductAsync(new ProductUpsertRequest
        {
            DisplayName = "TeamViewer",
            ServiceNames = new() { "TeamViewer" },
            Expectation = ServiceExpectation.NotInstalled,
            Severity = CheckSeverity.Warning,
            Enabled = true
        });
        Assert.Equal((ServiceExpectation.NotInstalled, CheckSeverity.Warning), (created.Expectation, created.Severity));

        // 1.6.0 konsolu veya betiği yeni alanları göndermez.
        var updated = await store.UpdateProductAsync(created.Id, new ProductUpsertRequest
        {
            DisplayName = "TeamViewer Host",
            ServiceNames = new() { "TeamViewer" },
            Enabled = true,
            SortOrder = created.SortOrder
        });
        Assert.Equal((ServiceExpectation.NotInstalled, CheckSeverity.Warning), (updated.Expectation, updated.Severity));

        await Assert.ThrowsAsync<StoreValidationException>(() => store.UpdateProductAsync(created.Id, new ProductUpsertRequest
        {
            DisplayName = "TeamViewer",
            ServiceNames = new() { "TeamViewer" },
            Severity = CheckSeverity.Ignore,
            Enabled = true
        }));
    }

    [Fact]
    public async Task Onizleme_YeniUrunVeIstisnayiKaydetmedenHesaplar()
    {
        var store = await CreateStoreAsync();
        await DisableAllProductsAsync(store);
        await store.SaveReportAsync(CreateReport());
        var productCount = (await store.GetProductsAsync()).Count;

        var draft = new ProductUpsertRequest
        {
            DisplayName = "Yasaklı",
            ServiceNames = new() { "Spooler" },
            Expectation = ServiceExpectation.NotRunning,
            Enabled = true
        };
        var preview = await store.PreviewPolicyAsync(new PolicyPreviewRequest { Product = draft });
        Assert.Equal(new[] { "TEST-PC" }, preview.BecomesRisky);
        Assert.Equal((0, 1, 1), (preview.CurrentRisky, preview.NewRisky, preview.AffectedCount));
        Assert.Equal(productCount, (await store.GetProductsAsync()).Count);

        await store.CreateProductAsync(draft);
        preview = await store.PreviewPolicyAsync(new PolicyPreviewRequest
        {
            Exception = new PolicyExceptionUpsertRequest
            {
                Scope = PolicyExceptionScope.Machine,
                Pattern = MachineId,
                Targets = new() { "*" },
                Reason = "taslak"
            }
        });
        Assert.Equal((1, 0, 1), (preview.CurrentRisky, preview.NewRisky, preview.BecomesHealthyCount));
        Assert.Empty((await store.GetPolicyAsync()).Exceptions);
    }

    // ---------- Ajan yapılandırması ----------

    [Fact]
    public async Task AjanYapilandirmasi_MakineyeOzeldirVeIstisnaListesiniIcermez()
    {
        var store = await CreateStoreAsync();
        await store.SaveReportAsync(CreateReport());
        await store.CreateProductAsync(new ProductUpsertRequest
        {
            DisplayName = "Yasaklı",
            ServiceNames = new() { "Yasakli" },
            Expectation = ServiceExpectation.NotInstalled,
            Enabled = true
        });
        await store.SaveExceptionAsync(null, new PolicyExceptionUpsertRequest
        {
            Scope = PolicyExceptionScope.Machine,
            Pattern = MachineId,
            Targets = new() { "product:bigfix", "bitlocker" },
            Reason = "gizli gerekçe"
        }, "y");

        var machine = await store.GetAgentConfigurationAsync(machineId: MachineId);
        Assert.DoesNotContain(machine.Products, product => product.Id == "bigfix");
        Assert.Contains(machine.Products, product => product.Expectation == ServiceExpectation.NotInstalled);
        Assert.False(machine.BitLocker!.Enabled);
        Assert.DoesNotContain("gizli", JsonSerializer.Serialize(machine));

        var unknown = await store.GetAgentConfigurationAsync(machineId: OtherMachineId);
        Assert.Contains(unknown.Products, product => product.Id == "bigfix");
        Assert.True(unknown.BitLocker!.Enabled);

        // Eski ajan bilmediği kuralı "çalışmalı" sanıp yanlış risk gösterirdi.
        var legacy = await store.GetAgentConfigurationAsync();
        Assert.Contains(legacy.Products, product => product.Id == "bigfix");
        Assert.DoesNotContain(legacy.Products, product => product.DisplayName == "Yasaklı");
        Assert.Null(legacy.BitLocker);
    }

    [Fact]
    public void AjanKurallari_PolitikaDegisikliginiFarkEder()
    {
        var configuration = new AgentConfigurationDto
        {
            ConfigVersion = 3,
            ReportIntervalSeconds = 300,
            OfflineThresholdMinutes = 2_880,
            Products = new() { CreateProduct("bigfix", "Bigfix") },
            BitLocker = new BitLockerPolicyDto()
        };
        var normalized = AgentConfigurationRules.Normalize(configuration);
        Assert.Equal(2_880, normalized.OfflineThresholdMinutes);
        var signature = AgentConfigurationRules.CreateSignature(normalized);
        Assert.Equal(signature, AgentConfigurationRules.CreateSignature(AgentConfigurationRules.Normalize(configuration)));

        configuration.Products[0].Severity = CheckSeverity.Warning;
        var changedSeverity = AgentConfigurationRules.CreateSignature(AgentConfigurationRules.Normalize(configuration));
        Assert.NotEqual(signature, changedSeverity);

        configuration.BitLocker.Enabled = false;
        Assert.NotEqual(changedSeverity, AgentConfigurationRules.CreateSignature(AgentConfigurationRules.Normalize(configuration)));

        configuration.BitLocker = null;
        Assert.Null(AgentConfigurationRules.Normalize(configuration).BitLocker);

        configuration.BitLocker = new BitLockerPolicyDto { AcceptedMethods = null!, UnreadableSeverity = (CheckSeverity)42 };
        var repaired = AgentConfigurationRules.Normalize(configuration).BitLocker!;
        Assert.Empty(repaired.AcceptedMethods);
        Assert.Equal(CheckSeverity.Risk, repaired.UnreadableSeverity);
    }

    [Fact]
    public async Task AjaninDigerNedenleri_PolitikaDegisinceKaybolmaz()
    {
        var store = await CreateStoreAsync();
        await DisableAllProductsAsync(store);
        var report = CreateReport();
        report.RiskReasons = new() { "Servis kontrollerinden en az biri başarısız.", "Özel denetim başarısız." };
        await store.SaveReportAsync(report);
        Assert.Equal(new[] { "Özel denetim başarısız." }, (await store.GetMachineDetailAsync(MachineId))!.Summary.RiskReasons);

        var policy = await store.SaveExceptionAsync(null, new PolicyExceptionUpsertRequest
        {
            Pattern = "TEST-PC",
            Targets = new() { "*" },
            Reason = "tümü"
        }, "y");
        Assert.True((await store.GetMachineDetailAsync(MachineId))!.Summary.IsHealthy);

        await store.DeleteExceptionAsync(policy.Exceptions[0].Id);
        Assert.Equal(new[] { "Özel denetim başarısız." }, (await store.GetMachineDetailAsync(MachineId))!.Summary.RiskReasons);
    }

    // ---------- Güvenlik düzeltmeleri ----------

    [Fact]
    public async Task EskiSifreOzeti_GiristeYukseltilir()
    {
        var store = await CreateStoreAsync();
        var path = Path.Combine(_dataDirectory, "server.json");
        var data = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var weak = PasswordHasher.Hash("Eski-Sifre-123", iterations: 210_000);
        data["adminPassword"]!["iterations"] = weak.Iterations;
        data["adminPassword"]!["salt"] = weak.Salt;
        data["adminPassword"]!["hash"] = weak.Hash;
        await File.WriteAllTextAsync(path, data.ToJsonString());

        store = await CreateStoreAsync();
        var sessionVersion = store.GetSessionVersion();
        Assert.True(store.VerifyAdminCredentials("admin", "Eski-Sifre-123"));
        await store.UpgradePasswordHashAsync("yanlis-sifre");
        await store.UpgradePasswordHashAsync("Eski-Sifre-123");

        Assert.Equal(sessionVersion, store.GetSessionVersion());
        Assert.True(store.VerifyAdminCredentials("admin", "Eski-Sifre-123"));
        Assert.False(store.VerifyAdminCredentials("baska", "Eski-Sifre-123"));
        Assert.Contains("\"iterations\": 600000", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task CikisYapilanOturum_YenidenBaslatmadaDaGecersizdir()
    {
        var store = await CreateStoreAsync();
        await store.RevokeSessionAsync("oturum-1", DateTimeOffset.UtcNow.AddHours(1));
        await store.RevokeSessionAsync("suresi-dolmus", DateTimeOffset.UtcNow.AddHours(-1));

        Assert.True(store.IsSessionRevoked("oturum-1"));
        Assert.False(store.IsSessionRevoked("suresi-dolmus"));
        Assert.False(store.IsSessionRevoked("oturum-2"));
        Assert.False(store.IsSessionRevoked(null));

        Assert.True((await CreateStoreAsync()).IsSessionRevoked("oturum-1"));
    }

    [Fact]
    public async Task IlkKurulumDosyasi_KonsoldanSilinebilir()
    {
        var store = await CreateStoreAsync();
        var path = Path.Combine(_dataDirectory, "bootstrap-credentials.txt");
        Assert.True(File.Exists(path));
        Assert.True((await store.GetAdminSettingsAsync()).BootstrapCredentialsPresent);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        Assert.True(store.DeleteBootstrapCredentials());
        Assert.False(store.DeleteBootstrapCredentials());
        Assert.False((await store.GetAdminSettingsAsync()).BootstrapCredentialsPresent);
    }

    [Fact]
    public async Task DiskeYazilamayanRapor_KonsoldaAlinmisGorunmez()
    {
        var store = await CreateStoreAsync();
        await store.SaveReportAsync(CreateReport());

        // Hedef yolu klasör yaparak yazma hatası üret (root dahil her hesapta çalışır).
        var path = Path.Combine(_dataDirectory, "machines", $"{MachineId}.json");
        File.Delete(path);
        Directory.CreateDirectory(Path.Combine(path, "dolu"));

        var report = CreateReport(machineName: "YENI-AD");
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveReportAsync(report));

        Assert.Equal("TEST-PC", (await store.GetMachineDetailAsync(MachineId))!.Summary.MachineName);
    }

    [Fact]
    public void GirisKilidi_CokSayidaUydurmaAdlaKaldirilamaz()
    {
        var throttle = new LoginThrottle();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            throttle.RecordFailure("192.0.2.1", "admin");
        }

        for (var index = 0; index < 6_000; index++)
        {
            throttle.RecordFailure($"198.51.{index / 250}.{index % 250}", $"uydurma-{index}");
        }

        Assert.True(throttle.IsBlocked("192.0.2.1", "admin", out _));
    }

    [Fact]
    public void RaporTemizleyici_YonIsaretleriniVeZamanlariDuzeltir()
    {
        var report = CreateReport(machineName: "PC\u200E-01\u061C");
        report.NetworkQuality = new NetworkQualityDto { CheckedAtUtc = DateTimeOffset.UtcNow.AddYears(5) };
        report.BitLockerVolumes[0].IsSystemDrive = true;

        var normalized = ReportSanitizer.Normalize(report);

        Assert.Equal("PC -01", normalized.MachineName);
        Assert.True(normalized.NetworkQuality.CheckedAtUtc <= DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.True(normalized.BitLockerVolumes[0].IsSystemDrive);
    }

    // ---------- Yardımcılar ----------

    private async Task<ServerStore> CreateStoreAsync()
    {
        var store = new ServerStore(
            new ServerOptions { DataDirectory = _dataDirectory },
            _dataDirectory,
            NullLogger<ServerStore>.Instance);
        await store.InitializeAsync();
        return store;
    }

    private static async Task DisableAllProductsAsync(ServerStore store)
    {
        await KeepOnlyProductAsync(store, string.Empty);
    }

    private static async Task KeepOnlyProductAsync(ServerStore store, string productId)
    {
        foreach (var product in await store.GetProductsAsync())
        {
            if (product.Id != productId)
            {
                await store.DeleteProductAsync(product.Id);
            }
        }
    }

    private static (List<string> Risks, List<string> Warnings, List<CheckLevel> Levels) Evaluate(
        BitLockerPolicyDto policy,
        params BitLockerVolumeDto[] volumes)
    {
        var risks = new List<string>();
        var warnings = new List<string>();
        var statuses = BitLockerRules.Evaluate(volumes, policy, risks, warnings);
        return (risks, warnings, statuses.Select(status => status.Level).ToList());
    }

    private static ProductDefinitionDto CreateProduct(
        string id,
        string name,
        ServiceExpectation expectation = ServiceExpectation.Running) => new()
    {
        Id = id,
        DisplayName = name,
        ServiceNames = new() { name },
        Expectation = expectation,
        Enabled = true
    };

    private static ServiceSnapshotDto Service(string name, string status) =>
        new() { Name = name, DisplayName = name, Status = status };

    private static BitLockerVolumeDto Volume(string drive, string method) => new()
    {
        DriveLetter = drive,
        EncryptionMethod = method,
        ProtectionOn = method != "N/A",
        ConversionStatus = method == "N/A" ? "FullyDecrypted" : "FullyEncrypted"
    };

    private static AgentReportDto CreateReport(
        string machineId = MachineId,
        string machineName = "TEST-PC",
        BitLockerVolumeDto? volume = null) => new()
    {
        AgentVersion = "1.7.0",
        MachineId = machineId,
        MachineName = machineName,
        DomainOrWorkgroup = "WORKGROUP",
        LoggedInUser = "test",
        OperatingSystem = "Windows",
        ComputerModel = "Test",
        Services = new() { Service("Spooler", "Running") },
        BitLockerVolumes = new() { volume ?? Volume("C:", "XTS-AES-256") },
        CollectedAtUtc = DateTimeOffset.UtcNow,
        CheckedAtUtc = DateTimeOffset.UtcNow
    };
}
