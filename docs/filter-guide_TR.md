# Filtre Rehberi

*[English](filter-guide.md)*

Olaylar sayfasındaki filtre kutusuna, neyi bulmak istediğine göre ne yazacağın.
Bütün örnekler olduğu gibi kopyalanabilir; `Service`, `StatusCode`, `UserId` ve diğer adlar
yerine kendi uygulamanın gönderdikleri gelir. Bir olayın taşıdığı adları görmek için üstüne tıkla.

Kesin kurallar [query-language.md](query-language.md) dosyasında (İngilizce).

## Buradan başla

`/` tuşuna bas, yaz, Enter'a bas.

| Yazdığın | Gelen |
|---|---|
| `timeout` | mesajında ya da exception'ında "timeout" kelimesi geçen olaylar |
| `StatusCode >= 500` | `StatusCode` değeri 500 ve üstü olan olaylar |

Her Enter bir çip ekler ve olayın hepsine uyması gerekir. Değiştirmek için çipe, kaldırmak için
✕ işaretine tıkla. Yazmak istemezsen **+ Filtre ekle** aynı çipleri tıklayarak kurar.

Zaman aralığı filtreden değil, sağ üstteki aralık seçiciden gelir. Hiçbir şey bulamıyorsan önce
oraya bak.

## Hazır örnekler

### Hatalar

| İstediğim | Filtre |
|---|---|
| Yalnızca hatalar | `@Level = 'Error'` |
| Hatalar ve ölümcül hatalar | `@Level = 'Error' or @Level = 'Fatal'` |
| Exception taşıyan her şey | `@Exception <> null` |
| Tek bir exception türü | `@Exception contains 'TimeoutException'` |
| Bir servisin hataları | `@Level = 'Error' and Service = 'shop-api'` |

Seviyeler `Verbose`, `Debug`, `Information`, `Warning`, `Error` ve `Fatal`; tam böyle yazılır.
Kutunun altındaki seviye çipleri aynı işi tek tıkla yapar.

### Metin

| İstediğim | Filtre |
|---|---|
| Mesajda ya da exception'da bir ifade | `'connection refused'` |
| İki kelime, nerede olursa olsun | `'payment' and 'refused'` |
| Kelimenin bir parçası | `@Message contains 'connect'` |

### İstekler

| İstediğim | Filtre |
|---|---|
| Sunucu hataları | `StatusCode >= 500` |
| İstemci hataları | `StatusCode >= 400 and StatusCode < 500` |
| Yarım saniyeden uzun sürenler | `Elapsed > 500` |
| /api/ ile başlayan yollar | `RequestPath like '/api/%'` |
| Sağlık kontrolleri dışında her şey | `not RequestPath like '/health%' or not Has(RequestPath)` |
| Tek bir istek, bütün servislerde | `@TraceId = '0af7651916cd43dd8448eb211c80319c'` |

`%` herhangi bir metnin yerini tutar. `Elapsed` uygulamanın gönderdiği birimdedir, genellikle
milisaniye.

### Bir kullanıcı, bir sipariş

| İstediğim | Filtre |
|---|---|
| Tek bir kullanıcı | `UserId = 42` |
| İki kullanıcıdan biri | `UserId = 42 or UserId = 43` |
| Sipariş numarası taşıyan olaylar | `Has(OrderId)` |
| Taşımayanlar | `not Has(OrderId)` |
| İçinde kesme işareti olan bir ad | `Name = 'O''Brien'` |

## Birleştirme

`and`, `or`'dan önce okunur; birlikte durması gereken `or`'u paranteze al:

```
(@Level = 'Error' or @Level = 'Fatal') and Service = 'shop-api'
```

Parantezsiz hali "bütün hatalar, bir de shop-api'nin ölümcül hataları" demektir.

Çipler `or` gösteremez, bu yüzden kutu tek satırlık metne döner. **Temizle ve filtreleri kullan**
çipleri geri getirir.

## Hiçbir şey bulmuyorsa ya da fazla getiriyorsa

| Olan | Neden | Yerine yaz |
|---|---|---|
| `StatusCode <> 200`, `StatusCode` taşımayan olayları getirmiyor | olmayan bir değer ne eşittir ne farklı; `not` da aynı davranır | `StatusCode <> 200 or not Has(StatusCode)` |
| `'timeout'`, "timeouts" ve "TimeoutException" geçenleri bulmuyor | tırnak içindeki metin tam kelime olarak aranır | `@Message contains 'timeout'` ya da aynısı `@Exception` ile |
| `UserId = 42` hiçbir şey bulmuyor | uygulama onu metin olarak göndermiş | `UserId = '42'` |
| `StatusCode >= 500`, 200 olanı da getiriyor | uygulama onu metin olarak göndermiş; metin her sayıdan büyük sayılır | sayıları sayı olarak gönder |
| `Service = 'Shop-API'` hiçbir şey bulmuyor | `=` büyük küçük harfe bakar; `like` ve `contains` bakmaz | `Service like 'shop-api'` |
| `service = 'shop-api'` hiçbir şey bulmuyor | property adlarında da büyük küçük harf önemlidir | `Service = 'shop-api'` |
| `Level = 'Error'` hiçbir şey bulmuyor | yerleşik alanlar `@` ile başlar | `@Level = 'Error'` |
| `@Level >= 'Warning'` hataları getirmiyor | seviyeler metin olarak, alfabetik sırayla karşılaştırılır | `@Level = 'Warning' or @Level = 'Error' or @Level = 'Fatal'` |
| `user.id = 5` hiçbir şey bulmuyor | nokta adın parçasıdır, iç içe değerin içine bakmaz | `user contains '"id":5'` (50 olanı da bulur) |

## Reddediliyorsa

Kutu hatayı ve yerini söyler. En sık görülenler:

| Kabul edilmez | Yaz |
|---|---|
| `Service = "shop-api"` | `Service = 'shop-api'` |
| `Service = shop-api` | `Service = 'shop-api'` |
| `Service == 'shop-api'` | `Service = 'shop-api'` |
| `Service != 'shop-api'` | `Service <> 'shop-api'` |
| `UserId = 42 && StatusCode = 500` | `UserId = 42 and StatusCode = 500` |
| `Elapsed > 500ms` | `Elapsed > 500` |

Adında İngilizce harf, rakam, `_` ve `.` dışında bir karakter olan property (`user-id`, `şehir`)
adıyla filtrelenemez; değerini mesajda ara.

## Sakla

Sık kullandığın filtreyi sinyal olarak kaydet (Uyarılar sayfası, **Sinyaller** sekmesi): Olaylar
sayfasında bir düğme olur, uyarı kuralları da onu kullanabilir. Filtre sayfanın adresinde de durur,
yani bağlantıyı bir arkadaşına gönderebilirsin.
