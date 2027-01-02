using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LogHarbor.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LogHarbor.Tests.Api;

/// <summary>The deny-list end to end: saved in Settings, applied on the way in, and readable
/// afterwards only as the placeholder (docs/redaction.md).</summary>
public sealed class RedactionEndpointsTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly HttpClient _client;

    public RedactionEndpointsTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    private async Task<string> CreateApiKeyAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/apikeys", new { title = "test" });
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        return created.GetProperty("token").GetString()!;
    }

    private async Task IngestAsync(string clefLine)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/events/raw")
        {
            Content = new StringContent(clefLine, Encoding.UTF8, "application/vnd.serilog.clef"),
        };
        request.Headers.Add("X-LogHarbor-ApiKey", await CreateApiKeyAsync());
        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<JsonElement> NewestEventAsync()
    {
        var page = await _client.GetFromJsonAsync<JsonElement>("/api/events?count=1");
        return page.GetProperty("events").EnumerateArray().Single();
    }

    [Fact]
    public async Task Unconfigured_ReadsBackEmpty()
    {
        var settings = await _client.GetFromJsonAsync<JsonElement>("/api/settings/redaction");

        Assert.Empty(settings.GetProperty("properties").EnumerateArray());
        Assert.False(settings.GetProperty("enabled").GetBoolean());
    }

    /// <summary>The shipped state has to be "keep everything": a server that quietly dropped
    /// fields nobody named would lose data invisibly and permanently.</summary>
    [Fact]
    public async Task NothingConfigured_StoresTheEventVerbatim()
    {
        await IngestAsync("""{"@t":"2026-08-07T10:00:00Z","@mt":"Signed in","Password":"hunter2"}""");

        var stored = await NewestEventAsync();
        Assert.Contains("hunter2", stored.GetProperty("properties").GetString());
    }

    [Fact]
    public async Task Configured_RedactsOnTheWayIn()
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { "password", "authorization" } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        await IngestAsync("""
            {"@t":"2026-08-07T10:00:00Z","@mt":"Signed in as {User}","User":"ada","Password":"hunter2",
             "Request":{"Headers":{"Authorization":"Bearer abc"}}}
            """.ReplaceLineEndings(""));

        var properties = (await NewestEventAsync()).GetProperty("properties").GetString()!;
        Assert.DoesNotContain("hunter2", properties);
        Assert.DoesNotContain("Bearer abc", properties);
        // the key survives: "carried no Authorization" and "we refused to keep it" differ
        Assert.Contains("Authorization", properties);
        Assert.Contains("[redacted]", properties);
        // and the property that was not named is untouched
        Assert.Contains("ada", properties);
    }

    /// <summary>A browser lowercases İ to i and U+0307, .NET leaves it alone, and neither equals
    /// the i, I or ı an application writes: the card would list a name that matches nothing.</summary>
    [Theory]
    [InlineData("ŞİFRE")]
    [InlineData("şi\u0307fre")]
    [InlineData("şifre")]
    [InlineData("ŞIFRE")]
    [InlineData("şıfre")]
    public async Task Configured_MatchesEveryFormOfTheLetterI(string denied)
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { denied } });

        await IngestAsync("""
            {"@t":"2026-08-07T10:00:00Z","@mt":"Signed in with {KullanıcıŞifresi}","Şifre":"dummy-1","ŞİFRE":"dummy-2",
             "şifre":"dummy-3","KullanıcıŞifresi":"dummy-4","ŞIFRE":"dummy-5","şi\u0307fre":"dummy-6","Şehir":"İzmir"}
            """.ReplaceLineEndings(""));

        var stored = await NewestEventAsync();
        var values = JsonDocument.Parse(stored.GetProperty("properties").GetString()!).RootElement
            .EnumerateObject().Select(property => property.Value.GetString()!).ToArray();
        Assert.Equal(
            ["[redacted]", "[redacted]", "[redacted]", "[redacted]", "[redacted]", "[redacted]", "İzmir"], values);
        Assert.Equal("Signed in with [redacted]", stored.GetProperty("message").GetString());
    }

    /// <summary>The rendered message is the properties spelled into a sentence, so redacting
    /// the bag alone would leave the secret on the row.</summary>
    [Fact]
    public async Task Configured_TakesTheSecretOutOfTheRenderedMessageToo()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "password" } });

        await IngestAsync(
            """{"@t":"2026-08-07T10:00:00Z","@mt":"Signed in as {User} with {Password}","User":"ada","Password":"hunter2"}""");

        var stored = await NewestEventAsync();
        Assert.Equal("Signed in as ada with [redacted]", stored.GetProperty("message").GetString());
    }

    /// <summary>OTLP is the other way in, and a format that skipped this step would keep exactly
    /// what an operator told this server not to keep.</summary>
    [Fact]
    public async Task Configured_RedactsTheOtlpPathToo()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "token" } });

        var body = """
            {"resourceLogs":[{"scopeLogs":[{"logRecords":[{
              "timeUnixNano":"1785060000000000000",
              "severityNumber":9,
              "body":{"stringValue":"call made"},
              "attributes":[{"key":"AccessToken","value":{"stringValue":"abc123xyz"}},
                            {"key":"UserId","value":{"stringValue":"ada"}}]}]}]}]}
            """;
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/logs")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-LogHarbor-ApiKey", await CreateApiKeyAsync());
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(request)).StatusCode);

        var properties = (await NewestEventAsync()).GetProperty("properties").GetString()!;
        Assert.DoesNotContain("abc123xyz", properties);
        Assert.Contains("[redacted]", properties);
        Assert.Contains("ada", properties);
    }

    private async Task IngestOtlpAsync(object body, HttpClient? client = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/logs") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-LogHarbor-ApiKey", await CreateApiKeyAsync());
        Assert.Equal(HttpStatusCode.OK, (await (client ?? _client).SendAsync(request)).StatusCode);
    }

    private static object Text(string key, string value) => new { key, value = new { stringValue = value } };

    [Fact]
    public async Task Configured_RedactsAnOtlpBodyThatIsAnObject()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "password" } });

        await IngestOtlpAsync(new { resourceLogs = new[] { new { scopeLogs = new[] { new { logRecords = new[] {
            new { body = new { kvlistValue = new { values = new[] { Text("user", "ada"), Text("password", "hunter2") } } } },
        } } } } } });

        Assert.Equal("""{"user":"ada","password":"[redacted]"}""",
            (await NewestEventAsync()).GetProperty("message").GetString());
    }

    /// <summary>Rendering a template again spells a shared resource attribute into every record,
    /// so a small request could otherwise fill the memory. The limit is on the whole request:
    /// each of these messages is within what one event may render to.</summary>
    [Fact]
    public async Task Configured_ASmallRequestDoesNotGrowWithoutLimit()
    {
        const int records = 40;
        using var production = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("LogHarbor:MaxBatchBytes", "1048576");
            builder.UseSetting("LogHarbor:MaxEventBytes", "262144");
        });
        using var client = production.CreateClient();
        await client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "token" } });

        await IngestOtlpAsync(new { resourceLogs = new[] { new {
            resource = new { attributes = new[] { Text("Large", new string('x', 100_000)), Text("Token", "hunter2") } },
            scopeLogs = new[] { new { logRecords = Enumerable.Range(0, records).Select(_ => new {
                body = new { stringValue = "sent hunter2" },
                attributes = new[] { Text("message_template.text",
                    "sent {Token}" + string.Concat(Enumerable.Repeat("{Large}", 7))) },
            }) } },
        } } }, client);

        var page = await client.GetFromJsonAsync<JsonElement>($"/api/events?count={records}");
        var messages = page.GetProperty("events").EnumerateArray()
            .Select(stored => stored.GetProperty("message").GetString()!).ToList();
        Assert.Equal(records, messages.Count);
        Assert.All(messages, message => Assert.StartsWith("sent [redacted]", message));
        // 16 MB of growth for the request, and what was sent; without the limit this is 28 MB
        Assert.InRange(messages.Sum(message => (long)message.Length), 0, 17L * 1024 * 1024);
    }

    private const string TraceId = "0af7651916cd43dd8448eb211c80319c";

    private async Task<string> IngestSpanAndReadBackAsync()
    {
        var body = $$$"""
            {"resourceSpans":[{
              "resource":{"attributes":[{"key":"service.name","value":{"stringValue":"shop"}}]},
              "scopeSpans":[{"spans":[{
                "traceId":"{{{TraceId}}}","spanId":"b7ad6b7169203331","name":"GET /login/abc123xyz",
                "startTimeUnixNano":"1785060000000000000","endTimeUnixNano":"1785060000050000000",
                "status":{"code":2,"message":"token abc123xyz expired"},
                "attributes":[{"key":"AccessToken","value":{"stringValue":"abc123xyz"}},
                              {"key":"UserId","value":{"stringValue":"ada"}}]}]}]}]}
            """;
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/traces")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-LogHarbor-ApiKey", await CreateApiKeyAsync());
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(request)).StatusCode);
        return await _client.GetStringAsync($"/api/traces/{TraceId}");
    }

    /// <summary>A span carries the same headers and parameters a log does, and its name and
    /// status message can spell an attribute out just as a rendered message can.</summary>
    [Fact]
    public async Task Configured_RedactsSpansToo()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "token" } });

        var trace = await IngestSpanAndReadBackAsync();

        Assert.DoesNotContain("abc123xyz", trace);
        Assert.Contains("AccessToken", trace);
        Assert.Contains("GET /login/[redacted]", trace);
        Assert.Contains("token [redacted] expired", trace);
        Assert.Contains("ada", trace);
        Assert.Contains("shop", trace);
    }

    /// <summary>service.name is a property on a log and a column on a span; the list covers both.</summary>
    [Fact]
    public async Task Configured_RedactsTheSpansServiceNameWhenListed()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "service.name" } });

        Assert.DoesNotContain("shop", await IngestSpanAndReadBackAsync());
    }

    [Fact]
    public async Task Configured_MatchesEveryFormOfTheLetterIOnSpansToo()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { "SERVİCE.NAME", "USERİD" } });

        var trace = await IngestSpanAndReadBackAsync();

        Assert.DoesNotContain("shop", trace);
        Assert.DoesNotContain("ada", trace);
    }

    [Fact]
    public async Task NothingConfigured_StoresTheSpanVerbatim()
    {
        Assert.Contains("token abc123xyz expired", await IngestSpanAndReadBackAsync());
    }

    [Fact]
    public async Task Configured_StoresAnEventWithRepeatedNestedKeys()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "password" } });

        await IngestAsync(
            """{"@t":"2026-08-07T10:00:00Z","@mt":"Posted","Form":{"Password":"first1","Password":"second2"}}""");

        var properties = (await NewestEventAsync()).GetProperty("properties").GetString()!;
        Assert.DoesNotContain("first1", properties);
        Assert.DoesNotContain("second2", properties);
    }

    /// <summary>A payload that does not parse never reaches redaction, so what it held must not
    /// come back in the 400 or stay in the rejection an operator reads.</summary>
    [Theory]
    [InlineData("/v1/logs", """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"attributes":[{"key":"pin","value":{"intValue":"hunter2"}}]}]}]}]}""")]
    [InlineData("/v1/traces", """{"resourceSpans":[{"scopeSpans":[{"spans":[{"attributes":[{"key":"pin","value":{"intValue":"hunter2"}}]}]}]}]}""")]
    public async Task AMalformedOtlpPayload_DoesNotEchoItsValues(string path, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-LogHarbor-ApiKey", await CreateApiKeyAsync());
        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("hunter2", await response.Content.ReadAsStringAsync());
        var rejections = await _client.GetStringAsync("/api/stats/ingest-rejections");
        Assert.Contains("OTLP", rejections);
        Assert.DoesNotContain("hunter2", rejections);
    }

    /// <summary>Two entries differing only in case are one rule: the match is case-insensitive,
    /// so a list that shows both is lying about what it does.</summary>
    [Fact]
    public async Task Saving_TrimsLowercasesAndDeduplicates()
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { "  Password ", "PASSWORD", "token", "" } });

        var saved = await put.Content.ReadFromJsonAsync<JsonElement>();
        // typed non-nullable: xunit 2.9 added an Assert.Equal(ReadOnlySpan<T>, T[]) overload that
        // a string?[] cannot satisfy, and the values here are never null anyway
        var properties = saved.GetProperty("properties").EnumerateArray()
            .Select(value => value.GetString() ?? "").ToArray();
        Assert.Equal(["password", "token"], properties);
    }

    /// <summary>The forms of i are one letter to the match, so they are one rule here too.</summary>
    [Fact]
    public async Task Saving_DeduplicatesTheFormsOfTheLetterI()
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { "şifre", "ŞİFRE", "şi\u0307fre", "ŞIFRE", "şıfre", "token" } });

        var saved = await put.Content.ReadFromJsonAsync<JsonElement>();
        var properties = saved.GetProperty("properties").EnumerateArray()
            .Select(value => value.GetString() ?? "").ToArray();
        Assert.Equal(["şifre", "token"], properties);
    }

    /// <summary>Saving both spellings of a letter may not stop what either of them masked: some
    /// letters compose only in lower case, and another mark can follow the fragment.</summary>
    [Theory]
    [InlineData("\u1e96x", "h\u0331x", "H\u0331X")]
    [InlineData("\u01f0x", "j\u030cx", "J\u030CX")]
    [InlineData("\u0390x", "\u03b9\u0308\u0301x", "\u0399\u0308\u0301X")]
    [InlineData("\u015fifre", "s\u0327ifre", "s\u0327ifre")]
    [InlineData("\u015fifre", "s\u0327ifre", "s\u0327ifre\u0301")]
    public async Task Saving_BothSpellingsOfALetter_MasksWhatEitherDid(string composed, string decomposed, string name)
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { composed, decomposed } });
        await IngestAsync($$"""{"@t":"2026-08-07T10:00:00Z","@mt":"Signed in","{{name}}":"dummy-1"}""");

        Assert.DoesNotContain("dummy-1", (await NewestEventAsync()).GetProperty("properties").GetString());
    }

    [Theory]
    [InlineData(60)]
    public async Task Saving_RejectsAListTooLongToRead(int count)
    {
        var names = Enumerable.Range(0, count).Select(index => $"name{index}").ToArray();

        var put = await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = names });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    /// <summary>No sink writes a property name with a control character in it, so one in the
    /// list is a paste accident that would sit there matching nothing.</summary>
    [Fact]
    public async Task Saving_RejectsANameNoSinkCouldWrite()
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { "pass" + (char)1 + "word" } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    /// <summary>Such an entry reads as the plain name and does not match it, so the property would
    /// be stored in clear while the list says it is masked. The answer shows where the character is.</summary>
    [Theory]
    [InlineData("shoe\u200bsize", @"shoe\u200bsize")]  // zero-width space
    [InlineData("\ufeffshoesize", @"\ufeffshoesize")]  // byte order mark, which Trim leaves
    [InlineData("shoe\u00adsize", @"shoe\u00adsize")]  // soft hyphen
    [InlineData("shoe\u202esize", @"shoe\u202esize")]  // direction override
    [InlineData("shoe\u0001size", @"shoe\u0001size")]
    [InlineData("shoe\u2028size", @"shoe\u2028size")]  // line separator
    [InlineData("shoe\u00a0size", @"shoe\u00a0size")]  // no-break space
    [InlineData("shoe\u3164size", @"shoe\u3164size")]  // Hangul filler, a letter to Unicode
    [InlineData("shoe\u2800size", @"shoe\u2800size")]  // blank Braille pattern
    [InlineData("shoe\ufe0fsize", @"shoe\ufe0fsize")]  // variation selector, a mark to Unicode
    [InlineData("shoe\u034fsize", @"shoe\u034fsize")]  // combining grapheme joiner
    [InlineData("shoe\U000e0061size", @"shoe\udb40\udc61size")]  // tag letter
    [InlineData("shoe\U000e0100size", @"shoe\udb40\udd00size")]  // variation selector beyond the BMP
    public async Task Saving_RejectsANameWithACharacterNobodySees(string name, string spelledOut)
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { "token", name } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        var problem = await put.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains($"'{spelledOut}'", problem.GetProperty("errors").GetProperty("properties")[0].GetString());
        var settings = await _client.GetFromJsonAsync<JsonElement>("/api/settings/redaction");
        Assert.Equal(0, settings.GetProperty("properties").GetArrayLength());
    }

    /// <summary>A body without the list is a mistake, and taking it for an empty one would stop all
    /// masking. Only an explicit empty list does that.</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"properties":null}""")]
    [InlineData("""{"properties":[null]}""")]
    [InlineData("""{"properties":["token",null]}""")]
    public async Task Saving_RefusesABodyWithoutAListOfNames(string body)
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "shoesize" } });

        var put = await _client.PutAsync("/api/settings/redaction",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Equal("application/problem+json", put.Content.Headers.ContentType?.MediaType);
        var settings = await _client.GetFromJsonAsync<JsonElement>("/api/settings/redaction");
        Assert.Equal("shoesize", settings.GetProperty("properties")[0].GetString());
    }

    [Fact]
    public async Task Saving_AnEmptyListClearsIt()
    {
        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "shoesize" } });

        var put = await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = Array.Empty<string>() });

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var settings = await _client.GetFromJsonAsync<JsonElement>("/api/settings/redaction");
        Assert.Equal(0, settings.GetProperty("properties").GetArrayLength());
    }

    /// <summary>A name may really hold such a character (a Persian one with U+200C): taking it out
    /// would match nothing, and the part on either side of it does match.</summary>
    [Theory]
    [InlineData("\u0645\u06cc")]
    [InlineData("\u0634\u0648\u062f")]
    public async Task ANameThatReallyHoldsAnUnseenCharacter_IsCoveredByThePartBesideIt(string part)
    {
        const string name = "\u0645\u06cc\u200c\u0634\u0648\u062f";
        var refused = await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { name } });
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("list the part before or after it",
            problem.GetProperty("errors").GetProperty("properties")[0].GetString());

        await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { part } });
        await IngestAsync(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["@t"] = "2026-07-31T10:00:00Z", ["@m"] = "measured", [name] = "forty-two",
        }));
        Assert.DoesNotContain("forty-two", await _client.GetStringAsync("/api/events"));
    }

    [Theory]
    [InlineData("shoe size")]
    [InlineData("пароль")]
    [InlineData("密码")]
    [InlineData("पासवर्ड")]
    [InlineData("รหัสผ่าน")]
    [InlineData("كَلِمة")]
    [InlineData("비밀번호")]
    [InlineData("cafe\u0301")]
    [InlineData("\U00020bb7野")]
    public async Task Saving_AcceptsTheLettersAndMarksOfAnyLanguage(string name)
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { name } });

        var saved = await put.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(name, saved.GetProperty("properties")[0].GetString());
    }

    /// <summary>A list from before the check keeps matching, and is repaired by taking the entry off.</summary>
    [Fact]
    public async Task AStoredNameWithACharacterNobodySees_StillMatchesAndCanBeRemoved()
    {
        const string stored = "shoe\u200bsize";
        await _factory.Services.GetRequiredService<ISettingsStore>()
            .SaveRedactionSettingsAsync(new RedactionSettings { Properties = [stored] });
        await IngestAsync(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["@t"] = "2026-07-31T10:00:00Z", ["@m"] = "measured", [stored] = "forty-two", ["shoesize"] = "forty-three",
        }));
        var events = await _client.GetStringAsync("/api/events");
        Assert.Contains("[redacted]", events);
        Assert.DoesNotContain("forty-two", events);
        Assert.Contains("forty-three", events);

        var added = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { stored, "token" } });
        Assert.Equal(HttpStatusCode.BadRequest, added.StatusCode);
        var removed = await _client.PutAsJsonAsync("/api/settings/redaction", new { properties = new[] { "token" } });
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
    }

    [Fact]
    public async Task Saving_RejectsANameLongerThanAnyProperty()
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { new string('x', 65) } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }

    [Fact]
    public async Task Saving_QuotesATooLongNameReadably()
    {
        var put = await _client.PutAsJsonAsync("/api/settings/redaction",
            new { properties = new[] { "\u202e" + new string('x', 62) + "\U0001f45f and more" } });

        var problem = await put.Content.ReadFromJsonAsync<JsonElement>();
        // the 64th unit is the first half of the shoe
        Assert.Equal($@"'\u202e{new string('x', 62)}…' is longer than 64 characters.",
            problem.GetProperty("errors").GetProperty("properties")[0].GetString());
    }
}
