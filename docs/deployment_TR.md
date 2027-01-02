# LogHarbor'ı canlıda çalıştırma

HTTPS, reverse proxy, bütün ayarlar, yedekleme, geri yükleme ve sürüm yükseltme. İlk kurulum
[README](../README_TR.md#hızlı-başlangıç) içinde.

*[English](deployment.md)*

## Compose olmadan

```bash
docker build -t logharbor .
docker run -d --name logharbor -p 5000:5000 -v logharbor-data:/data \
  -e LOGHARBOR_ADMIN_PASSWORD='...' \
  --cap-drop ALL --log-driver local logharbor
```

`--log-driver local`, container'ın kendi logunu 100 MB ile sınırlar; Docker onu yoksa sonsuza
kadar saklar. `--cap-drop ALL`, LogHarbor'ın kullanmadığı yetkileri bırakır. `docker-compose.yml`
ikisini de zaten içeriyor.

## Düz HTTP üzerinde test (ev / yerel ağ)

Canlıda LogHarbor'a HTTPS ile erişilir; bunu [kendisi](#reverse-proxy-olmadan-https) ya da bir
reverse proxy sunar. Bu yüzden geliştirme dışında oturum çerezi `Secure` olarak verilir. Siteye düz HTTP ile **yerel ağ adresinden** —
`http://192.168.1.50:5000` gibi — eriştiğinde giriş bozulur: istemci `Secure` çerezi saklamaz,
giriş "tutmaz" ve parola doğru olsa bile tekrar giriş ekranına düşersin. Sıfırdan bir kurulumda ölçüldü: giriş çağrısı `200` dönüyor, çerez
hiç saklanmıyor, sonraki istek kimliksiz kalıyor.

`http://localhost:5000` bu sorunun örneği değil, istisnası: loopback güvenilir bir köken
sayıldığı için tarayıcılar da komut satırı istemcileri de orada `Secure` çerezi saklar ve
giriş bu ayara hiç gerek kalmadan çalışır.

HTTP testi için bu davranıştan `LogHarbor__AllowInsecureCookie=true` ile açıkça çık. `docker run` ile:

```bash
docker run -d --name logharbor -p 5000:5000 -v logharbor-data:/data \
  -e LOGHARBOR_ADMIN_PASSWORD='...' \
  -e LogHarbor__AllowInsecureCookie=true logharbor
```

Ya da `docker-compose.yml` içindeki `environment:` bloğuna ekle, sonra `docker compose up -d`
(ilk açılışsa yukarıdaki gibi başına parolayı yazarak):

```yaml
    environment:
      LogHarbor__AllowInsecureCookie: "true"
```

Artık düz HTTP üzerinden giriş yapabilirsin.
LogHarbor'a HTTPS ile erişiliyorsa bunu **kapalı bırak** (varsayılan) — orada çerez
`Secure` kalmalı. Bu yalnızca bir test kolaylığıdır; güvendiğin yerel ağ dışına açılan hiçbir
kurulumda kullanma.

## Reverse proxy olmadan HTTPS

LogHarbor HTTPS'i kendisi de sunabilir; bunun için PEM biçiminde bir sertifika ve anahtarı gerekir.
Bir CA'dan aldıysan dosyaları `tls.crt` (varsa ara sertifikalar sunucununkinden sonra) ve `tls.key`
diye adlandırıp ikinci adıma geç.

**1. Sertifika üret.** OpenSSL 3 gerekir. Kullanıcıların yazdığı adresi `subjectAltName` içine `IP:`
ya da `DNS:` olarak yaz; istemciler `CN` içindeki ada bakmaz.

```bash
openssl req -x509 -newkey rsa:3072 -nodes -days 800 -subj "/CN=LogHarbor CA" \
  -addext "keyUsage=critical,keyCertSign" -keyout ca.key -out ca.crt
openssl req -newkey rsa:3072 -nodes -subj "/CN=logharbor" \
  -addext "subjectAltName=IP:192.168.1.50,DNS:logs.example.lan" \
  -addext "extendedKeyUsage=serverAuth" -keyout tls.key -out tls.csr
openssl x509 -req -in tls.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 800 \
  -copy_extensions copy -out tls.crt
rm ca.key tls.csr
```

`ca.crt` dosyasını LogHarbor'ı açan ve ona log gönderen her makineye güvenilir CA olarak ekle.
`ca.key` bilerek siliniyor: onu ele geçiren, o makinelerin kabul edeceği sertifikayı istediği site
için üretebilir. Karşılığında 800 gün sonra bu adımı yineleyip yeni `ca.crt` dosyasını eklersin.

**2. Dosyaları container'ın okuyabileceği yere koy.** Container root değil, uid 999 ile çalışır:

```bash
sudo install -d /etc/logharbor-tls
sudo install -m 644 tls.crt /etc/logharbor-tls/
sudo install -m 400 -o 999 tls.key /etc/logharbor-tls/
```

**3. `docker-compose.yml` dosyasını değiştir**, `environment:` altındaki öbür satırlar kalsın; sonra
`docker compose up -d` çalıştır:

```yaml
    ports:
      - "443:5443"                               # 5000:5000 yerine
    volumes:
      - logharbor-data:/data
      - /etc/logharbor-tls:/tls:ro
    environment:
      ASPNETCORE_URLS: http://+:5000;https://+:5443   # 5000 sağlık kontrolü için
      Kestrel__Certificates__Default__Path: /tls/tls.crt
      Kestrel__Certificates__Default__KeyPath: /tls/tls.key
```

`https://192.168.1.50` adresini aç. `LogHarbor__AllowInsecureCookie` ayarlıysa kaldır,
`LogHarbor__KnownProxies__0` ayarsız kalsın. Container sürekli yeniden başlıyor ve logunda
`Access to the path '/tls/tls.key' is denied` yazıyorsa anahtarın sahibi uid 999 değildir.

5000 portu container'ın içinde kalır. HTTPS'e henüz geçemeyen log göndericiler için onu da dışarı
açarsan, oradan geçen her şey, parolalar ve API key'ler dahil, ağda okunabilir.

Sertifikayı değiştirdikten sonra `docker compose restart` çalıştır.

## Reverse proxy arkasında: proxy'nin adresini yaz

TLS'i LogHarbor'ın önünde sonlandırıyorsan **`LogHarbor__KnownProxies__0`** değerini proxy'nin
adresine ayarla:

```yaml
    environment:
      LogHarbor__KnownProxies__0: 172.18.0.2     # LogHarbor'ın gördüğü haliyle proxy
```

Bu olmadan her istek proxy'nin adresiyle gelir ve giriş hız sınırı — istemci başına dakikada on
deneme — bütün kurumu tek kovaya koyar. **Bir kişinin on yanlış parolası herkesi kilitler**, hem
de biri denemeye devam ettiği sürece.

2026-08-09'da, gönderilen imajın önünde Caddy ile, farklı adreslerdeki iki istemciyle ölçüldü:

| | istemci A: 12 deneme | istemci B: ilk deneme |
|---|---|---|
| `KnownProxies` ayarlı | 10×`401`, sonra `429` | `401` — etkilenmiyor |
| `KnownProxies` ayarsız | 10×`401`, sonra `429` | **`429`** — A yüzünden kilitli |

Bir istemci, tek bir IPv4 adresi ya da bir IPv6 /64 ağıdır: tek makine genellikle bütün bir /64'e
sahiptir ve yoksa her denemede yeni bir adres kullanabilirdi. Aynı /64'ü ya da NAT arkasında aynı
IPv4 adresini paylaşanlar sınırı da paylaşır.

Yalnızca burada yazan adresler istemci adresini değiştirebilir; yani ayarsız bırakmak güvensiz
değil, sadece erişilebilirliği vuruyor — kimlik doğrulamayı değil. LogHarbor'ın önünde bir şey
yoksa ayarsız bırak.

Her kayıt (`__0`, `__1`, …) tek bir IP adresidir. Boş kayıt ayarsız sayılır; makine adı,
`172.18.0.0/16` gibi bir aralık ya da yazım hatası, kaydı söyleyen bir hatayla açılışı durdurur.
Herkese güvenecek olan `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` da öyle.

Proxy doğrudan makinenin kendisinde çalışıyorsa portu yalnızca ona aç (`127.0.0.1:5000:5000`).
LogHarbor o zaman proxy'yi Docker ağ geçidinin adresiyle görür; porta dışarıdan doğrudan ulaşan
istemciler de aynı adresle gelebilir ve onlara da güvenilir.

Özgün `Host` başlığını da ilet. LogHarbor yalnızca kendi sayfasına yanıt verir;
tarayıcı isteğin hangi sayfadan geldiğini söylemezse sayfanın adresini `Host` ile karşılaştırır. Bu
başlık iletilmezse giriş ve canlı akış `403` dönebilir. Caddy bunu kendiliğinden iletir; nginx'te
`proxy_set_header Host $http_host;` gerekir.

Filtre adresin içinde gider ve adresi yaklaşık 100 KB'a çıkarabilir. nginx 8 KB'tan uzun adrese `414`
döner; `large_client_header_buffers 4 128k;` LogHarbor'ın kabul ettiği her filtreyi geçirir.

## Yapılandırma

Ortam değişkenleri (ya da `appsettings.json` içinde `LogHarbor:` altında):

| Ayar | Varsayılan | Anlamı |
|---|---|---|
| `LogHarbor__DatabasePath` | `data/logharbor.db` | SQLite dosyasının konumu |
| `LogHarbor__MaxBatchBytes` | 5 MB | İstek başına en büyük gönderi boyutu |
| `LogHarbor__MaxEventBytes` | 256 KB | Tek bir olayın en büyük boyutu |
| `LogHarbor__IngestRateLimitPerMinute` | 1200 | API key başına dakikalık gönderim sınırı |
| `LogHarbor__LoginRateLimitPerMinute` | 10 | IPv4 adresi ya da IPv6 /64 ağı başına dakikalık giriş denemesi sınırı |
| `LogHarbor__RetentionDays` | 365 | N günden eski logları, arşivleri ve izleri sil. En az 1 olmalı, yoksa sunucu başlamaz; "sınırsız" değeri yok, en uzunu 36500 |
| `LogHarbor__Archive__CompressAfterDays` | 90 | N günden eski olayları sıkıştır (0 = kapalı; negatif değer de kapatır ve sunucu açılışta uyarı yazar). `LogHarbor__RetentionDays` değerinden büyükse olaylar arşivlenmeden silinir ve sunucu açılışta uyarı yazar |
| `LogHarbor__Archive__HydrationKeepDays` | 1 | Çıkarılan arşiv gününü önbellekte N gün tut. En az 1 olmalı, yoksa sunucu başlamaz |
| `LogHarbor__Archive__MaxDatabaseBytes` | 0 (kapalı) | Veritabanı dosyası için sert tavan; aşılınca veritabanındaki en eski günler yaşlarına bakılmadan silinir; sıkıştırılmış arşiv dosyaları kalır. Birimi bayt: 67108864'ten (64 MB) küçük pozitif bir değerle sunucu başlamaz |
| `LogHarbor__ArchivePath` | veritabanının yanında `archive/` | Sıkıştırılmış günlük parçaların yazıldığı yer |
| `LogHarbor__SeedDefaultAdmin` | `true` | Kullanıcı tablosu boşsa admin hesabını oluştur. `false` iken boş bir sunucu, hesap açılana ya da LDAP etkinleşene kadar **herkese açıktır** |
| `LogHarbor__AllowInsecureCookie` | `false` | Oturum çerezini `Secure` olmadan ver, böylece düz HTTP üzerinde giriş çalışır (yalnızca test/yerel ağ; HTTPS varsa `false` bırak) |
| `ASPNETCORE_URLS`, `Kestrel__Certificates__Default__Path`, `…__KeyPath` | `http://+:5000`, *(boş)* | Dinlenecek adresler ve `https://` olanlar için PEM sertifika ile anahtarı (bkz. [Reverse proxy olmadan HTTPS](#reverse-proxy-olmadan-https)) |
| `LogHarbor__KnownProxies__0`, `__1`, … | *(boş)* | `X-Forwarded-For` başlığına güvenilecek her reverse proxy'nin IP adresi. Boş değer ayarsız sayılır; IP adresi olmayan başka her değer açılışı durdurur (bkz. [Reverse proxy arkasında](#reverse-proxy-arkasında-proxynin-adresini-yaz)) |
| `LDAPTLS_REQCERT`, `LDAPNETWORK_TIMEOUT`, `LDAPTIMEOUT`, `LDAPKEEPALIVE_IDLE`, `_INTERVAL`, `_PROBES` | açılışta ayarlanır | Dizin ile giriş için libldap'ın kendi ayarları; senin verdiğin değer korunur (bkz. [docs/ldap.md](ldap.md)) |
| `LOGHARBOR_ADMIN_PASSWORD` | *(boş)* | İlk yönetici hesabının parolası. En az 8 karakter, boş veritabanında zorunlu: verilmezse sunucu başlamaz. Hesap oluştuktan sonra okunmaz |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | *(boş)* | Ayarlanırsa LogHarbor kendi metriklerini (ingest hızı, sorgu gecikmesi, arşiv işi süresi, HTTP sunucu metrikleri) bu OTLP adresine gönderir; boşsa öz-telemetri tamamen kapalıdır |

Arşiv ayarları Settings sayfasından da değiştirilebilir; oradaki değerler önceliklidir.

Dizin ile girişin bu tabloda bilerek karşılığı yok: Settings sayfasından yapılandırılıp
veritabanında saklanıyor, ve dosyadan uzak tutulacak bir parolası da yok
([docs/ldap.md](ldap.md)).

## Yedekleme ve geri yükleme

`GET /api/admin/backup` (yalnızca admin — Settings sayfasında da bağlantısı
var) bir instance'ın ihtiyaç duyduğu her şeyi tek bir zip olarak indirir:

```
logharbor-backup-YYYYMMDD-HHmmss.zip
├── logharbor.db          veritabanı, VACUUM INTO ile alınmış anlık görüntü
└── archive/              arşivleme çalıştıysa sıkıştırılmış günlük parçalar
    └── events-YYYY-MM-DD.jsonl.br
```

İkisi de gerekli. Arşivleme bir kez çalıştıktan sonra veritabanında yakın
tarihli olaylar ve arşivlenmiş günlerin yalnızca *dosya adları* bulunur —
geçmişin kendisi `archive/` içindedir. Sadece veritabanını yedeklemek, üretemediği
günleri listeleyen bir instance geri getirir. Bu yüzden veritabanı arşivlenmiş
gün listeliyor ama hiçbirinin dosyası yerinde değilse (örneğin arşiv volume'ü
bağlı değilse) yedekleme hata verir; klasörün yolu sunucu logundadır. Yalnızca
bazı dosyalar eksikse yedek alınır, eksik sayısı loga yazılır.

Geri yükleme — zip'i veri volume'üne aç:

```bash
docker compose stop logharbor
docker run --rm -v logharbor_logharbor-data:/data -v "$PWD":/backup alpine \
  sh -c 'owner=$(stat -c "%u:%g" /data) && \
         apk add --no-cache unzip >/dev/null && \
         unzip -o /backup/logharbor-backup-YYYYMMDD-HHmmss.zip -d /data && \
         chown -R "$owner" /data'
docker compose start logharbor
```

`chown` isteğe bağlı değil. LogHarbor konteyner içinde root olmayan bir
kullanıcı olarak çalışır; root ile açılan dosyalara yazamaz ve sunucu açılışta
`SQLite Error 8: attempt to write a readonly database` ile ölür. Sahipliği
`/data` üzerinden okumak, imaj hangi uid'i kullanırsa kullansın doğru sonucu
verir.

Volume adının başında compose projesinin adı bulunur (proje klasörü
`logharbor` ise `logharbor_...`); tam adı `docker volume ls` gösterir.

Kaynaktan çalıştırıyorsan: backend'i durdur, zip'i `LogHarbor__DatabasePath`
konumunun bulunduğu dizine (varsayılan `data/`) aç, yeniden başlat.

Eski, yalnızca `.db` içeren bir yedek de geri yüklenir — dosyayı
`logharbor.db` olarak yerine koy. Dosyası eksik kalan arşiv günü, Settings
sayfasında çıkarılmak üzere sunulmak yerine **dosya yok** olarak görünür; yani
boşluk sessiz kalmaz. Arşivlenmiş günlerin hepsi bu durumdayken yeni yedekleme
yukarıda anlatıldığı gibi hata verir. `archive/` klasörünün kendisi yoksa
arşivleme de hata verir, çünkü volume'ü bağlanmamış olabilir: volume'ü bağla;
dosyalar tamamen kaybolduysa klasörü, sunucunun kullanıcısı yazabilecek şekilde
oluştur.

## Sürüm yükseltme

Yeni kod, aynı veri volume'ü. Şema değişiklikleri numaralı SQL dosyaları
hâlinde açılışta, sırayla, her biri kendi transaction'ında uygulanır ve
`schema_migrations` tablosuna yazılır. Yani yükseltme, yeniden derleyip
yeniden başlatmaktan ibarettir:

```bash
git pull
docker compose up -d --build
```

Kaynaktan çalıştırıyorsan: `git pull`, ardından backend'i aynı
`LogHarbor__DatabasePath` ile yeniden çalıştır.

Maliyeti yoksa önce yedek al — Settings sayfasındaki indirme bağlantısı ya da
yönetici oturumuyla `GET /api/admin/backup`.

Açılış logu uygulanan her migration'ı ve toplam sayısını yazar:

```
info: LogHarbor.Migrations[0]
      Applied migration 014_ingest_rejections.sql
info: LogHarbor.Migrations[0]
      Schema upgraded: 7 migration(s) applied
```

Sıradan bir yeniden başlatmada bunların hiçbiri çıkmaz. Yeniden derledikten
sonra bakılacak fark budur: sessizlik, migration adımının atlandığı değil,
şemanın zaten güncel olduğu anlamına gelir. Başarısız olan bir migration tüm
açılışı beraberinde götürür (transaction geri alınır, süreç kapanır); dolayısıyla
`/healthz` cevaplıyorsa şema, o derlemenin beklediği şemadır.

**Geri dönüş.** Migration'lar tek yönlüdür ve dosya adına göre izlenir; bu yüzden
yeni bir veritabanına karşı başlatılan eski bir derleme hiçbir şeyi geri almaya
çalışmaz, bildiği tüm migration'ları atlayıp çalışır. Ölçüldü: 001–007 şemasıyla
doldurulmuş bir veritabanı 014'e yükseltildi ve sonra eski derlemeye geri
verildi — sorunsuz açıldı, sıcak olayları, yeni derlemenin yazdığı olayı ve
arşivlenmiş günleri okudu. Bu tek bir ölçüm, her sürüm çifti için garanti değil:
veriyi *yeniden yazan* bir migration'ın üzerinden geri dönmek yine yedeği
gerektirir. Daha önce çalıştırmadığın bir sürüme geçiyorsan önce yedek al.
