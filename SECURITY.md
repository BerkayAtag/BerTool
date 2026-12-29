# Güvenlik

Bir güvenlik açığı bulduysanız lütfen herkese açık issue açmayın. GitHub'daki
**Security → Report a vulnerability** (özel güvenlik bildirimi) bağlantısını kullanın.

Bildirimde etkilenen sürümü, yeniden üretme adımlarını ve olası etkiyi belirtin.

Desteklenen sürüm: yalnızca en güncel yayın (1.7.x). Güvenlik düzeltmeleri eski
sürümlere ayrıca uygulanmaz.

Güvenlik modeli ve önerilen üretim yapılandırması için README'deki
“Güvenlik Modeli” ve “TLS ve Ters Proxy” bölümlerine bakın. Kısaca:

- Sunucuyu yerel ağa açacaksanız yalnızca HTTPS kullanın.
- İlk girişten sonra bilgileri kaydedip `bootstrap-credentials.txt` dosyasını konsoldan silin (Sunucu Ayarları).
- Kurum dağıtımında setup dosyalarını Authenticode sertifikasıyla imzalayın; derleme hattı bunu destekler (README → Kod imzalama).
- İndirdiğiniz kurulum dosyalarını sürümdeki `SHA256SUMS.txt` ile doğrulayın.

## Bilinen sınırlar

- Ajan API anahtarı bütün makinelerde ortaktır ve ajan kullanıcı oturumunda
  çalıştığı için o makinenin kullanıcısı tarafından okunabilir. Anahtarı bilen
  biri herhangi bir makine adına sahte rapor gönderebilir; konsola, politikaya
  veya diğer makinelerin verisine erişemez. Anahtarın sızdığından
  şüpheleniyorsanız geçiş süresi vermeden yenileyin.
- Yerel yönetici yetkisi olan bir kullanıcı kendi makinesindeki ajanı durdurabilir
  veya yanıltabilir. Rapor göndermeyen makine konsolda çevrimdışı görünür.
