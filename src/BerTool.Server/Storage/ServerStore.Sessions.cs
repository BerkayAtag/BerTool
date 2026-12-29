using BerTool.Server.Security;

namespace BerTool.Server.Storage;

/// <summary>Yönetici oturumları, şifre özeti yükseltme ve ilk kurulum dosyası.</summary>
internal sealed partial class ServerStore
{
    private const int MaxRevokedSessions = 1_000;

    private string BootstrapCredentialsPath => Path.Combine(_dataDirectory, "bootstrap-credentials.txt");

    public bool IsSessionRevoked(string? sessionId)
    {
        return !string.IsNullOrEmpty(sessionId) &&
            _data.RevokedSessions.Any(session => string.Equals(session.Id, sessionId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Oturumu çerez süresi dolana kadar geçersiz kılar. Kayıt diske de yazılır;
    /// sunucu yeniden başlatıldığında çıkış yapılmış oturum geri gelmez.
    /// </summary>
    public async Task RevokeSessionAsync(
        string sessionId,
        DateTimeOffset expiresUtc,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (expiresUtc <= now || IsSessionRevoked(sessionId))
            {
                return;
            }

            // Liste değiştirilmez, yenisiyle değiştirilir; kilitsiz okuyucular güvenle gezer.
            _data.RevokedSessions = _data.RevokedSessions
                .Where(session => session.ExpiresUtc > now)
                .Append(new StoredRevokedSession { Id = sessionId, ExpiresUtc = expiresUtc })
                .OrderByDescending(session => session.ExpiresUtc)
                .Take(MaxRevokedSessions)
                .ToList();

            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Bellekteki iptal yeterlidir; çıkış disk hatası yüzünden başarısız olmaz.
                _logger.LogWarning(exception, "Oturum iptali diske yazılamadı.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Eski (daha az yinelemeli) özetle saklanan şifreyi, doğru şifreyle giriş
    /// yapıldığında güncel güçte yeniden özetler. Oturumlar etkilenmez.
    /// </summary>
    public async Task UpgradePasswordHashAsync(string password, CancellationToken cancellationToken = default)
    {
        if (!PasswordHasher.NeedsRehash(_data.AdminPassword))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = _data.AdminPassword;
            if (!PasswordHasher.NeedsRehash(previous) || !PasswordHasher.Verify(password, previous))
            {
                return;
            }

            _data.AdminPassword = PasswordHasher.Hash(password);
            try
            {
                await SaveServerDataAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Yönetici şifresinin özeti güncel güce yükseltildi.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _data.AdminPassword = previous;
                _logger.LogWarning(exception, "Yönetici şifresinin özeti yükseltilemedi; bir sonraki girişte yeniden denenecek.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// İlk kurulumda üretilen şifre ve ajan anahtarını düz metin tutan dosyayı
    /// siler. Dosyadaki ajan anahtarı yenilenmedikçe geçerliliğini korur.
    /// </summary>
    public bool DeleteBootstrapCredentials()
    {
        if (!File.Exists(BootstrapCredentialsPath))
        {
            return false;
        }

        File.Delete(BootstrapCredentialsPath);
        _logger.LogInformation("İlk kurulum kimlik bilgileri dosyası silindi: {Path}", BootstrapCredentialsPath);
        return true;
    }
}
