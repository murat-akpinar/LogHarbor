# LogHarbor

[![License: GPL v3](https://img.shields.io/badge/license-GPL%20v3-1a1a1a?style=flat-square&labelColor=1a1a1a&color=8a6f3a)](LICENSE)
[![Built with Claude Code](https://img.shields.io/badge/built%20with-Claude%20Code-1a1a1a?style=flat-square&labelColor=1a1a1a&color=d8b66b)](https://claude.com/claude-code)
[![Status](https://img.shields.io/badge/status-active-1a1a1a?style=flat-square&labelColor=1a1a1a&color=4a9e6b)](https://github.com/murat-akpinar/LogHarbor)
[![.NET](https://img.shields.io/badge/.NET-10.0-1a1a1a?style=flat-square&labelColor=1a1a1a&color=512bd4)](https://dotnet.microsoft.com)
[![React](https://img.shields.io/badge/React-19-1a1a1a?style=flat-square&labelColor=1a1a1a&color=61dafb)](https://react.dev)
[![SQLite](https://img.shields.io/badge/SQLite-JSON1%20%2B%20FTS5-1a1a1a?style=flat-square&labelColor=1a1a1a&color=003b57)](https://www.sqlite.org)
[![Docker](https://img.shields.io/badge/docker-ready-1a1a1a?style=flat-square&labelColor=1a1a1a&color=2496ed&logo=docker&logoColor=fff)](https://www.docker.com)

[Seq](https://datalust.co/seq)'ten esinlenmiş, kendi sunucunda barındırılan yapısal log
sunucusu. Yapısal log olaylarını (CLEF/JSON) toplar, tek bir SQLite dosyasında saklar; arama,
canlı akış, panolar ve uyarılar için bir web arayüzü sunar.

<p align="center">
  <a href="images/Dashboard.png">
    <img src="images/logharbor-promo.avif" width="860"
         alt="LogHarbor iş başında: panel, canlı olaylar, hatalar, tekrar oynatılan bir istek ve trafik haritası">
  </a>
</p>
<p align="center"><sub>Gerçek sayfalar, örnek verilerle. Panelin tam boy
görüntüsü için tıkla.</sub></p>

*[English README](README.md)*

**Yeni misin?** [5 dakikada çalıştır](docs/running-in-5-minutes.md) — container'ı
başlat, giriş yap, anahtar oluştur, ilk log satırını ekranda gör.

- **Arama**: Seq benzeri filtre dili (`@Level = 'Error' and Elapsed > 500`)
- **Canlı akış (live tail)**: SignalR üzerinden, filtre sunucu tarafında uygulanır
- **Sinyaller**: kaydedilmiş filtreler, tek tıkla açılıp kapanır
- **Panel**: seviye histogramı, özet kartları, yoğunluk haritası
- **Hatalar**: mesaj şablonuna göre gruplanmış en sık hatalar ve arkalarındaki istisnalar,
  kaynak konumlarıyla
- **Performans**: istekler (uç noktalar + durum kodları), maliyete göre SQL sorguları ve kendi
  p95 baseline'ından yavaşlayan işlemler
- **Servisler**: loglardan servis başına RED özeti (olay hızı, hata %, p95)
- **Kullanıcılar**: kullanıcı id'si başına etkinlik
- **Canlı trafik haritası**: izlenen bütün istekler olurken tek haritada, uygulama bazında
- **Trace**: bir isteği servisler arasında izle; OTLP span'leri waterfall olarak çizilir
- **Uyarılar**: bir filtre ya da sinyal belirlenen sürede N olayı yakalarsa webhook — ya da
  sustuğunda dead man's switch; Slack / Discord / generic gövde
- **Arşiv**: eski olaylar günlük Brotli parçalarına sıkıştırılır, istendiğinde geri açılır
- **Seq uyumlu**: mevcut Seq sink'leri LogHarbor'a olduğu gibi log gönderebilir — Seq'in
  her iki gövde formatı da, gerçek Serilog, winston-seq ve seqlog istemcileriyle doğrulandı
- **Sessiz kayıp yok**: LogHarbor'un reddettiği her toplama isteği sayılır, loglanır ve
  gösterilir; yanlış yapılandırılmış bir istemci olayları fark edilmeden kaybedemez
- Tek süreç, tek container, tek SQLite dosyası

---

## Hızlı başlangıç (Docker)

```bash
LOGHARBOR_ADMIN_PASSWORD='...' docker compose up -d
```

compose olmadan:

```bash
docker build -t logharbor .
docker run -d --name logharbor -p 5000:5000 -v logharbor-data:/data \
  -e LOGHARBOR_ADMIN_PASSWORD='...' \
  --cap-drop ALL --log-driver local logharbor
```

`--log-driver local`, container'ın kendi logunu 100 MB ile sınırlar; Docker onu yoksa sonsuza
kadar saklar. `--cap-drop ALL`, LogHarbor'ın kullanmadığı yetkileri bırakır. `docker-compose.yml`
ikisini de zaten içeriyor.

`...` yerine en az 8 karakterlik kendi parolanı yaz. http://localhost:5000 adresini aç ve
**admin** kullanıcısı ile bu parolayla gir. Ardından
**Settings** sayfasından bir API key oluştur — token **yalnızca bir kez** gösterilir.

Varsayılan parola yok. `LOGHARBOR_ADMIN_PASSWORD` verilmezse yeni bir sunucu başlamaz ve nedenini
loguna yazar: bilinen bir varsayılan olsaydı, sunucuya ilk ulaşan kişi yönetici parolasını
belirlerdi. `admin` hesabı yalnızca ilk açılışta oluşturulur, sonraki açılışlarda bu değişken
gerekmez; sonraki hesaplar
(`admin` / `viewer` rolleri) Settings sayfasından yönetilir. Log gönderimi her zaman API key
ile çalışır, bunlardan etkilenmez.

Active Directory ya da LDAP sunucun varsa, kullanıcılar kendi alan hesaplarıyla da giriş
yapabilir — yönetici mi izleyici mi olduklarına grup üyelikleri karar verir ve LogHarbor'da
önceden hesap açılması gerekmez. Dosyadan değil, Settings sayfasından yapılandırılır:
[docs/ldap.md](docs/ldap.md).

### Düz HTTP üzerinde test (ev / yerel ağ)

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

### Reverse proxy olmadan HTTPS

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

### Reverse proxy arkasında: proxy'nin adresini yaz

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

## Hızlı başlangıç (kaynaktan)

.NET 10 SDK ve Node 22.13+ gerekir (Docker imajı Node 26 ile derlenir).

```bash
# terminal 1 — backend :5000 (Swagger arayüzü /swagger, yönetici oturumunun arkasında)
LOGHARBOR_ADMIN_PASSWORD='...' dotnet run --project backend/LogHarbor.Api

# terminal 2 — frontend geliştirme sunucusu :5173, /api ve /hubs'ı backend'e yönlendirir
cd frontend && npm install && npm run dev
```

**http://localhost:5173** adresini aç — :5000'i değil. Backend, SPA'yı
`backend/LogHarbor.Api/wwwroot` altında commit'lenmiş paketten sunar; o paket en son ne zaman
yeniden derlendiyse o kadar günceldir, yani :5000 sana az önce klonladığın koddan daha eski
bir arayüz gösterebilir. Docker imajında bu sorun yok: frontend'i kendi aşamasında derliyor.
`LogHarbor__DatabasePath` başka bir şey söylemedikçe veritabanı
`backend/LogHarbor.Api/data/` altına düşer.

**admin** kullanıcısı ile bu parolayla giriş yap — yukarıdaki Docker yolundaki gibi.

Testler:

```bash
dotnet test backend
cd frontend && npm test && npm run build && npm run lint
```

---

## Web arayüzü

Her şey giriş kapısının arkasındadır. Üst çubuk iki bölgeden oluşur: dar pencerede kendi
aralarında kayan sayfa sekmeleri, ve sağ kenara sabitlenmiş, hiç kaymayan bir grup —
**Log gönder**, EN/TR dil düğmesi ve çıkış. Tek tema vardır ve koyudur; gerekçesi
[docs/frontend.md](docs/frontend.md) dosyasında.

**Zaman boyutu olan her sayfada** (Panel, Olaylar, Hatalar, Performans, Servisler,
Kullanıcılar) sağ üstte aynı iki kontrol durur:

```
[ ● Canlı ]  |  [ Son 1 saat ▾ ]
```

- **Canlı** kayan bir pencere tutar ve 10 saniyede bir tazeler. Varsayılan olarak
  açıktır (son 1 saat) ve bir sayfada seçtiğin aralık diğerlerinde de geçerlidir.
  Olaylar sayfasında Canlı gerçek bir soket aboneliğidir (SignalR) ve
  noktanın rengi bağlantıyı gösterir: yeşil bağlı, amber bağlanıyor, kırmızı koptu.
- **Zaman aralığı** hazır bir aralık ya da elle başlangıç/bitiş seçer. Aralık seçmek Canlı'dan
  çıkar — belirli bir pencere ile "şu an" birbiriyle çelişir — böylece ikili imlecin altında
  kaymaz.

Seviye renkleri her yerde aynıdır (rozetlerde, grafiklerde, çiplerde): Verbose mor, Debug
camgöbeği, Information mavi, Warning amber, Error kırmızı, Fatal gül.

### Panel (`/`)

İkinci ekranda açık bırakılacak sayfa. Üstte bir sıra rakam (olaylar, hata oranı,
ortalama ve p95 gecikme, aktif servisler), altında dört bölüm: **Etkinlik** (olay sayısı, süre ve
istekler tek zaman ekseninde), **Hatalar ve performans** (en sık hatalar, en sık istisnalar, en
yoğun rotalar, en yavaş işlemler), **Servisler ve kullanıcılar**, ve sistemin gerçekte ne zaman
yoğun olduğunu gösteren **saat × haftanın günü yoğunluk haritası**.

Histogramda bir çubuğa tıklayınca o dilim Olaylar'da açılır; histogram üzerinde sürükleyerek
daha dar bir pencereye yakınlaşırsın (bu aynı zamanda Canlı'yı durdurur). Her kart özetlediği
sayfaya bağlanır.

En üstte iki panel yalnızca söyleyecek sözü varken çıkar. **Bakmaya değer**, kural yazılmadan
bulunan değişiklikleri söyler: yavaşlayan bir işlem, susan bir servis. **Reddedilen toplama**, son
7 günde LogHarbor'un geri çevirdiği istekleri sayar. O olaylar aşağıdaki hiçbir grafikte yok —
hiç kaydedilmediler — dolayısıyla görünecekleri tek yer burası.

### Olaylar (`/events`)

Akışın kendisi; bütün derin bağlantıların vardığı yer.

- **Filtre kutusu** (`/` tuşu): `timeout` gibi bir kelime ya da `StatusCode >= 500` gibi
  [filtre dilinde](#sorgu-dili) bir ifade yaz, Enter onu diğerlerinin yanına çip olarak ekler.
  Yazarken alan, işleç ve değer önerir, son 10 filtreni hatırlar. **+ Filtre ekle** aynı çipleri
  tıklayarak kurar. Hazır örnekler: [filtre rehberi](docs/filter-guide_TR.md).
- **Seviye çipleri** bir veya birkaç seviyeye daraltır. `|` işaretinin sağındaki her şey senin
  kaydettiğin **Sinyaller**'dir — açtığında filtreye AND'lenirler.
- **Liste** sanallaştırılmıştır ve keyset ile sayfalanır; ne kadar aşağı inersen in akıcı kalır.
  Canlı açıkken yeni olaylar vurguyla başa eklenir; aşağı kaydırdığında ekleme durur ve bir
  şerit bekleyen olay sayısını sayar.
- **Bir satıra tıkla**, detay paneli açılır: tıklayınca filtreleyen kimlik çipleri, property
  ağacı (iç içe değerler katlanır) ve property başına filtrele/kopyala, kaynak konumuyla
  birlikte exception, "bu olayın çevresi" (±2 dk) ve en altta katlanmış ham JSON.
  Olay bir trace id taşıyorsa **İzi görüntüle** filtreyi `@TraceId = '…'` yapar ve isteği
  waterfall olarak çizer — OTLP span'i gönderiyorsan gerçek span'lerle, göndermiyorsan log
  zaman damgalarından çıkarılarak.
- **Sütunlar** herhangi bir property'yi listeye sütun olarak ekler, **Zaman** mutlak/göreceli
  damga arasında geçiş yapar, **Dışa aktar** mevcut filtre + aralığı JSON veya CSV indirir.
- **Klavye**: `/` aramaya odaklan, `j`/`k` seçimi gezdir, `Esc` paneli kapat, `?` yardım.

### Hatalar (`/errors`)

Neyin hata verdiği, iki tabloda; aralık içinde ilk kez görülenlerde `yeni` rozeti vardır:

- **En sık hatalar**, mesaj şablonuna göre gruplanmış; yani `Order {OrderId} failed` kaç farklı
  sipariş numarası basmış olursa olsun tek satırdır. Tıklayınca olayları açılır.
- **İstisnalar**, tipine göre gruplanmış: sayı, eğilim, ilk ve son görülme, ve **Kaynak** — en son
  stack trace'inden ayrıştırılan `dosya:satır` (.NET, PHP, Python ve Node biçimleri). Bir satırı
  açtığında en son oluşumu, aynı trace'in diğer olaylarıyla birlikte gelir; hatayı aramak yerine
  bağlamıyla okursun.

### Performans (`/performance`)

Neyin yavaş olduğu, iki sekmede: **İstekler** ve **Sorgular**. Açık sekme adreste kalır.

**Normalden yavaş**, İstekler sekmesinin en üstünde: bu penceredeki p95'i, kendisinin
önceki baseline'ını aşan işlemler. Kimsenin henüz bildirmediği yavaşlamayı bulan bölüm burasıdır.

**İstekler** — HTTP uç noktaları RED tablosu olarak: işlem başına olay/dk, hata %, p95
`Elapsed` ve eğilim sparkline'ı; her sütuna göre sıralanabilir. Üstünde saat ekseni ve imleç ipucu olan yığılmış
**durum kodu grafiği** (1/2/3xx, 4xx, 5xx); bir gösterge çipine tıklamak o sınıfı yalnızlaştırır
ve tabloyu da onunla daraltır. Satırlar ilgili Olaylar aramasına gider.

Beslemek için istek tamamlandı olayında `StatusCode` ve `Elapsed` logla — ASP.NET Core ve pek
çok framework bunu zaten yapıyor.

Satırlar route'a göre gruplanır ve önce path'teki id'ler katlanır: `/api/orders/41973` logglayan
bir uygulama, sipariş başına bir satır yerine tek bir `/api/orders/{id}` satırı olarak okunur.
Bu kulağa geldiğinden önemlidir: olmadan, uygulamanın en yoğun route'u binlerce tek-vuruşluk
satıra dağılıp tablodan tamamen kaybolur, p95'i de aynı id'ye denk gelmiş iki üç istek üzerinden
ölçülür.

**Sorgular** — veritabanı işlerin, SQL metnine göre gruplanmış: solda ifade başına
çağrı sayısı, toplam süre, ortalama ve p95; birini seçtiğinde sağ panelde tam SQL, istatistik kutucukları, bağlantı,
eğilim ve son oluşumlar, Olaylar'a bir bağlantıyla birlikte.

Varsayılan olarak EF Core'un `Executed DbCommand` biçimini okur; logger'ın farklı adlar
kullanıyorsa sekmenin üstünden property adlarını (`commandText` / `elapsed`) değiştir.

### Servisler (`/services`)

Servis başına tek satır; kimlik `service.name` (OTLP) ya da `Service` (CLEF/Seq): olay hızı,
hata %, p95 `Elapsed`, eğilim. "Hangi servisin günü kötü geçiyor" sorusunun en hızlı cevabı.

Tablonun üstünde, sunucunun kendi servisleri için bir **durum panosu** — systemd unit'leri ve Docker
container'ları — bir makineye [`tools/service-probe`](docs/service-status.md) kurduysanız.
Servis başına bir kutu: yeşil ayakta, kırmızı kapalı, sarı sağlıksız ya da sinyal yok, gri
"sonda bakamadı". Birine tıklayınca o servisin bütün açılma/kapanma geçmişi Olaylar'da açılır.
Sonda yoksa pano da yok.

Sayfanın en üstünde **Trafik**, OpenTelemetry izi gönderen bütün istekleri tek bir canlı haritada gösterir:
üstte dakikadaki istek, hata oranı ve p95, altta son istekler. Çok kullanılan yol kalın, hata alan yol
kırmızıdır ve beş dakika hatasız çalışınca yeşil ✓ işaretine döner; yeni istekler çizgilerde akar, hatalı çağrıda kırmızı olup yarı yolda durur. Yalnızca bir uygulamadan geçen istekleri görmek için onu
seç ya da kutusuna tıkla; bir isteği oynatmak için listede ona tıkla; başarısız istekte hatanın çıktığı adım ve sebebi yazar. Haritanın altında renklerin
açıklaması vardır: yalnızca kırmızı sorun demektir, yeşil ✓ yeniden çalıştığını söyler, diğer renkler uygulamaları ayırır.

Tek sunucuda birkaç proje varsa her uygulamaya projesini söyle, sayfa uygulamadan önce projeyi
listeler: `OTEL_RESOURCE_ATTRIBUTES=service.namespace=projem`. Bunu vermeyen uygulamalar "Projesiz"
altında görünür.

### Kullanıcılar (`/users`)

Bu sayfa *loglarında görünen* kişilerle ilgilidir, LogHarbor'a giriş yapan hesaplarla değil —
onlar Settings altında yaşar, ve bir dizin kullanıcısının orada hiç kaydı olmaz.

Aynı biçim, kullanıcı başına: olay, hata, son görülme, eğilim. Varsayılan gruplama property'si
`UserId` — başka bir tane yaz (`TenantId`, `AccountId`, …) ve yeniden gruplansın. Derin
bağlantılar sayısal ve metin id'leri doğru işler.

### Uyarılar (`/alerts`)

Bir kural = filtre (kendi filtresi ya da kayıtlı bir sinyal) + koşul + webhook; dakikada bir değerlendirilir:

- **at-least** — filtre pencere içinde N olay yakalarsa tetikler.
- **silence** (ölü adam düğmesi) — bir zamanlar *canlı olan* bir filtre tam bir pencere boyunca
  hiçbir şey üretmezse tetikler. Nabız izleyen budur: log basmayı bırakan bir servis, ölen bir
  prob, kaybolan bir makine.

Gövde biçimi Slack, Discord veya generic JSON — incoming webhook URL'sini yapıştır ve uygun
biçimi seç. Tetikledikten sonra kural bir pencere boyunca soğur; bozuk bir webhook her dakika
dövülmez.

**Sinyaller** sekmesinde kaydedilmiş filtreler durur; kaydederken doğrulanır. Olaylar
sayfasında birer düğmedir ve uyarı kurallarının girdisidir — arama çubuğuna yazabildiğin her şey sinyal olabilir.

### Ayarlar (`/settings`)

API anahtarları (oluştur, bir kez kopyala, iptal et), kullanıcılar ve roller, sağlık bilgisi ve
veritabanı boyutu, tek tıkla veritabanı yedeği, ve arşiv bölümü: olaylar kaç gün sonra
sıkıştırılsın, çıkarılmış veri ne kadar tutulsun, arşivler ne zaman silinsin — ayrıca
arşivlenmiş günlerin listesi ve her birinde bir **Çıkar** düğmesi; sıkıştırılmış bir günü
aramaya geri getirmenin yolu budur.

Bu alanların altında iki türetilmiş satır var. Biri zaman politikasını cümleye çeviriyor
(`0-1 gün sıcak → 1-7 gün sıkıştırılmış → 7 gün sonra silinir`). Diğeri boyut tavanını tarihe
çeviriyor: saatlik bakım geçişi veritabanı boyutunu kaydediyor, sayfa da dosyanın ne hızla
büyüdüğünü ve en eski gün silinmeye başlamadan önce kaç günlük yer kaldığını söylüyor. Yeni
bir kurulum, tek ölçümden tahmin yürütmek yerine hâlâ ölçtüğünü söyler.

**Bir tavan koymaya değer.** Varsayılanı 0'dır (kapalı), çünkü geçmiş silen bir ayar habersiz
gelmemeli — ama diğer üç ayarın hepsi *zaman* cinsinden, ve zaman bir disk için yanlış birim.
Konuşkan bir servis ya da bir log döngüsü, "365 gün sonra sil" vakti gelmeden çok önce diski
doldurur; ve yazamayan bir LogHarbor, en eski gününü kaybetmiş olandan daha kötüdür.

Sunucunun normal işleyişte asla ulaşmaması gereken bir sayı seçin. Önce oturacağı boyutu
kestirin — günlük büyüme × sıcak tutulan gün sayısı, artı sıkıştırılmış kuyruk; ikisini de
Settings sayfası artık raporluyor — sonra bunun birkaç katını pay bırakın ve boş diskin rahatça
altında kaldığını doğrulayın. Bunun yazıldığı örnekte: günde 25 MB, 90 gün sıcak, yani oturacağı
boyut ~2.7 GB; tavan 10 GB yapıldı ve sayfa "tavana yaklaşık 396 gün sonra ulaşır" dedi. O
sayının 365 günlük saklamadan *sonra* olması, tavanın doğru boyutlandığının işareti — zaman
politikası yönetmeye devam eder, tavan yalnızca anormal bir şey olursa devreye girer.

Son kart dizin ile giriş (LDAP / Active Directory): sunucu, base DN, kullanıcı adının nasıl
bind'e dönüştüğü, ve yöneticiye/izleyiciye eşlenen iki grup. Hiçbir sır saklanmaz — LogHarbor
giriş yapan kişinin kendisi olarak bind eder — ve bir **Test** düğmesi, tek bir kullanıcı adı
ve parolayı dizine sorup dönen grupları ve kazandırdıkları rolü gösterir, oturum açmadan.
Bu düğmeye bas: bir seviye derinde kalmış base DN'i ya da sizin domainde başka türlü yazılmış
bir grubu, aksi halde biri giriş yapmaya çalışana kadar göremezsin — ve o an gördüğün şey,
sebebi yazmayan bir 401 olur. Ayrıntılar: [docs/ldap.md](docs/ldap.md).

### Log gönder (`/send`)

Veriyi içeri nasıl alacağını anlatan sayfa — manuel değil, bir seçim olarak. Üst çubuktan her
an ulaşılır; ayrıca Ayarlar, ilk kurulum paneli ve Panel'in boş durumundan da bağlanır.

İki adlandırılmış seçenek (**OpenTelemetry**, **Serilog**) ve bir ham HTTP yedeği. Her birinde
bu kurulumun kendi adresi doldurulmuş snippet, ve sayfayı bu dokümana giden bir linkten ayıran
asıl kısım: **seçersen ne geliyor** — seviye, mesaj, mesaj şablonu, özellikler, iz kimliği,
servis adı; alan alan. Bu listeler dokümandan okunmuş değil, canlı bir sunucuya karşı ölçülmüş
sonuçlardır.

Listeden bir anahtar seç, adı snippet'e yazılsın; ya da yerinde yeni bir tane oluştur, snippet
gerçek token'ı alsın. **Mevcut** bir anahtarın token'ını dolduramaz ve bunu söyler: token
yalnızca oluşturulurken bir kez gösterilir, sonrasında sadece özeti saklanır.

Tam UI referansı: [docs/frontend.md](docs/frontend.md).
---

## Log gönderme

`/send` sayfasının sunduğu üç yolun yazılı hâli; birini ya da birkaçını birden kullanabilirsin.

### Uygulamanın içinden — yapısal alanlarla

LogHarbor'un ingestion ucu Seq ile aynı teli konuşur: aynı yol, Seq'in her iki gövde formatı
(CLEF ve `{"Events":[...]}` zarfı), ve `X-LogHarbor-ApiKey` yanında `X-Seq-ApiKey` header'ı da
kabul edilir. Yani **mevcut bir Seq sink'ini LogHarbor'a yönlendirmen yeterli** — batching,
retry ve tampon (buffer) desteğiyle birlikte gelir.

Serilog (.NET), `dotnet add package Serilog.Sinks.Seq`:

```csharp
Log.Logger = new LoggerConfiguration()
    .WriteTo.Seq("http://localhost:5000", apiKey: Environment.GetEnvironmentVariable("LOGHARBOR_API_KEY"))
    .CreateLogger();

Log.Error(ex, "Order {OrderId} failed for {Customer}", 123, "acme");
```

`OrderId` ve `Customer` artık sorgulanabilir birer alan; ayrıca `Order {OrderId} failed`
olaylarının hepsi, id'si ne olursa olsun, Hatalar sayfasında tek bir hata olarak gruplanır.

`seqlog` (Python) ve `@datalust/winston-seq` (Node) da aynı şekilde çalışır. Örnekleri
[docs/ingestion-app.md](docs/ingestion-app.md) içinde — tahmin etmek yerine oradan bak,
çünkü ikisinde de olayı sessizce kaybettiren tuzaklar var.

#### Gerçekten doğrulanan ne

Aşağıdaki sink'lerin her biri çalışan bir LogHarbor'a yönlendirildi, bir yapısal olay
gönderildi ve kaydedilen satır geri okundu. Bilerek tekrar tekrar: burada asıl arıza türü,
bir kez teslim edip sonraki dördünü düşüren sink — ve tek bir yeşil çalıştırma bu ikisini
birbirinden ayırmıyor.

| SDK | Gönderdiği | Doğrulama | Dikkat |
|---|---|---|---|
| `Serilog.Sinks.Seq` (.NET) | CLEF | 3 / 3 | kısa ömürlü process çıkmadan `Log.CloseAndFlush()` |
| `@datalust/winston-seq` (Node) | `Events` zarfı | 5 / 5 | yalnızca ESM — `require` değil `import`; `logger.close()` transport'u **boşaltmaz**, `await transport.flush()` boşaltır |
| `seqlog` (Python) | `Events` zarfı | 5 / 5 | `logging.error()` değil, adlandırılmış `getLogger()`; flush asenkron, process onu geçirmeli (tek başına `logging.shutdown()` olayı kaybediyor) |
| `NLog.Targets.Seq` (.NET) | CLEF | test edilmedi | aynı `serverUrl` + `apiKey` ayarları; çalışması beklenir ama bu çıkarım, sonuç değil |

Doğrulanan üç sink de aynı satırı üretiyor: `Error` seviyesi, gruplama için korunmuş
şablon, ve sorgulanabilir `OrderId` / `Customer` alanları.

#### Hiçbir şey gelmiyorsa

Reddedilen bir sink ile söyleyecek sözü olmayan sink birbirinin aynısı görünür. Çoğu hatayı
yutar — ki doğrusu budur, loglama uygulamanın içine hata fırlatmamalı — yani uygulama
sorunsuz çalışır, olaylar da ortada yoktur.

LogHarbor geri çevirdiği her toplama isteğini kaydediyor, yani bakılacak bir yer var:
Dashboard'un tepesinde kırmızı panel (sadece gösterecek bir şey varken çıkar), aynı veri
`GET /api/stats/ingest-rejections` ucunda, ve her reddediş için sunucu log'unda bir uyarı.
API anahtarını, sebebi, kaç isteği ve son hatayı söyler — genelde bozuk istemciyi ona
dokunmadan teşhis etmeye yeter.

Orada da hiçbir şey yoksa istekler LogHarbor'a hiç ulaşmıyordur: yanlış URL veya port,
araya giren bir proxy, ya da hiç flush etmemiş bir sink.

Başka bir dil/kütüphane kullanıyorsan CLEF'i kendin gönder (satır satır, JSON dizisi değil):

```bash
curl -X POST http://localhost:5000/api/events/raw \
  -H "X-LogHarbor-ApiKey: logharbor_token_buraya" \
  -H "Content-Type: application/vnd.serilog.clef" \
  --data-binary "{\"@t\":\"$(date -u +%Y-%m-%dT%H:%M:%SZ)\",\"@l\":\"Error\",\"@mt\":\"Order {OrderId} failed\",\"OrderId\":123}"
```

`@t`'yi yukarıdaki gibi o anın zamanıyla damgala. Bu, olayın kendi zaman damgası ve zamana
bağlı her görünüm onun üzerinde bir pencere; buradaki gibi bir sayfadan kopyalanmış sabit bir
tarih `201` ile kabul edilir ama arayüzün açıldığı son bir saatlik pencerenin dışına düşer —
olay kaydedilmiş ama görünmez olur, başlangıç için kafa karıştırıcı bir durum.

### OpenTelemetry (OTLP)

Herhangi bir OTel SDK'sı veya Collector, Seq sink'i olmadan doğrudan log gönderebilir:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5000
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS=X-LogHarbor-ApiKey=<anahtarınız>
```

`/v1/logs` hem protobuf hem JSON kodlamasını kabul eder; OTLP trace'leri ise `/v1/traces`
üzerinden (span'ler Olaylar sayfasında trace waterfall olarak çizilir).

Mesaj şablonun hangi SDK'yı kullanırsan kullan yolculuktan sağ çıkar: LogHarbor onu
`message_template.text` (Serilog'un OTel sink'i) ya da `{OriginalFormat}` (.NET, Python ve
Log4j2 köprüleri) alanından okur — yani `Order {OrderId} failed` Hatalar sayfasında her sipariş
için ayrı bir hata değil, tek bir hata olarak gruplanır. İz kimliği ise log aktif bir span
içinde yazıldığında taşınır. Collector yapılandırması ve alan eşleme tablosu için
[docs/ingestion-otlp.md](docs/ingestion-otlp.md).

### Docker container'larından — uygulamaya hiç dokunmadan

İzlenen makinede tek bir Vector container'ı çalıştırırsın. Makinedeki bütün container'ların
stdout/stderr'ini okuyup LogHarbor'a gönderir; compose proje ve servis adını etiket olarak ekler,
böylece `App = 'shop-api'` ve `Service = 'backend'` filtreleri proje başına hiçbir ayar
yapmadan çalışır. Bedeli: log satırları yapısal alanlar olarak değil, düz metin olarak gelir.

Kurulum: [docs/ingestion-docker.md](docs/ingestion-docker.md).

### Servis durumu (ayakta mı?)

"nginx ayakta mı?" sorusu için ayrı bir uptime altyapısı gerekmiyor: makinede çalışan küçük bir
prob dakikada bir `systemctl is-active` / `docker inspect` çalıştırıp cevabı normal bir log olayı
olarak gönderiyor (`up` = 1 veya 0, `Source = 'service-probe'` etiketiyle). Uyarı tarafı zaten
var olan ölü adam düğmesi: `up = 1` nabzını yakalayan bir signal ve bir `silence` kuralı — tek
kural hem servisin, hem probun, hem de makinenin ölmesini yakalıyor.

```bash
python3 service-probe.py --dry-run        # ne göndereceğini gösterir
python3 service-probe.py --setup-alerts --webhook https://hooks.slack.com/... --format slack
```

Araç [tools/service-probe/](tools/service-probe/README.md) altında; tasarım ve olay şeması
[docs/service-status.md](docs/service-status.md) içinde.

---

## Sorgu dili

```
@Level = 'Error' and StatusCode >= 500
(UserId = 42 or UserId = 43) and not RequestPath like '/health%'
@Message contains 'timeout'
Has(OrderId) and @Level = 'Warning'
'connection refused'                     -- serbest metin, tam metin araması yapılır
```

**[Filtre rehberi](docs/filter-guide_TR.md)**: neyi bulmak için ne yazılır, bir filtre neden
sonuç vermez. Dilin tamamı: [docs/query-language.md](docs/query-language.md).

---

## Yapılandırma

Ortam değişkenleri (ya da `appsettings.json` içinde `LogHarbor:` altında):

| Ayar | Varsayılan | Anlamı |
|---|---|---|
| `LogHarbor__DatabasePath` | `data/logharbor.db` | SQLite dosyasının konumu |
| `LogHarbor__MaxBatchBytes` | 5 MB | İstek başına en büyük gönderi boyutu |
| `LogHarbor__MaxEventBytes` | 256 KB | Tek bir olayın en büyük boyutu |
| `LogHarbor__IngestRateLimitPerMinute` | 1200 | API key başına dakikalık gönderim sınırı |
| `LogHarbor__LoginRateLimitPerMinute` | 10 | IPv4 adresi ya da IPv6 /64 ağı başına dakikalık giriş denemesi sınırı |
| `LogHarbor__RetentionDays` | 365 | N günden eski arşivlenmiş veriyi sil |
| `LogHarbor__Archive__CompressAfterDays` | 90 | N günden eski olayları sıkıştır (0 = kapalı) |
| `LogHarbor__Archive__HydrationKeepDays` | 1 | Çıkarılan arşiv gününü önbellekte N gün tut |
| `LogHarbor__Archive__MaxDatabaseBytes` | 0 (kapalı) | Veritabanı dosyası için sert tavan; aşılınca veritabanındaki en eski günler yaşlarına bakılmadan silinir; sıkıştırılmış arşiv dosyaları kalır. Pozitif bir değer en az 64 MB olmalı |
| `LogHarbor__ArchivePath` | veritabanının yanında `archive/` | Sıkıştırılmış günlük parçaların yazıldığı yer |
| `LogHarbor__SeedDefaultAdmin` | `true` | Kullanıcı tablosu boşsa admin hesabını oluştur. `false` iken boş bir sunucu, hesap açılana ya da LDAP etkinleşene kadar **herkese açıktır** |
| `LogHarbor__AllowInsecureCookie` | `false` | Oturum çerezini `Secure` olmadan ver, böylece düz HTTP üzerinde giriş çalışır (yalnızca test/yerel ağ; HTTPS varsa `false` bırak) |
| `ASPNETCORE_URLS`, `Kestrel__Certificates__Default__Path`, `…__KeyPath` | `http://+:5000`, *(boş)* | Dinlenecek adresler ve `https://` olanlar için PEM sertifika ile anahtarı (bkz. [Reverse proxy olmadan HTTPS](#reverse-proxy-olmadan-https)) |
| `LogHarbor__KnownProxies__0`, `__1`, … | *(boş)* | `X-Forwarded-For` başlığına güvenilecek her reverse proxy'nin IP adresi. Boş değer ayarsız sayılır; IP adresi olmayan başka her değer açılışı durdurur (bkz. [Reverse proxy arkasında](#reverse-proxy-arkasında-proxynin-adresini-yaz)) |
| `LDAPTLS_REQCERT`, `LDAPNETWORK_TIMEOUT`, `LDAPTIMEOUT`, `LDAPKEEPALIVE_IDLE`, `_INTERVAL`, `_PROBES` | açılışta ayarlanır | Dizin ile giriş için libldap'ın kendi ayarları; senin verdiğin değer korunur (bkz. [docs/ldap.md](docs/ldap.md)) |
| `LOGHARBOR_ADMIN_PASSWORD` | *(boş)* | İlk yönetici hesabının parolası. En az 8 karakter, boş veritabanında zorunlu: verilmezse sunucu başlamaz. Hesap oluştuktan sonra okunmaz |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | *(boş)* | Ayarlanırsa LogHarbor kendi metriklerini (ingest hızı, sorgu gecikmesi, arşiv işi süresi, HTTP sunucu metrikleri) bu OTLP adresine gönderir; boşsa öz-telemetri tamamen kapalıdır |

Arşiv ayarları Settings sayfasından da değiştirilebilir; oradaki değerler önceliklidir.

Dizin ile girişin bu tabloda bilerek karşılığı yok: Settings sayfasından yapılandırılıp
veritabanında saklanıyor, ve dosyadan uzak tutulacak bir parolası da yok
([docs/ldap.md](docs/ldap.md)).

---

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
günleri listeleyen bir instance geri getirir.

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
boşluk sessiz kalmaz.

---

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

---

## Dokümanlar

Dokümanlar İngilizcedir (rules.md); filtre rehberinin Türkçesi de var.

| Dosya | İçerik |
|---|---|
| [docs/running-in-5-minutes.md](docs/running-in-5-minutes.md) | Sıfırdan ilk log satırına, adım adım |
| [docs/architecture.md](docs/architecture.md) | Sistemin genel yapısı ve bileşenleri |
| [docs/data-model.md](docs/data-model.md) | Olay şeması ve depolama tasarımı |
| [docs/api.md](docs/api.md) | HTTP API uçları |
| [docs/filter-guide_TR.md](docs/filter-guide_TR.md) | Filtre kutusuna ne yazılır, örneklerle |
| [docs/query-language.md](docs/query-language.md) | Filtre/arama sözdizimi |
| [docs/frontend.md](docs/frontend.md) | Arayüz yapısı ve sayfalar |
| [docs/ingestion-app.md](docs/ingestion-app.md) | Uygulama içinden log gönderme |
| [docs/ingestion-otlp.md](docs/ingestion-otlp.md) | OpenTelemetry (OTLP) ile log gönderme |
| [docs/ingestion-docker.md](docs/ingestion-docker.md) | Vector ile Docker loglarını toplama |
| [docs/archiving.md](docs/archiving.md) | Katmanlı depolama: sıkıştırma, geri açma, saklama |
| [docs/service-status.md](docs/service-status.md) | systemd/Docker servisleri için ayakta-mı durumu |
| [docs/ldap.md](docs/ldap.md) | Dizin ile giriş: alanlar, iki grup, test düğmesinin okunması |
