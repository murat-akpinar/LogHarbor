# Web arayüzü, sayfa sayfa

Her sayfa ne gösterir, orada ne yapılır. Arayüzün nasıl kurulduğu
[frontend.md](frontend.md) içinde.

*[English](web-ui.md)*

Her şey giriş kapısının arkasındadır. Üst çubuk iki bölgeden oluşur: dar pencerede kendi
aralarında kayan sayfa sekmeleri, ve sağ kenara sabitlenmiş, hiç kaymayan bir grup —
**Log gönder**, EN/TR dil düğmesi ve çıkış. Tek tema vardır ve koyudur; gerekçesi
[docs/frontend.md](frontend.md) dosyasında.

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

## Panel (`/`)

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

## Olaylar (`/events`)

Akışın kendisi; bütün derin bağlantıların vardığı yer.

- **Filtre kutusu** (`/` tuşu): `timeout` gibi bir kelime ya da `StatusCode >= 500` gibi
  [filtre dilinde](query-language.md) bir ifade yaz, Enter onu diğerlerinin yanına çip olarak ekler.
  Yazarken alan, işleç ve değer önerir, son 10 filtreni hatırlar. **+ Filtre ekle** aynı çipleri
  tıklayarak kurar. Hazır örnekler: [filtre rehberi](filter-guide_TR.md).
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

## Hatalar (`/errors`)

Neyin hata verdiği, iki tabloda; aralık içinde ilk kez görülenlerde `yeni` rozeti vardır:

- **En sık hatalar**, mesaj şablonuna göre gruplanmış; yani `Order {OrderId} failed` kaç farklı
  sipariş numarası basmış olursa olsun tek satırdır. Tıklayınca olayları açılır.
- **İstisnalar**, tipine göre gruplanmış: sayı, eğilim, ilk ve son görülme, ve **Kaynak** — en son
  stack trace'inden ayrıştırılan `dosya:satır` (.NET, PHP, Python ve Node biçimleri). Bir satırı
  açtığında en son oluşumu, aynı trace'in diğer olaylarıyla birlikte gelir; hatayı aramak yerine
  bağlamıyla okursun.

## Performans (`/performance`)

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

## Servisler (`/services`)

Servis başına tek satır; kimlik `service.name` (OTLP) ya da `Service` (CLEF/Seq): olay hızı,
hata %, p95 `Elapsed`, eğilim. "Hangi servisin günü kötü geçiyor" sorusunun en hızlı cevabı.

Tablonun üstünde, sunucunun kendi servisleri için bir **durum panosu** — systemd unit'leri ve Docker
container'ları — bir makineye [`tools/service-probe`](service-status.md) kurduysanız.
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

## Kullanıcılar (`/users`)

Bu sayfa *loglarında görünen* kişilerle ilgilidir, LogHarbor'a giriş yapan hesaplarla değil —
onlar Settings altında yaşar, ve bir dizin kullanıcısının orada hiç kaydı olmaz.

Aynı biçim, kullanıcı başına: olay, hata, son görülme, eğilim. Varsayılan gruplama property'si
`UserId` — başka bir tane yaz (`TenantId`, `AccountId`, …) ve yeniden gruplansın. Derin
bağlantılar sayısal ve metin id'leri doğru işler.

## Uyarılar (`/alerts`)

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

## Ayarlar (`/settings`)

İlk sekme LogHarbor'ın kendisinin sağlıklı olup olmadığını ve olay saklayıp saklayamadığını, bir sorun
varsa nedenini söyler. Altında boş disk alanı, veritabanı boyutu ve olay sayısı, varsa son başarısız
yazma da durur. Sunucu yanıt vermeyi keserse son sayılar soluk renkte ve saatiyle birlikte kalır.

Diğer sekmelerde API anahtarları (oluştur, bir kez kopyala, iptal et), kullanıcılar ve roller ve arşiv
bölümü var; tek tıkla veritabanı yedeği ilk sekmede. Arşiv bölümünde şunlar ayarlanır: olaylar kaç gün sonra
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

Erişim sekmesindeki son kart dizin ile giriş (LDAP / Active Directory): bir ile üç arası sunucu, base DN, kullanıcı adının nasıl
bind'e dönüştüğü, ve yöneticiye/izleyiciye eşlenen iki grup. Hiçbir sır saklanmaz — LogHarbor
giriş yapan kişinin kendisi olarak bind eder — ve bir **Test** düğmesi, tek bir kullanıcı adı
ve parolayı dizine sorup dönen grupları ve kazandırdıkları rolü gösterir, oturum açmadan. Birden fazla
sunucu varsa her biri için ayrı sonuç gösterir.
Bu düğmeye bas: bir seviye derinde kalmış base DN'i ya da sizin domainde başka türlü yazılmış
bir grubu, aksi halde biri giriş yapmaya çalışana kadar göremezsin — ve o an gördüğün şey,
sebebi yazmayan bir 401 olur. Ayrıntılar: [docs/ldap.md](ldap.md).

**Hesabım** sekmesi, izleyiciler dahil giriş yapmış herkese açık. Yerel bir hesap kendi parolasını
burada değiştirir: önce mevcut parola, sonra iki kez yenisi, en az 8 karakter. Bu, hesabın diğer
oturumlarını kapatır, bu oturum açık kalır. Dizin ile giriş yapan bir hesap burada form görmez,
çünkü parolası dizinde tutulur ve orada değiştirilir.

## Log gönder (`/send`)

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
