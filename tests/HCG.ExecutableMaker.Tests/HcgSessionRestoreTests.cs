using System.Net;
using System.Text.Json;
using HCG.ExecutableMaker.Account;
using Xunit;

namespace HCG.ExecutableMaker.Tests;

/// <summary>
/// Regression: the Account page stayed on "Restoring your HCG session" while Plan and access (which reads the session's
/// token) said "Signed in". A second restore started while the startup restore was still refreshing (Retry connection,
/// Import or reloading the same configuration) set Restoring, waited for the refresh gate, found the session "refreshed
/// meanwhile" and returned without a terminal state. Restore must always end SignedIn, SignedOut, Expired or
/// Unavailable, within a bound, and never leave a valid session hidden behind Restoring.
/// </summary>
public class HcgSessionRestoreTests
{
    private static (HcgAccountService Account, MockIdentityServer Server, SessionOnlyCredentialStore Store) Account(TimeSpan? restoreTimeout = null)
    {
        var server = new MockIdentityServer();
        var store = new SessionOnlyCredentialStore();
        var config = MockIdentityServer.Config;
        var account = new HcgAccountService(config, new HcgAuthClient(new HttpClient(server), config, TimeProvider.System), store, TimeProvider.System);
        if (restoreTimeout is { } t) account.RestoreTimeout = t;
        return (account, server, store);
    }

    private static Task Stored(SessionOnlyCredentialStore store, MockIdentityServer server) =>
        store.WriteAsync("session", JsonSerializer.Serialize(new { Version = 1, ClientId = MockIdentityServer.ClientId, RefreshToken = "rt-stored", Subject = server.Subject, Email = "founder@example.test" }));

    /// <summary>A credential store whose reads after the first wait until released (a keychain read that takes a moment).</summary>
    private sealed class SlowSecondReadStore : ISecureCredentialStore
    {
        private readonly SessionOnlyCredentialStore _inner = new();
        private int _reads;
        public ManualResetEventSlim SecondReadStarted { get; } = new(false);
        public ManualResetEventSlim ReleaseSecondRead { get; } = new(false);
        public string Description => "test store";
        public bool IsPersistent => true;
        public Task<string?> ReadAsync(string account, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _reads) > 1)
            {
                SecondReadStarted.Set();
                ReleaseSecondRead.Wait(TimeSpan.FromSeconds(20), ct);
            }
            return _inner.ReadAsync(account, ct);
        }
        public Task WriteAsync(string account, string secret, CancellationToken ct = default) => _inner.WriteAsync(account, secret, ct);
        public Task DeleteAsync(string account, CancellationToken ct = default) => _inner.DeleteAsync(account, ct);
    }

    [Fact]
    public async Task A_second_restore_that_overlaps_the_first_ends_signed_in_not_restoring()
    {
        // The reported state: "Restoring your HCG session" on the Account page while Plan and access (using the session's
        // token) says "Signed in". Order: startup restore is refreshing → Retry connection reloads the same configuration
        // (no session yet, so it restores again) → the startup restore finishes SignedIn → the second restore, whose
        // keychain read took a moment, sets Restoring, finds the session "refreshed meanwhile" and used to return there.
        var server = new MockIdentityServer();
        var store = new SlowSecondReadStore();
        var config = MockIdentityServer.Config;
        var account = new HcgAccountService(config, new HcgAuthClient(new HttpClient(server), config, TimeProvider.System), store, TimeProvider.System);
        await store.WriteAsync("session", JsonSerializer.Serialize(new { Version = 1, ClientId = MockIdentityServer.ClientId, RefreshToken = "rt-stored", Subject = server.Subject, Email = "founder@example.test" }));
        var release = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        server.Override = r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("/oauth/token")) return null;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(20));
            return null;
        };
        var startup = Task.Run(() => account.InitializeAsync());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        // Retry connection → ReloadConfigurationAsync → ApplyConfigurationAsync(same client): restores again.
        var second = Task.Run(() => account.ApplyConfigurationAsync(config));
        store.SecondReadStarted.Wait(TimeSpan.FromSeconds(5)); // the second restore is reading the keychain…
        release.Set();                                           // …while the startup restore completes
        await startup.WaitAsync(TimeSpan.FromSeconds(20));
        store.ReleaseSecondRead.Set();
        await second.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(HcgAccountStatus.SignedIn, account.Status);
        Assert.True(account.IsSignedIn);
        Assert.NotNull(await account.GetAccessTokenAsync());
        Assert.Equal(1, server.RefreshCount); // one refresh for every caller: the stored refresh token is used once
    }

    [Fact]
    public async Task Concurrent_restores_share_one_refresh()
    {
        var (account, server, store) = Account();
        await Stored(store, server);
        var release = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        server.Override = r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("/oauth/token")) return null;
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(20));
            return null;
        };
        var startup = Task.Run(() => account.InitializeAsync());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var again = Enumerable.Range(0, 3).Select(_ => Task.Run(() => account.InitializeAsync())).ToList();
        var apply = Task.Run(() => account.ApplyConfigurationAsync(account.Configuration));
        await Task.Delay(200);
        release.Set();
        await Task.WhenAll([startup, apply, .. again]).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HcgAccountStatus.SignedIn, account.Status);
        Assert.Equal(1, server.RefreshCount);
    }

    [Fact]
    public async Task An_unexpected_failure_during_restore_ends_unavailable_with_retry_not_restoring()
    {
        var (account, server, store) = Account();
        await Stored(store, server);
        server.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/oauth/token") ? throw new InvalidOperationException("handler broke") : null;
        await account.InitializeAsync();
        Assert.Equal(HcgAccountStatus.Unavailable, account.Status);
        Assert.NotNull(account.Identity);                  // the Account page offers Retry (identity kept, session stored)
        Assert.NotNull(await store.ReadAsync("session"));
        server.Override = null;
        await account.RetryAsync();
        Assert.Equal(HcgAccountStatus.SignedIn, account.Status);
    }

    [Fact]
    public async Task A_restore_that_never_answers_ends_unavailable_within_its_bound()
    {
        var (account, server, store) = Account(TimeSpan.FromMilliseconds(500));
        await Stored(store, server);
        using var never = new ManualResetEventSlim(false);
        server.Override = r => { if (r.RequestUri!.AbsolutePath.EndsWith("/oauth/token")) never.Wait(TimeSpan.FromSeconds(20)); return null; };
        var started = DateTime.UtcNow;
        await account.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.Equal(HcgAccountStatus.Unavailable, account.Status);
        Assert.Contains("did not answer", account.Message);
        Assert.NotNull(await store.ReadAsync("session")); // a timeout is not a sign-out
        never.Set();
    }

    [Fact]
    public async Task Cancelling_a_restore_ends_unavailable_with_retry_and_keeps_the_stored_session()
    {
        var (account, server, store) = Account();
        await Stored(store, server);
        using var cts = new CancellationTokenSource();
        using var release = new ManualResetEventSlim(false);
        server.Override = r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("/oauth/token")) return null;
            cts.Cancel();                                   // the app is closing the page / the caller gave up
            release.Wait(TimeSpan.FromSeconds(20));
            return MockIdentityServer.Json(HttpStatusCode.BadGateway, "{}");
        };
        await account.InitializeAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(HcgAccountStatus.Unavailable, account.Status);
        Assert.Contains("stopped", account.Message);
        Assert.NotNull(account.Identity);
        Assert.NotNull(await store.ReadAsync("session"));
        release.Set();
    }

    [Fact]
    public async Task A_late_refresh_after_another_caller_restored_reports_signed_in()
    {
        // The "refreshed meanwhile" path itself: a caller that set Restoring over a session another caller just renewed.
        var (account, server, store) = Account();
        await Stored(store, server);
        await account.InitializeAsync();
        Assert.True(account.IsSignedIn);
        var token = await account.GetAccessTokenAsync();
        Assert.True(await account.RecoverFromUnauthorizedAsync("an older token"));   // already refreshed: no new refresh
        Assert.Equal(HcgAccountStatus.SignedIn, account.Status);
        Assert.Equal(token, await account.GetAccessTokenAsync());
        Assert.Equal(1, server.RefreshCount);
    }
}

public class FeatureAccessTerminalStateTests
{
    private sealed class Throwing : HttpMessageHandler
    {
        public Exception Error { get; set; } = new InvalidOperationException("unexpected");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw Error;
    }

    [Theory]
    [InlineData("unexpected")]
    [InlineData("cancelled")]
    public async Task An_unexpected_or_cancelled_access_check_ends_unavailable_never_checking_and_never_touches_the_session(string kind)
    {
        var handler = new Throwing { Error = kind == "cancelled" ? new TaskCanceledException("stopped") : new InvalidOperationException("unexpected") };
        var config = MockIdentityServer.Config;
        var account = new HcgAccountService(config, new HcgAuthClient(new HttpClient(new MockIdentityServer()), config, TimeProvider.System),
            new SessionOnlyCredentialStore(), TimeProvider.System);
        var features = new FeatureAccessService(new HcgEcosystemClient(new HcgApiClient(new HttpClient(handler), account)), TimeProvider.System);
        HcgEcosystemTests.SignIn(account);
        try { await features.RefreshAsync("test"); } catch (Exception) { /* the state matters, not how the call ended */ }
        Assert.Equal(FeatureAccessStatus.Unavailable, features.Status);
        Assert.Contains("local builds keep working", features.StatusMessage);
        Assert.Equal(HcgAccountStatus.SignedIn, account.Status); // authorization trouble never changes authentication
        Assert.False(features.DecideAll().Where(d => d.Feature.Kind == FeatureKind.Account).Any(d => d.IsAllowed));
    }
}
