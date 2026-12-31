using System.Text.Json;
using LogHarbor.Core.Events;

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
}
