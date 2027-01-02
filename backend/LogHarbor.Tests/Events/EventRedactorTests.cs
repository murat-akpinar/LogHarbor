using System.Text.Json;
using LogHarbor.Core.Events;
using LogHarbor.Core.Events.Otlp;

namespace LogHarbor.Tests.Events;

public class EventRedactorTests
{
    private static Event Make(string? properties, string message = "hello", string? template = null) =>
        new(0, "2026-08-07T10:00:00.0000000Z", "Information", message, template, properties, null,
            "2026-08-07T10:00:00.0000000Z");

    private static string Property(Event stored, string path)
    {
        using var document = JsonDocument.Parse(stored.Properties!);
        var element = document.RootElement;
        foreach (var step in path.Split('.'))
        {
            element = int.TryParse(step, out var index) ? element[index] : element.GetProperty(step);
        }
        return element.ToString();
    }

    /// <summary>The shipped state: an empty list is the whole feature switched off, and an
    /// event must come out of it byte for byte the same object.</summary>
    [Fact]
    public void EmptyList_LeavesTheEventAlone()
    {
        var source = Make("""{"Password":"hunter2"}""");

        Assert.Same(source, EventRedactor.Apply(source, []));
    }

    [Fact]
    public void NoMatch_LeavesTheEventAlone()
    {
        var source = Make("""{"OrderId":42}""");

        Assert.Same(source, EventRedactor.Apply(source, ["password"]));
    }

    /// <summary>The value goes, the key stays: "this request carried no Authorization header"
    /// and "it did, and we refused to keep it" are different facts and a missing key tells the
    /// wrong one.</summary>
    [Fact]
    public void ReplacesTheValueAndKeepsTheKey()
    {
        var stored = EventRedactor.Apply(Make("""{"Password":"hunter2","OrderId":42}"""), ["password"]);

        Assert.Equal(EventRedactor.Placeholder, Property(stored, "Password"));
        Assert.Equal("42", Property(stored, "OrderId"));
    }

    /// <summary>Fragments, not names — which is what makes a short list worth keeping. A sink
    /// writes AccessToken, another writes x-csrf-token, and "token" is meant to cover both.</summary>
    [Theory]
    [InlineData("AccessToken")]
    [InlineData("refresh_token")]
    [InlineData("X-Csrf-Token")]
    [InlineData("TOKEN")]
    public void MatchesNameFragmentsCaseInsensitively(string name)
    {
        var stored = EventRedactor.Apply(Make($$"""{"{{name}}":"secret"}"""), ["token"]);

        Assert.Equal(EventRedactor.Placeholder, Property(stored, name));
    }

    /// <summary>What matched before the forms of i became one letter still has to, and a name
    /// without that letter is compared as before.</summary>
    [Theory]
    [InlineData("apikey", "ApiKey", true)]
    [InlineData("apikey", "APIKEY", true)]
    [InlineData("ApiKey", "my_apikey_2", true)]
    [InlineData("id", "UserId", true)]
    [InlineData("id", "ID", true)]
    [InlineData("id", "Hidden", true)]
    [InlineData("id", "Index", false)]
    [InlineData("id", "I_D", false)]
    [InlineData("ğ", "DOĞUM", true)]
    [InlineData("ğ", "dogum", false)]
    [InlineData("\u0307fre", "Şi\u0307fre", true)]
    [InlineData("\u0307", "i\u0307", true)]
    [InlineData("\u0307", "Order", false)]
    public void ComparesOtherNamesAsBefore(string denied, string name, bool matches)
    {
        var stored = EventRedactor.Apply(Make($$"""{"{{name}}":"dummy"}"""), [denied]);

        Assert.Equal(matches ? "[redacted]" : "dummy", JsonDocument.Parse(stored.Properties!)
            .RootElement.GetProperty(name).GetString());
    }

    /// <summary>A letter and its mark can be one character or two, and look the same either way. In
    /// that order with the forms of i: I and U+0307 compose to İ, i and U+0307 to nothing.</summary>
    [Theory]
    [InlineData("\u015fifre", "s\u0327ifre")]
    [InlineData("\u015fifre", "S\u0327\u0130FRE")]
    [InlineData("\u015fifre", "S\u0327I\u0307FRE")]
    [InlineData("\u015fifre", "s\u0327i\u0307fre")]
    [InlineData("\u015fifre", "S\u0327\u0131fre")]
    [InlineData("\u015fifre", "Kullan\u0131c\u0131S\u0327ifresi")]
    [InlineData("s\u0327ifre", "\u015eifre")]
    [InlineData("s\u0327i\u0307fre", "KULLANICI\u015e\u0130FRES\u0130")]
    // the dot gone, the accent is next to the i and composes with it
    [InlineData("\u00edd", "\u0130\u0301d")]
    // two marks, in either order
    [InlineData("\u1ec7", "e\u0302\u0323")]
    // composed in lower case only
    [InlineData("\u1e96x", "H\u0331X")]
    [InlineData("\u01f0x", "J\u030CX")]
    [InlineData("\u0390x", "\u0399\u0308\u0301X")]
    // no character to ICU, which refuses to compose a text that holds it
    [InlineData("\u015fifre", "s\u0327ifre\uFFFE")]
    public void TakesAComposedAndADecomposedLetterAsOne(string denied, string name)
    {
        var stored = EventRedactor.Apply(
            Make($$"""{"{{name}}":"dummy","S\u0327ehir":"ada"}"""), [denied]);

        Assert.Equal(["[redacted]", "ada"], JsonDocument.Parse(stored.Properties!)
            .RootElement.EnumerateObject().Select(property => property.Value.GetString()!));
    }

    /// <summary>Found before letters were composed, and composing takes the fragment apart.</summary>
    [Theory]
    [InlineData("s", "s\u0327ehir")]
    [InlineData("pas", "Pas\u0327")]
    [InlineData("\u0327ifre", "s\u0327ifre")]
    [InlineData("h\u0331", "H\u0331")]
    [InlineData("i", "I\u0307\u0301")]
    public void StillMatchesPartOfADecomposedLetter(string denied, string name)
    {
        var stored = EventRedactor.Apply(Make($$"""{"{{name}}":"dummy"}"""), [denied]);

        Assert.Equal("[redacted]", JsonDocument.Parse(stored.Properties!)
            .RootElement.GetProperty(name).GetString());
    }

    // not as InlineData, which replaces half a pair before the test sees it
    [Fact]
    public void AListedNameThatHoldsHalfASurrogatePair_LeavesTheOthersWorking()
    {
        var stored = EventRedactor.Apply(Make("""{"Token":"dummy"}"""), ["s\u0327\ud800", "token"]);

        Assert.Equal(EventRedactor.Placeholder, Property(stored, "Token"));
    }

    /// <summary>Marks are put in order in the square of their number: this name took seconds.</summary>
    [Theory]
    [InlineData("\u0301\u0327")]
    [InlineData("\U0001D165\U0001D16D\U0001E8D0")]
    public async Task ReadsANameOfNothingButMarksInTime(string marks)
    {
        var name = string.Concat(Enumerable.Repeat(marks, 200_000 / marks.Length)) + "s\u0327ifre";

        var match = Task.Run(() => EventRedactor.Apply(Make($$"""{"{{name}}":"dummy"}"""), ["\u015fifre"]));

        var stored = await match.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains("[redacted]", stored.Properties);
    }

    /// <summary>A property bag is a tree — an Authorization header sits two levels down inside
    /// the request object, which is exactly where a middleware puts it.</summary>
    [Fact]
    public void ReachesIntoNestedObjectsAndArrays()
    {
        var source = Make("""
            {"Request":{"Headers":{"Authorization":"Bearer abc","Accept":"application/json"}},
             "Attempts":[{"Password":"one"},{"Password":"two"}]}
            """);

        var stored = EventRedactor.Apply(source, ["authorization", "password"]);

        Assert.Equal(EventRedactor.Placeholder, Property(stored, "Request.Headers.Authorization"));
        Assert.Equal("application/json", Property(stored, "Request.Headers.Accept"));
        Assert.Equal(EventRedactor.Placeholder, Property(stored, "Attempts.0.Password"));
        Assert.Equal(EventRedactor.Placeholder, Property(stored, "Attempts.1.Password"));
    }

    /// <summary>A whole object under a matching name goes as one, rather than being walked into
    /// and left as a shape with redacted leaves.</summary>
    [Fact]
    public void ReplacesAWholeMatchingSubtree()
    {
        var stored = EventRedactor.Apply(
            Make("""{"Credentials":{"User":"ada","Password":"hunter2"}}"""), ["credentials"]);

        Assert.Equal(EventRedactor.Placeholder, Property(stored, "Credentials"));
    }

    /// <summary>The message is the properties spelled into a sentence. Redacting the bag and
    /// leaving the secret on the row hides it from the property tree and from nowhere else.</summary>
    [Fact]
    public void RendersTheMessageAgainWithoutTheSecret()
    {
        var source = Make("""{"User":"ada","Password":"hunter2"}""",
            message: "Signed in as ada with hunter2", template: "Signed in as {User} with {Password}");

        var stored = EventRedactor.Apply(source, ["password"]);

        Assert.Equal($"Signed in as ada with {EventRedactor.Placeholder}", stored.Message);
    }

    /// <summary>A CLEF event can arrive already rendered, with no template to render again from,
    /// so that message is edited as text instead.</summary>
    [Fact]
    public void ScrubsAPreRenderedMessage()
    {
        var source = Make("""{"Password":"hunter2"}""", message: "Signed in with hunter2");

        var stored = EventRedactor.Apply(source, ["password"]);

        Assert.Equal($"Signed in with {EventRedactor.Placeholder}", stored.Message);
    }

    /// <summary>The template says where the value stands, so length does not matter there: only
    /// a message with no template has to guess.</summary>
    [Theory]
    [InlineData("{\"Pin\":42}", "PIN 42 of 42 tries", "PIN {Pin} of 42 tries", "PIN [redacted] of 42 tries")]
    [InlineData("{\"Card\":{\"Pin\":7}}", "Card {\"Pin\":7}", "Card {@Card}", "Card {\"Pin\":\"[redacted]\"}")]
    public void RendersTheMessageAgainHoweverShortTheSecret(
        string properties, string message, string template, string expected)
    {
        var stored = EventRedactor.Apply(Make(properties, message, template), ["pin"]);

        Assert.Equal(expected, stored.Message);
    }

    /// <summary>An interpolated string sent as a template carries the value in its own text, which
    /// is stored twice: as the template and in every message rendered from it.</summary>
    [Fact]
    public void ScrubsTheTemplatesOwnText()
    {
        var source = Make("""{"User":"ada","Password":"hunter2"}""",
            message: "Login ada hunter2", template: "Login {User} hunter2");

        var stored = EventRedactor.Apply(source, ["password"]);

        Assert.Equal("Login ada [redacted]", stored.Message);
        Assert.Equal("Login {User} [redacted]", stored.MessageTemplate);
    }

    [Fact]
    public void AValueEqualToATokenName_DoesNotBreakTheTemplate()
    {
        var source = Make("""{"User":"ada","Password":"User"}""",
            message: "User ada", template: "User {User}");

        var stored = EventRedactor.Apply(source, ["password"]);

        Assert.Equal("[redacted] {User}", stored.MessageTemplate);
        Assert.Equal("[redacted] ada", stored.Message);
    }

    /// <summary>Braces do not make a token, and a token's format part is text like any other.</summary>
    [Theory]
    [InlineData("Login {hunter2}", "Login {[redacted]}")]
    [InlineData("Body {id:5,password:hunter2}", "Body {id:5,password:[redacted]}")]
    [InlineData("Got {Password:hunter2}", "Got {Password:[redacted]}")]
    public void ScrubsAValueInsideBraces(string template, string expected)
    {
        var source = Make("""{"Password":"hunter2"}""", message: template, template: template);

        var stored = EventRedactor.Apply(source, ["password"]);

        Assert.Equal(expected, stored.MessageTemplate);
        Assert.Equal(expected, stored.Message);
    }

    [Fact]
    public void ASecretThatStartsLikeAPropertyName_IsScrubbedInsideBraces()
    {
        var source = Make("""{"admin":true,"Password":"admin:hunter2"}""",
            message: "Basic {admin:hunter2}", template: "Basic {admin:hunter2}");

        Assert.Equal("Basic {[redacted]}", EventRedactor.Apply(source, ["password"]).MessageTemplate);
    }

    /// <summary>Rendering stops at a size limit, so a short value after it is in the sender's
    /// message and in no message rendered here.</summary>
    [Fact]
    public void AShortSecretPastTheRenderLimit_IsStillFound()
    {
        var large = new string('x', 1_000);
        var source = Make($$"""{"A":"{{large}}","Pin":42}""",
            message: string.Concat(Enumerable.Repeat(large, 20)) + "42",
            template: string.Concat(Enumerable.Repeat("{A}", 20)) + "{Pin}");

        Assert.DoesNotContain("42", EventRedactor.Apply(source, ["pin"]).Message);
    }

    /// <summary>The sender picks both the braces and the property names, so the work must not be
    /// one times the other.</summary>
    [Fact]
    public void ManyBracesAndManyProperties_AreScrubbedQuickly()
    {
        var names = Enumerable.Range(0, 14_000).Select(index => $"\"{index * 7919 % 14_000:x4}\":1");
        var braces = new string('{', 120_000);
        var source = Make($$"""{"Password":"hunter2",{{string.Join(',', names)}}}""", message: braces, template: braces);

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        EventRedactor.Apply(source, ["password"]);

        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"took {elapsed.Elapsed}");
    }

    /// <summary>A property nobody listed can hold a copy; rendering the message again must not
    /// bring it back, nor damage the placeholder already there.</summary>
    [Fact]
    public void ACopyInAnotherProperty_StaysOutOfTheMessage()
    {
        var source = Make("""{"Path":"/x?token=red","Token":"red"}""",
            message: "POST /x?token=red with red", template: "POST {Path} with {Token}");

        var stored = EventRedactor.Apply(source, ["token"]);

        Assert.Equal("POST /x?token=[redacted] with [redacted]", stored.Message);
    }

    /// <summary>OTLP senders may put the bare template in the body: it holds no value to remove.</summary>
    [Fact]
    public void LeavesAnUnrenderedTemplateAsTheMessage()
    {
        var source = Make("""{"User":"ada","Pin":42}""", message: "{User} PIN {Pin}", template: "{User} PIN {Pin}");

        Assert.Equal("{User} PIN {Pin}", EventRedactor.Apply(source, ["pin"]).Message);
    }

    /// <summary>Repeated keys are legal JSON, and a parser keeping one of them must not decide
    /// which secret is kept.</summary>
    [Fact]
    public void RepeatedKeysInANestedObject_AreAllRedacted()
    {
        var source = Make("""{"Form":{"Password":"first1","Password":"second2","Id":1,"Id":2}}""",
            message: "Posted first1 then second2");

        var stored = EventRedactor.Apply(source, ["password"]);

        Assert.Equal("""{"Form":{"Password":"[redacted]","Password":"[redacted]","Id":1,"Id":2}}""", stored.Properties);
        Assert.Equal("Posted [redacted] then [redacted]", stored.Message);
    }

    /// <summary>A message that never mentioned the value is not touched — including the case
    /// where re-rendering the template would have changed how the sender formatted it.</summary>
    [Fact]
    public void LeavesAMessageThatDoesNotLeakAlone()
    {
        var source = Make("""{"Password":"hunter2"}""",
            message: "Sign-in attempt from 10.0.0.4", template: "Sign-in attempt from {Ip}");

        var stored = EventRedactor.Apply(source, ["password"]);

        Assert.Equal("Sign-in attempt from 10.0.0.4", stored.Message);
    }

    /// <summary>Two characters cannot be told from ordinary text by substring search: blanking
    /// every "42" in a sentence damages the line to hide something the property already shows
    /// as redacted. Templated events do not go through this path and are exact either way.</summary>
    [Fact]
    public void DoesNotScrubAVeryShortValueOutOfAPreRenderedMessage()
    {
        var source = Make("""{"Pin":42}""", message: "Order 42 paid, 42 items");

        var stored = EventRedactor.Apply(source, ["pin"]);

        Assert.Equal(EventRedactor.Placeholder, Property(stored, "Pin"));
        Assert.Equal("Order 42 paid, 42 items", stored.Message);
    }

    /// <summary>Numbers and objects reach a rendered message as text too, so both have to be
    /// recognised there — a redacted card number is the ordinary case.</summary>
    [Fact]
    public void ScrubsANumericValueOutOfAPreRenderedMessage()
    {
        var source = Make("""{"CardNumber":4111111111111111}""",
            message: "Charged card 4111111111111111");

        var stored = EventRedactor.Apply(source, ["cardnumber"]);

        Assert.Equal($"Charged card {EventRedactor.Placeholder}", stored.Message);
    }

    /// <summary>Applying it twice must not stack placeholders or count a redaction that already
    /// happened as a fresh one — hydration re-reads stored rows.</summary>
    [Fact]
    public void IsIdempotent()
    {
        var once = EventRedactor.Apply(Make("""{"Password":"hunter2"}"""), ["password"]);
        var twice = EventRedactor.Apply(once, ["password"]);

        Assert.Equal(EventRedactor.Placeholder, Property(twice, "Password"));
        Assert.Same(once, twice);
    }

    [Fact]
    public void LeavesAnEventWithNoPropertiesAlone()
    {
        var source = Make(null);

        Assert.Same(source, EventRedactor.Apply(source, ["password"]));
    }

    private static LogHarbor.Core.Storage.Span RedactSpan(
        string name, string attributes, string denied, string? service = null, string? status = null) =>
        EventRedactor.Apply(
            new LogHarbor.Core.Storage.Span(0, "0af7651916cd43dd8448eb211c80319c", "b7ad6b7169203331", null,
                name, "server", service, "2026-08-07T10:00:00.0000000Z", 1, "error", status, attributes,
                "2026-08-07T10:00:00.0000000Z"),
            [denied]);

    /// <summary>"red" and "ted" both occur inside the placeholder. Replacing one value after the
    /// other rewrote the placeholders already written, and enough such values grew a short name
    /// until the process ran out of memory.</summary>
    [Fact]
    public void Scrubbing_NeverRewritesItsOwnPlaceholder()
    {
        var span = RedactSpan("red", """{"token1":"red","token2":"ted","token3":"red"}""", "token");

        Assert.Equal("[redacted]", span.Name);
    }

    [Fact]
    public void Scrubbing_LeavesNoTailWhenOneValueStartsAnother()
    {
        var span = RedactSpan("GET /x/abc123xyz789",
            """{"token":"abc123","refresh_token":"abc123xyz789"}""", "token");

        Assert.Equal("GET /x/[redacted]", span.Name);
    }

    /// <summary>OpenTelemetry captures headers as string arrays, so the value in the text is an
    /// element of what was redacted rather than the whole of it.</summary>
    [Fact]
    public void Scrubbing_ReachesValuesInsideARedactedArrayOrObject()
    {
        var span = RedactSpan("call",
            """{"http.request.header.authorization":["Bearer abc123"],"authorization":{"Pass":"hunter2"}}""",
            "authorization", status: "rejected Bearer abc123 and hunter2");

        Assert.Equal("rejected [redacted] and [redacted]", span.StatusMessage);
    }

    [Fact]
    public void ARedactedServiceName_LeavesTheSpansTextToo()
    {
        var span = RedactSpan("shop checkout", "{}", "service.name", service: "shop", status: "shop unavailable");

        Assert.Equal("[redacted]", span.Service);
        Assert.Equal("[redacted] checkout", span.Name);
        Assert.Equal("[redacted] unavailable", span.StatusMessage);
    }

    [Fact]
    public void ARedactedServiceNamespace_LeavesTheProjectAndTheSpansText()
    {
        var span = EventRedactor.Apply(
            new LogHarbor.Core.Storage.Span(0, "aaaa", "s1", null, "acme checkout", "server", "web", "2026-07-18T10:00:00.0000000Z", 1,
                "ok", null, null, "2026-07-18T10:00:00.0000000Z", "acme"),
            ["service.namespace"]);

        Assert.Equal(("[redacted]", "[redacted] checkout", "web"), (span.Project, span.Name, span.Service));
    }

    /// <summary>Repeated keys are legal JSON on the wire; one inside a redacted value must not
    /// cost the batch.</summary>
    [Fact]
    public void ARedactedObjectWithRepeatedKeys_IsStillRedacted()
    {
        var span = RedactSpan("call", """{"token":{"a":"first1","a":"second2"}}""", "token");

        Assert.Equal("""{"token":"[redacted]"}""", span.Attributes);
    }

    /// <summary>An OTLP body that is an object is stored as its JSON text, which has names to
    /// match like any property bag.</summary>
    [Theory]
    [InlineData("""{"user":"ada","password":"hunter2"}""", """{"user":"ada","password":"[redacted]"}""")]
    [InlineData("""[{"form":{"Pin":42}},7]""", """[{"form":{"Pin":"[redacted]"}},7]""")]
    public void AMessageThatIsJson_IsRedactedByName(string message, string expected)
    {
        var denied = new[] { "password", "pin" };

        Assert.Equal(expected, EventRedactor.Apply(Make(null, message), denied).Message);
        Assert.Equal(expected, EventRedactor.Apply(Make("""{"Host":"web"}""", message), denied).Message);
    }

    [Fact]
    public void AValueFoundInAJsonMessage_LeavesTheTemplateToo()
    {
        var stored = EventRedactor.Apply(
            Make(null, """{"password":"hunter2"}""", """{"password":"hunter2"}"""), ["password"]);

        Assert.Equal("""{"password":"[redacted]"}""", stored.Message);
        Assert.DoesNotContain("hunter2", stored.MessageTemplate);
    }

    /// <summary>Text that only looks like JSON is text: it must not cost the batch.</summary>
    [Theory]
    [InlineData("[12:00] started")]
    [InlineData("""{"a":"\ud800"}""")]
    public void AMessageThatOnlyLooksLikeJson_IsLeftAlone(string message)
    {
        Assert.Equal(message, EventRedactor.Apply(Make(null, message), ["password"]).Message);
    }

    private static readonly DateTimeOffset ServerTime = new(2026, 8, 7, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Only the last of a repeated property is stored, but the sender's message can
    /// spell out any of them.</summary>
    [Theory]
    [InlineData("""{"@t":"2026-08-07T10:00:00Z","@m":"first1 second2","Password":"first1","Password":"second2"}""")]
    [InlineData("""{"@t":"2026-08-07T10:00:00Z","@m":"first1 second2","Password":"first1","Password":"second2","Password":null}""")]
    public void AnEarlierValueOfARepeatedClefProperty_LeavesTheMessage(string line)
    {
        Assert.True(ClefParser.TryParse(line, ServerTime, out var parsed, out _));

        var stored = EventRedactor.Apply(parsed!, ["password"]);

        Assert.Equal("[redacted] [redacted]", stored.Message);
        Assert.Equal("""{"Password":"[redacted]"}""", stored.Properties);
    }

    [Fact]
    public void AnEarlierValueOfARepeatedSeqProperty_LeavesTheMessage()
    {
        using var document = JsonDocument.Parse("""
            {"Timestamp":"2026-08-07T10:00:00Z","Message":"first1 second2",
             "Properties":{"Password":"first1","Password":"second2"}}
            """);
        Assert.True(SeqRawEventsParser.TryParseEvent(document.RootElement, ServerTime, out var parsed, out _));

        Assert.Equal("[redacted] [redacted]", EventRedactor.Apply(parsed!, ["password"]).Message);
    }

    /// <summary>A record's attribute replaces the resource's one of the same name, which is a
    /// repeat an ordinary OTLP sender produces.</summary>
    [Fact]
    public void AResourceValueARecordReplaced_LeavesTheMessage()
    {
        Assert.True(OtlpJson.TryParse("""
            {"resourceLogs":[{"resource":{"attributes":[{"key":"token","value":{"stringValue":"first1"}}]},
              "scopeLogs":[{"logRecords":[{"body":{"stringValue":"first1 second2"},
                "attributes":[{"key":"token","value":{"stringValue":"second2"}}]}]}]}]}
            """, out var request, out _));
        var parsed = OtlpLogParser.Parse(request!, ServerTime, 262_144).Events.Single();

        Assert.Equal("[redacted] [redacted]", EventRedactor.Apply(parsed, ["token"]).Message);
    }

    [Fact]
    public void AnEarlierValueOfARepeatedSpanAttribute_LeavesTheName()
    {
        Assert.True(OtlpJson.TryParseTraces("""
            {"resourceSpans":[{"scopeSpans":[{"spans":[{
              "traceId":"0af7651916cd43dd8448eb211c80319c","spanId":"b7ad6b7169203331","name":"GET /first1/second2",
              "attributes":[{"key":"token","value":{"stringValue":"first1"}},
                            {"key":"token","value":{"stringValue":"second2"}}]}]}]}]}
            """, out var request, out _));
        var parsed = OtlpTraceParser.Parse(request!, ServerTime, 262_144).Spans.Single();

        Assert.Equal("GET /[redacted]/[redacted]", EventRedactor.Apply(parsed, ["token"]).Name);
    }

    private static void AssertQuick(Event source, string secret)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var stored = EventRedactor.Apply(source, ["token"]);

        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"took {elapsed.Elapsed}");
        Assert.DoesNotContain(secret, stored.Message);
    }

    /// <summary>The sender picks how many secrets there are and how long the text is, so the
    /// work must not be one times the other.</summary>
    [Fact]
    public void ManyDifferentSecrets_AreScrubbedQuickly()
    {
        const string letters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var text = new string(new Random(1).GetItems(letters.AsSpan(), 130_000));
        var secrets = Enumerable.Range(0, 20_000)
            .Select(index => $"\"{(char)(0x4e00 + index % 9_000)}{(char)(0x4e00 + index / 100)}z\"");
        AssertQuick(Make($$"""{"token":["hunter2",{{string.Join(',', secrets)}}]}""",
            message: text + " hunter2"), "hunter2");
    }

    /// <summary>A match that fails only at its last character costs the length of the secret at
    /// every position of the text. What cannot be searched in time is not kept.</summary>
    [Fact]
    public void LongSecretsThatAlmostMatchEverywhere_AreScrubbedQuickly()
    {
        var run = new string('a', 100_000);
        AssertQuick(Make($$"""{"token":["{{run}}b","{{run}}c","hunter2"]}""",
            message: run + run + " hunter2"), "hunter2");
    }

    /// <summary>The sender picks both the tokens and the properties they are looked up in.</summary>
    [Fact]
    public void ManyTokensAndManyProperties_AreRenderedQuickly()
    {
        var names = Enumerable.Range(0, 25_000).Select(index => $"\"p{index:x4}\":1");
        var tokens = string.Concat(Enumerable.Repeat("{p0000}", 25_000));
        AssertQuick(Make($$"""{"token":"hunter2",{{string.Join(',', names)}}}""",
            message: "hunter2", template: tokens + "{token}"), "hunter2");
    }

    [Fact]
    public void AJsonMessageWithATemplate_StaysTheMessage()
    {
        var stored = EventRedactor.Apply(
            Make("""{"User":"ada"}""", """{"password":"hunter2","step":2}""", "Login {User}"), ["password"]);

        Assert.Equal("""{"password":"[redacted]","step":2}""", stored.Message);
        Assert.Equal("Login {User}", stored.MessageTemplate);
    }

    /// <summary>As deep as the parser accepts: a value that cannot be read must not be kept.</summary>
    [Fact]
    public void AnEarlierValueNestedAsDeepAsAllowed_LeavesTheMessage()
    {
        var deep = string.Concat(Enumerable.Repeat("[", 62)) + "{\"Password\":\"first1\"}"
            + string.Concat(Enumerable.Repeat("]", 62));
        Assert.True(ClefParser.TryParse(
            $$"""{"@t":"2026-08-07T10:00:00Z","@m":"got first1","A":{{deep}},"A":1}""", ServerTime, out var parsed, out var error), error);

        Assert.Equal("got [redacted]", EventRedactor.Apply(parsed!, ["password"]).Message);
    }

    /// <summary>The archive writes whole events, so a value kept only for redaction must not be
    /// part of one that is written.</summary>
    [Fact]
    public void AReplacedValue_IsNeverSerialized()
    {
        Assert.True(ClefParser.TryParse(
            """{"@t":"2026-08-07T10:00:00Z","@m":"hi","A":"first1","A":"second2"}""", ServerTime, out var parsed, out _));

        Assert.DoesNotContain("first1", JsonSerializer.Serialize(parsed));
    }

    /// <summary>One request, one budget: once it is spent, a text a secret could be in is
    /// replaced whole, and the events that hold none are stored as they came.</summary>
    [Fact]
    public void ASpentBudget_HidesTheTextAndLeavesOtherEventsAlone()
    {
        var budget = new RedactionBudget();
        var run = new string('a', 100_000);
        EventRedactor.Apply(Make($$"""{"token":"{{run}}b"}""", message: run + run), ["token"], budget);

        var secret = EventRedactor.Apply(Make("""{"token":"hunter2","Id":7}""", "sent hunter2"), ["token"], budget);
        var plain = EventRedactor.Apply(Make("""{"Id":7}""", "order 7"), ["token"], budget);

        Assert.Equal("[redacted]", secret.Message);
        Assert.Equal("7", Property(secret, "Id"));
        Assert.Equal("order 7", plain.Message);
    }

    /// <summary>An application that logs serialized JSON as its template has the value in the
    /// template only, and escaped: "+" and "&amp;" are written as \u002B and \u0026.</summary>
    [Theory]
    [InlineData("""{"token":"ab\u002Bcd=="}""", """{"token":"ab\u002Bcd=="}""", null)]
    [InlineData("hello", """{"token":"hunter2"}""", null)]
    [InlineData("""{"token":"ab\u002Bcd==","pin":42}""", """{"token":"ab\u002Bcd==","pin":{Pin}}""", """{"Pin":42}""")]
    public void AJsonTemplate_IsRedactedByName(string message, string template, string? properties)
    {
        var stored = EventRedactor.Apply(Make(properties, message, template), ["token", "pin"]);

        foreach (var text in new[] { stored.Message, stored.MessageTemplate! })
        {
            Assert.DoesNotContain("u002Bcd", text);
            Assert.DoesNotContain("hunter2", text);
            Assert.DoesNotContain("42", text);
        }
    }

    /// <summary>JSON.stringify writes half a surrogate pair for a string cut inside an emoji.
    /// The rest of the message still has names to match.</summary>
    [Theory]
    [InlineData("""{"note":"hi \ud83d","password":"hunter2"}""", """{"note":"hi \ud83d","password":"[redacted]"}""")]
    [InlineData("""{"\ud83d":1,"password":"hunter2"}""", "[redacted]")]
    public void AJsonMessageWithUnreadableText_KeepsNoSecret(string message, string expected)
    {
        Assert.Equal(expected, EventRedactor.Apply(Make(null, message), ["password"]).Message);
    }

    /// <summary>Past the copy limit a record is stored without its resource's attributes, and
    /// its message can still spell one out.</summary>
    [Fact]
    public void AResourceValueLeftOutOfARecord_LeavesTheMessage()
    {
        var records = string.Join(',', Enumerable.Repeat("""{"body":{"stringValue":"sent hunter2"}}""", 400));
        Assert.True(OtlpJson.TryParse("""
            {"resourceLogs":[{"resource":{"attributes":[{"key":"token","value":{"stringValue":"hunter2"}},
              {"key":"large","value":{"stringValue":"LARGE"}}]},
              "scopeLogs":[{"logRecords":[RECORDS]}]}]}
            """.Replace("LARGE", new string('x', 200_000)).Replace("RECORDS", records), out var request, out _));
        var parsed = OtlpLogParser.Parse(request!, ServerTime, 262_144);
        Assert.Contains("only resource attribute", parsed.ErrorMessage);
        var budget = new RedactionBudget();

        Assert.All(parsed.Events, item =>
            Assert.Equal("sent [redacted]", EventRedactor.Apply(item, ["token"], budget).Message));
    }

    /// <summary>A name-matched value in a JSON message grows it like any other replacement, so
    /// it counts against the same limit.</summary>
    [Fact]
    public void JsonMessages_ShareTheGrowthLimit()
    {
        var message = "[" + string.Join(',', Enumerable.Repeat("""{"pin":0}""", 200_000)) + "]";
        var budget = new RedactionBudget();

        var grown = Enumerable.Range(0, 12)
            .Sum(_ => (long)EventRedactor.Apply(Make(null, message), ["pin"], budget).Message.Length - message.Length);

        Assert.InRange(grown, long.MinValue, 16L * 1024 * 1024);
    }

    /// <summary>A resource full of secrets is copied into every record, and each copy has to be
    /// made searchable before any text is searched.</summary>
    [Fact]
    public void ManySecretsInManyEvents_SpendTheBudget()
    {
        var secrets = string.Join(',', Enumerable.Range(0, 35_000)
            .Select(index => $"\"{(char)('a' + index % 26)}{(char)('a' + index / 26 % 26)}{(char)(0x4e00 + index / 676)}\""));
        var source = Make($$"""{"token":[{{secrets}}]}""", "sent");
        var budget = new RedactionBudget();

        var stored = Enumerable.Range(0, 250)
            .Select(_ => EventRedactor.Apply(source, ["token"], budget)).ToList();

        // counted, not timed: indexing all 250 took 10 s, and the first 12 are a few hundred ms
        Assert.InRange(stored.Count(item => item.Message == "sent"), 1, 12);
        Assert.All(stored, item => Assert.Equal("""{"token":"[redacted]"}""", item.Properties));
    }

    [Fact]
    public void ASpentBudget_LeavesASpanWithoutSecretsAlone()
    {
        var budget = new RedactionBudget();
        var run = new string('a', 100_000);
        LogHarbor.Core.Storage.Span Named(string name, string? attributes) =>
            new(0, "aaaa", "s1", null, name, "server", "web", "2026-07-18T10:00:00.0000000Z", 1,
                "ok", "fine", attributes, "2026-07-18T10:00:00.0000000Z");

        var secret = EventRedactor.Apply(Named(run + run, $$"""{"token":"{{run}}b"}"""), ["token"], budget);
        var plain = EventRedactor.Apply(Named("GET /health", null), ["token"], budget);

        Assert.Equal("[redacted]", secret.Name);
        Assert.Equal(("GET /health", "fine"), (plain.Name, plain.StatusMessage));
    }

    /// <summary>A template with a bare token is JSON only once it is filled, and "[redacted]" is
    /// not a JSON value: rendering it again must not undo what was redacted by name.</summary>
    [Fact]
    public void RenderingAgain_DoesNotBringBackWhatWasRedactedByName()
    {
        var stored = EventRedactor.Apply(
            Make("""{"Cvv":123}""", """{"pin":7,"cvv":123}""", """{"pin":7,"cvv":{Cvv}}"""), ["pin", "cvv"]);

        Assert.DoesNotContain("7", stored.Message);
        Assert.DoesNotContain("123", stored.Message);
    }

    [Fact]
    public void AMessageThatCannotBeRead_TakesItsTemplateWithIt()
    {
        var stored = EventRedactor.Apply(Make("""{"Step":5}""",
            """{"\ud83d":1,"password":"hunter2","step":5}""",
            """{"\ud83d":1,"password":"hunter2","step":{Step}}"""), ["password"]);

        Assert.DoesNotContain("hunter2", stored.Message);
        Assert.DoesNotContain("hunter2", stored.MessageTemplate);
    }

    /// <summary>The template says where the value stands, also when the record was stored
    /// without the property.</summary>
    [Fact]
    public void AShortValueLeftOutOfARecord_LeavesATemplatedMessage()
    {
        var source = Make("""{"Host":"web"}""", "PIN 42 on web", "PIN {pin} on {Host}")
            with { Withheld = """[{"pin":"42","Host":"web"},null]""" };

        Assert.Equal("PIN {pin} on web", EventRedactor.Apply(source, ["pin"]).Message);
    }
}
