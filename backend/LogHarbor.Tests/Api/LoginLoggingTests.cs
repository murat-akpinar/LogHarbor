using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogHarbor.Api.Auth;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Api;

/// <summary>Password guessing against a local account has to be visible to whoever runs the server.</summary>
public sealed class LoginLoggingTests : IAsyncLifetime
{
    private const string Password = "correct horse battery";

    private readonly LogHarborApiFactory _factory = new();
    private readonly CapturingLoggerProvider _logs = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        _client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.7");
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(_logs);
        await _factory.Services.GetRequiredService<IUserStore>().CreateAsync("ada", Password, UserRole.Admin);
        _factory.Services.GetRequiredService<AuthService>().Invalidate();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private Task<HttpResponseMessage> SignInAsync(string username, string password) =>
        _client.PostAsJsonAsync("/api/auth/login", new { username, password });

    private string RefusalLine() => Assert.Single(_logs.Messages, message => message.Contains("refused for"));

    [Theory]
    [InlineData("ada")]
    [InlineData("nobody")]
    public async Task ARefusedSignIn_IsLogged_WithWhoAndFromWhere_WithoutThePassword(string username)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignInAsync(username, "guess-4711")).StatusCode);

        Assert.Equal($"Sign-in refused for {username} from 203.0.113.7: wrong username or password", RefusalLine());
        Assert.DoesNotContain(_logs.Messages, message => message.Contains("guess-4711"));
    }

    [Fact]
    public async Task AnAcceptedSignIn_IsNotLoggedAsRefused()
    {
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync("ada", Password)).StatusCode);

        Assert.DoesNotContain(_logs.Messages, message => message.Contains("refused for"));
    }

    [Fact]
    public async Task ANewlineInTheUsername_CannotForgeALogLine()
    {
        await SignInAsync("ada\nfail: forged entry", "guess");

        Assert.DoesNotContain('\n', RefusalLine());
    }

    /// <summary>Whoever holds a stolen session can guess the password here too.</summary>
    [Fact]
    public async Task AWrongCurrentPassword_IsLogged_WhenChangingThePassword()
    {
        await SignInAsync("ada", Password);

        await _client.PostAsJsonAsync("/api/auth/password",
            new { currentPassword = "guess-4711", newPassword = "a brand new password" });

        Assert.Equal("Password change refused for ada from 203.0.113.7: wrong current password", RefusalLine());
        Assert.DoesNotContain(_logs.Messages, message => message.Contains("guess-4711"));
    }
}
