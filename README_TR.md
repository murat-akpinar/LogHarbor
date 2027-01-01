# LogHarbor

[![License: GPL v3](https://img.shields.io/badge/license-GPL%20v3-1a1a1a?style=flat-square&labelColor=1a1a1a&color=8a6f3a)](LICENSE)
[![Built with Claude Code](https://img.shields.io/badge/built%20with-Claude%20Code-1a1a1a?style=flat-square&labelColor=1a1a1a&color=d8b66b)](https://claude.com/claude-code)
[![Status](https://img.shields.io/badge/status-active-1a1a1a?style=flat-square&labelColor=1a1a1a&color=4a9e6b)](https://github.com/murat-akpinar/LogHarbor)
[![.NET](https://img.shields.io/badge/.NET-10.0-1a1a1a?style=flat-square&labelColor=1a1a1a&color=512bd4)](https://dotnet.microsoft.com)
[![React](https://img.shields.io/badge/React-19-1a1a1a?style=flat-square&labelColor=1a1a1a&color=61dafb)](https://react.dev)
[![SQLite](https://img.shields.io/badge/SQLite-JSON1%20%2B%20FTS5-1a1a1a?style=flat-square&labelColor=1a1a1a&color=003b57)](https://www.sqlite.org)
[![Docker](https://img.shields.io/badge/docker-ready-1a1a1a?style=flat-square&labelColor=1a1a1a&color=2496ed&logo=docker&logoColor=fff)](https://www.docker.com)

[Seq](https://datalust.co/seq)'ten esinlenmiş, kendi sunucunda barındırılan log ve iz sunucusu. Seq
istemcilerinden log, [OpenTelemetry](https://opentelemetry.io) ile log ve iz alır (HTTP üzerinden OTLP;
metrikler desteklenmez). Web arayüzünde arama, canlı akış, hatalar, yavaş istekler ve SQL sorguları,
canlı trafik haritası ve uyarılar var. Tek container olarak çalışır, verisini SQLite'ta tutar.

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
- **Tek container**, tek SQLite dosyası ve yanında sıkıştırılmış arşiv

---

## Hızlı başlangıç

```bash
git clone https://github.com/murat-akpinar/LogHarbor.git
cd LogHarbor
LOGHARBOR_ADMIN_PASSWORD='...' docker compose up -d
```

`...` yerine en az 8 karakterlik kendi parolanı yaz. Varsayılan parola yok: verilmezse yeni bir
sunucu başlamaz. Sonraki açılışlarda gerekmez.

http://localhost:5000 adresini aç, **admin** olarak gir ve **Ayarlar**'dan bir API anahtarı oluştur.
Token **yalnızca bir kez** gösterilir.

**Başka bir makineden mi açacaksın?** Düz HTTP'de parola doğru olsa bile giriş tutmaz. HTTPS'i aç ya
da güvendiğin bir ağda deneme için `LogHarbor__AllowInsecureCookie=true` ver. Reverse proxy
arkasındaysan `LogHarbor__KnownProxies__0` değerini de ayarla, yoksa bir kişinin on yanlış parolası
herkesi kilitler. Adımlar: [LogHarbor'ı canlıda çalıştırma](docs/deployment_TR.md).

Active Directory ya da LDAP hesabıyla da giriş yapılabilir: [docs/ldap.md](docs/ldap.md).

---

## Web arayüzü

| Sayfa | Hangi soruya yanıt verir |
|---|---|
| **Panel** | Şu an genel durum ne: olay sayısı, hatalar, gecikme ve kural yazılmadan fark edilen değişiklikler |
| **Olaylar** | Ne oldu: arama, canlı akış, olay ayrıntısı, izler, JSON/CSV dışa aktarma |
| **Hatalar** | Ne hata veriyor, hangisi ilk kez görülüyor |
| **Performans** | Hangi istekler ve SQL sorguları yavaş, hangileri normalden yavaş |
| **Servisler** | Hangi serviste sorun var: ayakta/kapalı panosu, canlı trafik haritası, servis başına hızlar |
| **Kullanıcılar** | Kim etkileniyor, loglarındaki kullanıcı id'sine göre |
| **Uyarılar** | Çok fazla olay ya da sessizlik için webhook kuralları |
| **Ayarlar** | API anahtarları, hesaplar, arşiv, yedek, LDAP, redaksiyon |

Her sayfanın ayrıntısı: [docs/web-ui_TR.md](docs/web-ui_TR.md).

---

## Log gönderme

Uygulamadaki **Log gönder** sayfası bu örnekleri kendi adresin ve anahtarınla doldurulmuş gösterir.

**Uygulamanın içinden.** LogHarbor Seq'in protokolünü konuşur; mevcut bir Seq sink'ine yeni adresi ve
anahtarı vermen yeter. Serilog, `Serilog.Sinks.Seq` ile:

```csharp
Log.Logger = new LoggerConfiguration()
    .WriteTo.Seq("http://localhost:5000", apiKey: Environment.GetEnvironmentVariable("LOGHARBOR_API_KEY"))
    .CreateLogger();

Log.Error(ex, "Order {OrderId} failed for {Customer}", 123, "acme");
```

Id'si ne olursa olsun her `Order {OrderId} failed` tek bir hata sayılır, `OrderId` de filtrelenebilir
bir alan olur. Python ve Node da aynı şekilde çalışır ama yanlış kurulursa ikisi de olayları sessizce
kaybedebilir; denenmiş örnekler [docs/ingestion-app.md](docs/ingestion-app.md) içinde.

**OpenTelemetry**, log ve iz, herhangi bir SDK ya da Collector'dan
([docs/ingestion-otlp.md](docs/ingestion-otlp.md)):

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5000
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS=X-LogHarbor-ApiKey=<anahtarınız>
```

**Düz HTTP**, satır başına bir JSON nesnesi. `@t` olayın kendi zamanıdır; eski bir tarih, sayfaların
açıldığı son bir saatin dışında kalır:

```bash
curl -X POST http://localhost:5000/api/events/raw \
  -H "X-LogHarbor-ApiKey: logharbor_token_buraya" \
  -H "Content-Type: application/vnd.serilog.clef" \
  --data-binary "{\"@t\":\"$(date -u +%Y-%m-%dT%H:%M:%SZ)\",\"@l\":\"Error\",\"@mt\":\"Order {OrderId} failed\",\"OrderId\":123}"
```

**Docker container'ları**, uygulamalara dokunmadan: makine başına bir Vector container'ı,
[docs/ingestion-docker.md](docs/ingestion-docker.md).

**Servis ayakta mı?** Küçük bir prob systemd unit'lerini ve container'ları dakikada bir bildirir:
[docs/service-status.md](docs/service-status.md).

**Hiçbir şey gelmiyor mu?** Çoğu sink reddedilen isteği gizler. LogHarbor reddettiği her isteği,
sebebiyle birlikte Panel'in en üstünde kırmızı bir kutuda gösterir. Kutu yoksa istekler ona hiç
ulaşmamıştır.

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

## Yapılandırma, yedek, yükseltme

Ayarlar ortam değişkenleridir, hepsi
[docs/deployment_TR.md](docs/deployment_TR.md#yapılandırma) içinde. Varsayılan olarak olaylar 90 gün
sonra sıkıştırılır, 365 gün sonra silinir. Sen bir sınır koyana kadar veritabanı boyutunun sınırı yok.

- **Yedek:** Ayarlar sayfasından tek bir zip. Geri yükleme adımları
  [Yedekleme ve geri yükleme](docs/deployment_TR.md#yedekleme-ve-geri-yükleme) bölümünde.
- **Yükseltme:** `git pull && docker compose up -d --build`. Veritabanı açılışta yükseltilir, o yüzden
  önce yedek al: [Sürüm yükseltme](docs/deployment_TR.md#sürüm-yükseltme).

---

## Kaynaktan çalıştırma

.NET 10 SDK ve Node 22.13+ gerekir (Docker imajı Node 26 ile derlenir).

```bash
# terminal 1 — backend :5000 (Swagger arayüzü /swagger, yönetici oturumunun arkasında)
LOGHARBOR_ADMIN_PASSWORD='...' dotnet run --project backend/LogHarbor.Api

# terminal 2 — frontend geliştirme sunucusu :5173, /api ve /hubs'ı backend'e yönlendirir
cd frontend && npm install && npm run dev
```

**http://localhost:5173** adresini aç ve **admin** olarak gir. 5000 portu arayüzün commit'lenmiş
derlemesini sunar; o, klonladığın koddan eski olabilir.

```bash
dotnet test backend
cd frontend && npm test && npm run build && npm run lint
```

---

## Dokümanlar

Dokümanların çoğu İngilizcedir; kurulum, arayüz ve filtre rehberlerinin Türkçesi var.

| Dosya | İçerik |
|---|---|
| [docs/running-in-5-minutes.md](docs/running-in-5-minutes.md) | Sıfırdan ilk log satırına, adım adım |
| [docs/deployment_TR.md](docs/deployment_TR.md) | HTTPS, reverse proxy, bütün ayarlar, yedekleme, geri yükleme, yükseltme |
| [docs/web-ui_TR.md](docs/web-ui_TR.md) | Web arayüzü, sayfa sayfa |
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
| [docs/redaction.md](docs/redaction.md) | LogHarbor'ın saklamayı reddettiği alan değerleri |
| [docs/service-status.md](docs/service-status.md) | systemd/Docker servisleri için ayakta-mı durumu |
| [docs/ldap.md](docs/ldap.md) | Dizin ile giriş: alanlar, iki grup, test düğmesinin okunması |
