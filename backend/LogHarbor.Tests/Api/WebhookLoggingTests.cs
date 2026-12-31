using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogHarbor.Core.Alerting;

namespace LogHarbor.Tests.Api;

/// <summary>A Slack or Discord webhook address is a credential: whoever has it can post.</summary>
public sealed class WebhookLoggingTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly CapturingLoggerProvider _logs = new();

    [Fact]
    public async Task SendingAWebhook_KeepsItsAddressOutOfTheServerLog()
    {
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(_logs);
        var sender = _factory.Services.GetRequiredService<IWebhookSender>();

        // nothing listens on port 1; the request is logged before the connection fails
        var error = await sender.SendAsync("http://127.0.0.1:1/services/not-a-real-hook", "{}");

        Assert.StartsWith("webhook call failed", error);
        Assert.DoesNotContain("not-a-real-hook", error);
        Assert.DoesNotContain(_logs.Messages, message => message.Contains("not-a-real-hook"));
    }

    public void Dispose() => _factory.Dispose();
}
