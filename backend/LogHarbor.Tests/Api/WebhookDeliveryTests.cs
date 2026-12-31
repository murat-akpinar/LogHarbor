using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogHarbor.Core.Alerting;

namespace LogHarbor.Tests.Api;

/// <summary>What the sender does with the answer of a receiver it does not control.</summary>
public sealed class WebhookDeliveryTests : IAsyncLifetime
{
    private readonly LogHarborApiFactory _factory = new();
    private WebApplication _receiver = null!;
    private int _landed;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _receiver = builder.Build();
        _receiver.MapPost("/moved/{status:int}", (int status, HttpContext context) =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.Location = "/landed";
        });
        _receiver.Map("/landed", () => { Interlocked.Increment(ref _landed); });
        _receiver.MapPost("/endless", async (HttpContext context) =>
        {
            var chunk = new byte[16 * 1024];
            while (!context.RequestAborted.IsCancellationRequested)
            {
                await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
                await Task.Delay(10, context.RequestAborted);
            }
        });
        await _receiver.StartAsync();
    }

    private Task<string?> SendAsync(string path) =>
        _factory.Services.GetRequiredService<IWebhookSender>().SendAsync(_receiver.Urls.Single() + path, "{}");

    /// <summary>
    /// A 302 turns the POST into a GET, so the alert was lost and still counted as delivered. A 307
    /// keeps the body and hands it to an address no admin entered.
    /// </summary>
    [Theory]
    [InlineData(302)]
    [InlineData(307)]
    public async Task ARedirect_IsReported_NotFollowed(int status)
    {
        var error = await SendAsync($"/moved/{status}");

        Assert.Equal($"webhook answered HTTP {status}; redirects are not followed, enter the final address", error);
        Assert.Equal(0, _landed);
    }

    /// <summary>Only the status is used, so a body without an end must not fill memory or fail the delivery.</summary>
    [Fact]
    public async Task ABodyThatNeverEnds_IsNotRead()
    {
        Assert.Null(await SendAsync("/endless"));
    }

    public async Task DisposeAsync()
    {
        _factory.Dispose();
        await _receiver.DisposeAsync();
    }
}
