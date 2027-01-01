using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Api;

/// <summary>Whose attempts the login limit adds up, seen from behind a proxy it was told about.</summary>
public sealed class LoginRateLimitTests
{
    private const string Proxy = "172.18.0.2";

    /// <summary>TestServer has no socket, so the proxy's address is put where Kestrel would: in the
    /// IPv4-mapped form a dual-stack socket reports.</summary>
    private sealed class ConnectedFromProxy : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse($"::ffff:{Proxy}");
                return following(context);
            });
            next(app);
        };
    }

    [Fact]
    public async Task Attempts_AddUpPerIPv6Network_AndPerIPv4Address()
    {
        using var logs = new CapturingLoggerProvider();
        using var factory = new LogHarborApiFactory("correct horse battery staple");
        using var client = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("LogHarbor:KnownProxies:0", Proxy);
            builder.ConfigureServices(services => services
                .AddSingleton<IStartupFilter, ConnectedFromProxy>()
                .AddSingleton<ILoggerProvider>(logs));
        }).CreateClient();

        // spends the whole limit from the given addresses, then tries one more of the same client
        // and one of somebody else
        async Task AssertSharedAsync(Func<int, string> spender, string sameClient, string otherClient)
        {
            for (var attempt = 1; attempt <= LogHarborApiFactory.LoginRateLimitPerMinute; attempt++)
            {
                Assert.Equal((spender(attempt), HttpStatusCode.Unauthorized), await SignInFromAsync(spender(attempt)));
            }
            Assert.Equal((sameClient, HttpStatusCode.TooManyRequests), await SignInFromAsync(sameClient));
            Assert.Equal((otherClient, HttpStatusCode.Unauthorized), await SignInFromAsync(otherClient));
        }

        async Task<(string, HttpStatusCode)> SignInFromAsync(string address)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { username = "admin", password = "wrong" }),
            };
            request.Headers.Add("X-Forwarded-For", address);
            using var response = await client.SendAsync(request);
            return (address, response.StatusCode);
        }

        // one host owns a whole /64 and can take a new address in it for every attempt
        await AssertSharedAsync(n => $"2001:db8:1:2::{n}", "2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:3::1");
        // every IPv4-mapped address lies in the same /64, so they have to count as the IPv4 they are
        await AssertSharedAsync(_ => "::ffff:203.0.113.1", "203.0.113.1", "::ffff:203.0.113.2");
        // fe80::/64 exists on every link: the zone tells two networks apart
        await AssertSharedAsync(n => $"fe80::{n}%2", "fe80::99%2", "fe80::1%3");
        await AssertSharedAsync(_ => "::1", "::1", "127.0.0.1");

        // the limit counts the network, the log still names the address
        Assert.Contains(logs.Messages, message => message.Contains("from 2001:db8:1:2::5:"));
    }
}
