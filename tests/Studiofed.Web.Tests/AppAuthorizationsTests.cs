using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Studiofed.Web.Controllers;
using Studiofed.Web.Data;
using Studiofed.Web.Middleware;
using Studiofed.Web.Models;
using Studiofed.Web.Options;
using Studiofed.Web.Services;

namespace Studiofed.Web.Tests;

public sealed class AppAuthorizationsTests
{
    private const string Callback = "https://app.example/callback";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-extra-chars";

    // ---- scopes ----

    [Theory]
    [InlineData("read", "read", true)]
    [InlineData("read", "profile", true)]
    [InlineData("profile", "read", false)]
    [InlineData("write", "write:posts", true)]
    [InlineData("write", "read", false)]
    [InlineData("write:posts", "write:albums", false)]
    [InlineData("read write:posts", "write:posts", true)]
    public void Scopes_Grant(string granted, string required, bool expected)
        => Assert.Equal(expected, AppScopes.Grants(AppScopes.Split(granted), required));

    [Fact]
    public void Scopes_ParseLikeMastodon()
    {
        Assert.True(AppScopes.TryParse(null, out var none));
        Assert.Equal(["read"], none);
        Assert.True(AppScopes.TryParse("read+write:posts write:posts", out var plus));
        Assert.Equal(["read", "write:posts"], plus);
        Assert.False(AppScopes.TryParse("read admin:write", out _));
    }

    [Theory]
    [InlineData("read write follow push", "read write write:follows")]
    [InlineData("read:statuses read:notifications", "read")]
    [InlineData("write:statuses write:favourites", "write:posts write:comments write:boosts write:likes")]
    [InlineData("write:media write:accounts write:follows", "write:media write:profile write:follows")]
    [InlineData("push", "")]
    public void Scopes_TakeMastodonsNames(string asked, string expected)
    {
        Assert.True(AppScopes.TryParse(asked, out var scopes));
        Assert.Equal(expected, string.Join(' ', scopes));
    }

    [Fact]
    public void Scopes_StillRefuseAdmin()
        => Assert.False(AppScopes.TryParse("read write follow admin:read", out _));

    [Fact]
    public async Task MastodonClient_GetsAnAccessTokenThatDoesntExpire_AndStaysListed()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read write", mastodonClient: true);
        Assert.True(app.TokensDoNotExpire);

        var grant = await h.GrantAsync(app, "read write");

        Assert.Null(grant.ExpiresIn);
        var token = await h.Db.AppTokens.SingleAsync();
        Assert.Null(token.AccessExpiresUtc);
        token.RefreshExpiresUtc = DateTimeOffset.UtcNow.AddDays(-1);
        await h.Db.SaveChangesAsync();
        Assert.Equal(h.User.Id, (await h.Auth.GetUserFromBearerTokenAsync($"Bearer {grant.AccessToken}"))!.Id);
        Assert.Single(await h.Apps.ListAuthorisedAsync(h.User.Id));
    }

    [Fact]
    public async Task NativeApp_KeepsExpiringTokens_WhateverItsScopesAreCalled()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read:statuses write follow");
        Assert.False(app.TokensDoNotExpire);
        Assert.Equal(3600, (await h.GrantAsync(app, "read")).ExpiresIn);
    }

    // ---- registering ----

    [Fact]
    public async Task Register_KeepsOnlyAHashOfTheSecret()
    {
        var h = new Harness();

        var (app, secret, error) = await h.Apps.RegisterAsync(" Uploader ", [Callback, AppAuthorizations.OutOfBand], "read write:posts", "https://app.example");

        Assert.Null(error);
        Assert.Equal("Uploader", app!.Name);
        Assert.Equal([Callback, AppAuthorizations.OutOfBand], app.RedirectUris);
        Assert.Equal("read write:posts", app.Scopes);
        Assert.NotEqual(secret, app.ClientSecretHash);
        Assert.Equal(Passwords.HashToken(secret!), (await h.Db.OAuthApps.SingleAsync()).ClientSecretHash);
    }

    [Theory]
    [InlineData("", Callback, "read", "invalid_client_metadata")]
    [InlineData("App", "http://app.example/callback", "read", "invalid_redirect_uri")]
    [InlineData("App", "javascript:alert(1)", "read", "invalid_redirect_uri")]
    [InlineData("App", "https://app.example/callback#x", "read", "invalid_redirect_uri")]
    [InlineData("App", "/relative", "read", "invalid_redirect_uri")]
    [InlineData("App", Callback, "read admin", "invalid_scope")]
    public async Task Register_RefusesBadMetadata(string name, string redirect, string scopes, string expected)
    {
        var (app, _, error) = await new Harness().Apps.RegisterAsync(name, [redirect], scopes, null);
        Assert.Null(app);
        Assert.Equal(expected, error!.Error);
    }

    [Theory]
    [InlineData("http://localhost:8765/cb")]
    [InlineData("http://127.0.0.1/cb")]
    [InlineData("com.example.app:/oauth")]
    [InlineData(AppAuthorizations.OutOfBand)]
    public void RedirectUris_AllowLoopbackAppSchemesAndOutOfBand(string uri) => Assert.True(AppAuthorizations.IsAllowedRedirectUri(uri));

    [Fact]
    public async Task Register_RefusesTooManyRedirectUris()
    {
        var uris = Enumerable.Range(0, AppAuthorizations.MaxRedirectUris + 1).Select(i => $"https://app.example/{i}").ToList();
        Assert.Equal("invalid_redirect_uri", (await new Harness().Apps.RegisterAsync("App", uris, "read", null)).Error!.Error);
    }

    // ---- authorizing ----

    [Fact]
    public async Task Check_DefaultsToTheOnlyRedirectUriAndToRead()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read write");

        var (request, error) = await h.Apps.CheckAsync(app.ClientId, null, null, "code", null, null);

        Assert.Null(error);
        Assert.Equal(Callback, request!.RedirectUri);
        Assert.Equal(["read"], request.Scopes);
        Assert.Null(request.CodeChallenge);
    }

    [Theory]
    [InlineData("unknown", Callback, "read", "code", null, null, "invalid_client")]
    [InlineData(null, "https://evil.example/cb", "read", "code", null, null, "invalid_redirect_uri")]
    [InlineData(null, Callback, "read", "token", null, null, "unsupported_response_type")]
    [InlineData(null, Callback, "write:albums", "code", null, null, "invalid_scope")]
    [InlineData(null, Callback, "read", "code", "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", "plain", "invalid_request")]
    public async Task Check_RefusesBadRequests(string? clientId, string redirect, string scope, string responseType, string? challenge, string? method, string expected)
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read write:posts");

        var (_, error) = await h.Apps.CheckAsync(clientId ?? app.ClientId, redirect, scope, responseType, challenge, method);

        Assert.Equal(expected, error!.Error);
    }

    // ---- tokens ----

    [Fact]
    public async Task Code_WithPkce_GivesTokensThatSignIn_Once()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read write:posts");
        var code = await h.CodeAsync(app, "read write:posts", Challenge(Verifier));

        var (grant, error) = await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier);

        Assert.Null(error);
        Assert.StartsWith(AppAuthorizations.AccessPrefix, grant!.AccessToken);
        Assert.StartsWith(AppAuthorizations.RefreshPrefix, grant.RefreshToken);
        Assert.Equal("read write:posts", grant.Scopes);
        Assert.Equal(3600, grant.ExpiresIn);
        Assert.Equal(h.User.Id, (await h.Auth.GetUserFromBearerTokenAsync($"Bearer {grant.AccessToken}"))!.Id);
        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Error!.Error);
    }

    [Fact]
    public async Task Code_RefusedWithTheWrongVerifier_RedirectOrApp()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var (other, _) = await h.RegisterAsync("read");

        var wrongVerifier = await h.CodeAsync(app, "read", Challenge(Verifier));
        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, wrongVerifier, Callback, Verifier + "x")).Error!.Error);
        var missingVerifier = await h.CodeAsync(app, "read", Challenge(Verifier));
        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, missingVerifier, Callback, null)).Error!.Error);
        var otherApp = await h.CodeAsync(app, "read", Challenge(Verifier));
        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(other.ClientId, null, otherApp, Callback, Verifier)).Error!.Error);
        Assert.Equal("invalid_client", (await h.Apps.ExchangeCodeAsync("nobody", null, otherApp, Callback, Verifier)).Error!.Error);
    }

    [Fact]
    public async Task Code_WithoutPkce_NeedsTheSecret()
    {
        var h = new Harness();
        var (app, secret) = await h.RegisterAsync("read");

        var code = await h.CodeAsync(app, "read", challenge: null);
        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, null)).Error!.Error);
        Assert.Equal("invalid_client", (await h.Apps.ExchangeCodeAsync(app.ClientId, "wrong", code, Callback, null)).Error!.Error);
        Assert.NotNull((await h.Apps.ExchangeCodeAsync(app.ClientId, secret, code, Callback, null)).Grant);
    }

    [Theory]
    [InlineData("reset")]
    [InlineData("suspend")]
    public async Task Code_EndsWithTheAccountsOtherAccess(string how)
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var code = await h.CodeAsync(app, "read", Challenge(Verifier));

        if (how == "reset")
        {
            Assert.True(await h.Auth.SetPasswordAsync(h.User.Id, "another long password"));
        }
        else
        {
            h.User.SuspendedUtc = DateTimeOffset.UtcNow;
            await h.Db.SaveChangesAsync();
        }

        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Error!.Error);
        Assert.Empty(h.Db.AppTokens);
    }

    [Fact]
    public async Task Code_Expires()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var code = await h.CodeAsync(app, "read", Challenge(Verifier));
        (await h.Db.OAuthCodes.SingleAsync()).ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
        await h.Db.SaveChangesAsync();

        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Error!.Error);
    }

    [Fact]
    public async Task Refresh_KeepsTheOldTokensUntilTheNewOnesAreUsed_AndOnlyNarrows()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read write:posts");
        var first = await h.GrantAsync(app, "read write:posts");

        // The first answer never arrived, so the app asks again.
        Assert.NotNull((await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant);
        Assert.NotNull(await h.Apps.FindActiveAsync(first.AccessToken));
        var (second, error) = await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null);
        Assert.Null(error);
        Assert.NotEqual(first.AccessToken, second!.AccessToken);

        await h.UseAsync(second);
        await h.AgeReplacedAsync();
        Assert.Null(await h.Apps.FindActiveAsync(first.AccessToken));
        Assert.NotNull(await h.Apps.FindActiveAsync(second.AccessToken));

        Assert.Equal("invalid_scope", (await h.Apps.RefreshAsync(app.ClientId, null, second.RefreshToken, "write:albums")).Error!.Error);
        var (narrowed, _) = await h.Apps.RefreshAsync(app.ClientId, null, second.RefreshToken, "read");
        Assert.Equal("read", narrowed!.Scopes);
    }

    [Fact]
    public async Task Refresh_TwiceAtOnce_LeavesBothRequestsWithTokensThatWork()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");

        var one = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        await h.UseAsync(one);
        var two = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        await h.UseAsync(two);

        Assert.NotNull(await h.Apps.FindActiveAsync(one.AccessToken));
        Assert.NotNull(await h.Apps.FindActiveAsync(two.AccessToken));
    }

    [Fact]
    public async Task ReplacedAccessToken_WorksForAMinute_ForRequestsOnTheirWay()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        await h.UseAsync((await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!);

        Assert.NotNull(await h.Apps.FindActiveAsync(first.AccessToken));
        Assert.Equal("alice", (await h.Auth.GetUserFromBearerTokenAsync($"Bearer {first.AccessToken}"))?.Username);

        await h.AgeReplacedAsync();

        Assert.Null(await h.Apps.FindActiveAsync(first.AccessToken));
        Assert.Null(await h.Auth.GetUserFromBearerTokenAsync($"Bearer {first.AccessToken}"));
    }

    [Theory]
    [InlineData("old token revoked")]
    [InlineData("new token revoked")]
    [InlineData("password reset")]
    [InlineData("expired")]
    public async Task ReplacedAccessToken_StopsAtOnce_When(string what)
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        var second = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        await h.UseAsync(second);
        // Another approval of the same app still works, and doesn't keep this one's old token going.
        await h.GrantAsync(app, "read");
        switch (what)
        {
            case "old token revoked":
                Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, first.AccessToken));
                break;
            case "new token revoked":
                Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, second.AccessToken));
                break;
            case "password reset":
                Assert.True(await h.Auth.SetPasswordAsync(h.User.Id, "another long password"));
                break;
            default:
                (await h.Db.AppTokens.SingleAsync(x => x.ReplacedUtc != null)).AccessExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
                await h.Db.SaveChangesAsync();
                break;
        }

        Assert.Null(await h.Apps.FindActiveAsync(first.AccessToken));
        Assert.Null(await h.Auth.GetUserFromBearerTokenAsync($"Bearer {first.AccessToken}"));
    }

    [Fact]
    public async Task Refresh_WithATokenReplacedAWhileAgo_EndsTheWholeGrant_ButNotOthers()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        var otherDevice = await h.GrantAsync(app, "read");
        var second = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        await h.UseAsync(second);
        await h.AgeReplacedAsync();

        Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Error!.Error);

        Assert.Null(await h.Apps.FindActiveAsync(second.AccessToken));
        Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(app.ClientId, null, second.RefreshToken, null)).Error!.Error);
        Assert.NotNull(await h.Apps.FindActiveAsync(otherDevice.AccessToken));
    }

    [Fact]
    public async Task Refresh_WithAReplacedToken_DoesNotOutliveAPasswordReset()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        await h.UseAsync((await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!);

        Assert.True(await h.Auth.SetPasswordAsync(h.User.Id, "another long password"));

        Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Error!.Error);
    }

    [Fact]
    public async Task Refresh_WorksForTokensFromBeforeGrantsWereRecorded()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        (await h.Db.AppTokens.SingleAsync()).GrantId = null;
        await h.Db.SaveChangesAsync();

        var second = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        await h.UseAsync(second);

        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, second.AccessToken));
        Assert.DoesNotContain(await h.Db.AppTokens.ToListAsync(), x => x.RevokedUtc is null);
    }

    [Fact]
    public async Task Refresh_KeepsWhenTheAppWasApproved_AndForgetsTokensNobodyCanUse()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var grant = await h.GrantAsync(app, "read");
        var approved = DateTimeOffset.UtcNow.AddDays(-100);
        (await h.Db.AppTokens.SingleAsync()).CreatedUtc = approved;
        await h.Db.SaveChangesAsync();
        grant = (await h.Apps.RefreshAsync(app.ClientId, null, grant.RefreshToken, null)).Grant!;
        await h.UseAsync(grant);
        var oldest = await h.Db.AppTokens.SingleAsync(x => x.ReplacedUtc != null);
        oldest.RefreshExpiresUtc = DateTimeOffset.UtcNow.AddDays(-1);
        await h.Db.SaveChangesAsync();

        Assert.NotNull((await h.Apps.RefreshAsync(app.ClientId, null, grant.RefreshToken, null)).Grant);

        Assert.DoesNotContain(await h.Db.AppTokens.ToListAsync(), x => x.Id == oldest.Id);
        Assert.Equal(approved, Assert.Single(await h.Apps.ListAuthorisedAsync(h.User.Id)).AuthorisedUtc);
    }

    [Fact]
    public async Task Code_SentAgain_EndsTheTokensItGave_AndTheirRenewals()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var code = await h.CodeAsync(app, "read", Challenge(Verifier));
        var first = (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Grant!;
        var second = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        var otherDevice = await h.GrantAsync(app, "read");

        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Error!.Error);

        Assert.Null(await h.Apps.FindActiveAsync(first.AccessToken));
        Assert.Null(await h.Apps.FindActiveAsync(second.AccessToken));
        Assert.NotNull(await h.Apps.FindActiveAsync(otherDevice.AccessToken));
    }

    [Theory]
    [InlineData("no verifier")]
    [InlineData("another redirect")]
    [InlineData("expired")]
    public async Task Code_FoundLater_CantSignTheAppOut(string how)
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var code = await h.CodeAsync(app, "read", Challenge(Verifier));
        var grant = (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Grant!;
        if (how == "expired")
        {
            (await h.Db.OAuthCodes.SingleAsync()).ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
            await h.Db.SaveChangesAsync();
        }

        var (again, error) = await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, how == "another redirect" ? "https://other.example/cb" : Callback, how == "no verifier" ? null : Verifier);

        Assert.Null(again);
        Assert.Equal("invalid_grant", error!.Error);
        Assert.NotNull(await h.Apps.FindActiveAsync(grant.AccessToken));
    }

    [Fact]
    public async Task Revoke_ByAccessToken_EndsARenewalSomeoneElseMadeEarlier()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var owner = await h.GrantAsync(app, "read");
        var thief = (await h.Apps.RefreshAsync(app.ClientId, null, owner.RefreshToken, null)).Grant!;
        (await h.Db.AppTokens.SingleAsync(x => x.ReplacesId != null)).IssuedUtc -= AppAuthorizations.RefreshOverlap * 2;
        await h.Db.SaveChangesAsync();

        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, owner.AccessToken));

        Assert.Null(await h.Apps.FindActiveAsync(thief.AccessToken));
        Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(app.ClientId, null, thief.RefreshToken, null)).Error!.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revoke_OfATokenReplacedAWhileAgo_EndsTheRenewalToo(bool accessToken)
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var owner = await h.GrantAsync(app, "read");
        var thief = (await h.Apps.RefreshAsync(app.ClientId, null, owner.RefreshToken, null)).Grant!;
        await h.UseAsync(thief);
        await h.AgeReplacedAsync();

        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, accessToken ? owner.AccessToken : owner.RefreshToken));

        Assert.Null(await h.Apps.FindActiveAsync(thief.AccessToken));
    }

    [Fact]
    public async Task Revoke_OfBothOldTokensRightAfterRenewing_LeavesTheNewOnes()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        var second = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;

        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, first.AccessToken));
        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, first.RefreshToken));
        await h.AgeReplacedAsync();
        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, first.AccessToken));

        Assert.NotNull(await h.Apps.FindActiveAsync(second.AccessToken));
    }

    [Fact]
    public async Task AccessGivenFromASessionAResetHasEnded_IsRefused()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var header = $"Bearer {await h.SessionAsync()}";
        var (request, _) = await h.Apps.CheckAsync(app.ClientId, Callback, "read", "code", Challenge(Verifier), "S256");
        Assert.NotNull(await h.Apps.CreatePersonalAsync(h.User.Id, "before", ["read"], header));
        Assert.NotNull(await h.Apps.IssueCodeAsync(request!, h.User.Id, header));

        Assert.True(await h.Auth.SetPasswordAsync(h.User.Id, "another long password"));

        Assert.Null(await h.Apps.CreatePersonalAsync(h.User.Id, "after", ["read"], header));
        Assert.Null(await h.Apps.IssueCodeAsync(request!, h.User.Id, header));
        Assert.DoesNotContain(await h.Db.AppTokens.ToListAsync(), x => x.RevokedUtc is null);
        Assert.DoesNotContain(await h.Db.OAuthCodes.ToListAsync(), x => x.UsedUtc is null);
    }

    [Fact]
    public async Task Refresh_WhenTwoHoldersKeepRenewing_EndsTheGrant()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        // A thief renews a copied token and uses it; the app's own access token stops, so it renews at once too.
        var thief = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        await h.UseAsync(thief);
        var owner = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        await h.UseAsync(owner);

        var next = (await h.Apps.RefreshAsync(app.ClientId, null, thief.RefreshToken, null)).Grant!;
        await h.UseAsync(next);
        Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(app.ClientId, null, owner.RefreshToken, null)).Error!.Error);

        Assert.Null(await h.Apps.FindActiveAsync(next.AccessToken));
        Assert.Null(await h.Apps.FindActiveAsync(owner.AccessToken));
    }

    [Fact]
    public async Task Refresh_AfterAnAnswerThatWasLost_KeepsRenewing()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var grant = await h.GrantAsync(app, "read");
        for (var i = 0; i < 4; i++)
        {
            Assert.NotNull((await h.Apps.RefreshAsync(app.ClientId, null, grant.RefreshToken, null)).Grant);
            grant = (await h.Apps.RefreshAsync(app.ClientId, null, grant.RefreshToken, null)).Grant!;
            await h.UseAsync(grant);
        }

        Assert.NotNull(await h.Apps.FindActiveAsync(grant.AccessToken));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task Revoke_OfARenewedToken_LeavesTheNewOnes(bool used, bool accessToken, bool kept)
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var first = await h.GrantAsync(app, "read");
        var second = (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Grant!;
        if (used)
        {
            await h.UseAsync(second);
        }

        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, accessToken ? first.AccessToken : first.RefreshToken));

        Assert.Null(await h.Apps.FindActiveAsync(first.AccessToken));
        Assert.Equal(kept, await h.Apps.FindActiveAsync(second.AccessToken) is not null);
        if (kept)
        {
            Assert.NotNull((await h.Apps.RefreshAsync(app.ClientId, null, second.RefreshToken, null)).Grant);
            // The revoked one can't be renewed, even right after, and trying doesn't hurt the app.
            Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(app.ClientId, null, first.RefreshToken, null)).Error!.Error);
            Assert.NotNull(await h.Apps.FindActiveAsync(second.AccessToken));
        }
    }

    [Theory]
    [InlineData("client_secret_post", true, true)]
    [InlineData("none", true, false)]
    [InlineData(null, false, true)]
    [InlineData(null, true, false)]
    public async Task AnAppThatCanKeepItsSecret_NeedsItToRenewAndRevoke(string? declared, bool pkce, bool needed)
    {
        var h = new Harness();
        var (registered, secret, _) = await h.Apps.RegisterAsync("App", [Callback], "read", null, authMethod: declared);
        var app = registered!;
        var code = await h.CodeAsync(app, "read", pkce ? Challenge(Verifier) : null);
        if (declared == "client_secret_post")
        {
            Assert.Equal("invalid_client", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Error!.Error);
        }

        var grant = (await h.Apps.ExchangeCodeAsync(app.ClientId, secret, code, Callback, pkce ? Verifier : null)).Grant!;

        Assert.Equal(needed ? "invalid_client" : null, (await h.Apps.RefreshAsync(app.ClientId, null, grant.RefreshToken, null)).Error?.Error);
        Assert.Equal("invalid_client", (await h.Apps.RefreshAsync(app.ClientId, "wrong", grant.RefreshToken, null)).Error!.Error);
        var renewed = (await h.Apps.RefreshAsync(app.ClientId, secret, grant.RefreshToken, null)).Grant!;
        await h.UseAsync(renewed);
        Assert.Equal(needed ? "invalid_client" : null, (await h.Apps.RefreshAsync(app.ClientId, null, renewed.RefreshToken, null)).Error?.Error);
        Assert.Equal(needed ? "invalid_client" : null, (await h.Apps.RevokeAsync(app.ClientId, null, renewed.AccessToken))?.Error);
    }

    [Fact]
    public async Task OneSignInWithTheSecret_ChangesNothingForTheAppsOtherUsers()
    {
        var h = new Harness();
        var (app, secret) = await h.RegisterAsync("read");
        var other = await h.GrantAsync(app, "read");

        var code = await h.CodeAsync(app, "read", challenge: null);
        Assert.NotNull((await h.Apps.ExchangeCodeAsync(app.ClientId, secret, code, Callback, null)).Grant);

        Assert.NotNull((await h.Apps.RefreshAsync(app.ClientId, null, other.RefreshToken, null)).Grant);
    }

    [Fact]
    public async Task Register_RefusesAnUnknownAuthMethod()
        => Assert.Equal("invalid_client_metadata", (await new Harness().Apps.RegisterAsync("App", [Callback], "read", null, authMethod: "private_key_jwt")).Error!.Error);

    [Fact]
    public async Task Refresh_RefusedForAnotherAppOrOnceExpired()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var (other, _) = await h.RegisterAsync("read");
        var grant = await h.GrantAsync(app, "read");

        Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(other.ClientId, null, grant.RefreshToken, null)).Error!.Error);
        (await h.Db.AppTokens.SingleAsync()).RefreshExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
        await h.Db.SaveChangesAsync();
        Assert.Equal("invalid_grant", (await h.Apps.RefreshAsync(app.ClientId, null, grant.RefreshToken, null)).Error!.Error);
    }

    [Fact]
    public async Task AccessToken_Expires()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var grant = await h.GrantAsync(app, "read");
        (await h.Db.AppTokens.SingleAsync()).AccessExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
        await h.Db.SaveChangesAsync();

        Assert.Null(await h.Auth.GetUserFromBearerTokenAsync($"Bearer {grant.AccessToken}"));
    }

    [Fact]
    public async Task Revoke_EndsTheToken_ButOnlyForItsOwnApp()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var (other, _) = await h.RegisterAsync("read");
        var grant = await h.GrantAsync(app, "read");

        Assert.Null(await h.Apps.RevokeAsync(other.ClientId, null, grant.AccessToken));
        Assert.NotNull(await h.Apps.FindActiveAsync(grant.AccessToken));
        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, grant.RefreshToken));
        Assert.Null(await h.Apps.FindActiveAsync(grant.AccessToken));
        Assert.Null(await h.Apps.RevokeAsync(app.ClientId, null, "sfa_unknown"));
    }

    // ---- the account's own apps and tokens ----

    [Fact]
    public async Task PersonalToken_DoesNotExpire_AndCanBeRevoked()
    {
        var h = new Harness();
        var (token, raw) = (await h.Apps.CreatePersonalAsync(h.User.Id, "Backup script", ["read"]))!.Value;

        Assert.Null(token.AccessExpiresUtc);
        Assert.Equal(h.User.Id, (await h.Auth.GetUserFromBearerTokenAsync($"Bearer {raw}"))!.Id);
        Assert.Single(await h.Apps.ListPersonalAsync(h.User.Id));
        Assert.False(await h.Apps.RevokePersonalAsync(Guid.NewGuid(), token.Id));
        Assert.True(await h.Apps.RevokePersonalAsync(h.User.Id, token.Id));
        Assert.Null(await h.Auth.GetUserFromBearerTokenAsync($"Bearer {raw}"));
        Assert.Empty(await h.Apps.ListPersonalAsync(h.User.Id));
    }

    [Fact]
    public async Task AuthorisedApps_ListCombinedScopes_AndRevokingEndsThemAll()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read write:posts write:albums");
        var first = await h.GrantAsync(app, "read write:posts");
        var second = await h.GrantAsync(app, "write:albums");

        var listed = Assert.Single(await h.Apps.ListAuthorisedAsync(h.User.Id));
        Assert.Equal(["read", "write:albums", "write:posts"], listed.Scopes);

        var (otherApp, _) = await h.RegisterAsync("read");
        var pending = await h.CodeAsync(app, "read", Challenge(Verifier));
        var otherPending = await h.CodeAsync(otherApp, "read", Challenge(Verifier));

        Assert.True(await h.Apps.RevokeAppAsync(h.User.Id, app.Id));
        Assert.Equal("invalid_grant", (await h.Apps.ExchangeCodeAsync(app.ClientId, null, pending, Callback, Verifier)).Error!.Error);
        Assert.NotNull((await h.Apps.ExchangeCodeAsync(otherApp.ClientId, null, otherPending, Callback, Verifier)).Grant);
        Assert.True(await h.Apps.RevokeAppAsync(h.User.Id, otherApp.Id));
        Assert.Null(await h.Apps.FindActiveAsync(first.AccessToken));
        Assert.Null(await h.Apps.FindActiveAsync(second.AccessToken));
        Assert.Empty(await h.Apps.ListAuthorisedAsync(h.User.Id));
        Assert.False(await h.Apps.RevokeAppAsync(h.User.Id, app.Id));
    }

    [Fact]
    public async Task PasswordReset_EndsAppsAndPersonalTokens_ButChangingItDoesNot()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");
        var grant = await h.GrantAsync(app, "read");
        var (_, personal) = (await h.Apps.CreatePersonalAsync(h.User.Id, "script", ["read"]))!.Value;

        Assert.Null(await h.Auth.ChangePasswordAsync(h.User.Id, "old password!", "new password!"));
        Assert.NotNull(await h.Apps.FindActiveAsync(grant.AccessToken));

        Assert.True(await h.Auth.SetPasswordAsync(h.User.Id, "another password!"));
        Assert.Null(await h.Apps.FindActiveAsync(grant.AccessToken));
        Assert.Null(await h.Apps.FindActiveAsync(personal));
    }

    // ---- what tokens may reach ----

    [Theory]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.List), "GET", AppScopes.Read)]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.Upload), "POST", AppScopes.WritePosts)]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.Limits), "GET", "read write:posts")]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.GetById), "GET", "read write:posts")]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.Update), "PATCH", AppScopes.WritePosts)]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.Like), "POST", AppScopes.WriteLikes)]
    [InlineData(typeof(ApiImagesController), nameof(ApiImagesController.Boost), "POST", AppScopes.WriteBoosts)]
    [InlineData(typeof(ApiRemotePostsController), nameof(ApiRemotePostsController.Unboost), "DELETE", AppScopes.WriteBoosts)]
    [InlineData(typeof(ApiAlbumsController), nameof(ApiAlbumsController.Create), "POST", AppScopes.WriteAlbums)]
    [InlineData(typeof(ApiProfileController), nameof(ApiProfileController.Update), "PUT", AppScopes.WriteProfile)]
    [InlineData(typeof(ApiProfileController), nameof(ApiProfileController.ApproveFollow), "POST", AppScopes.WriteFollows)]
    [InlineData(typeof(ApiAuthController), nameof(ApiAuthController.Me), "GET", AppScopes.Profile)]
    [InlineData(typeof(ApiAuthController), nameof(ApiAuthController.ChangePassword), "POST", null)]
    [InlineData(typeof(ApiTwoFactorController), nameof(ApiTwoFactorController.BeginTotp), "POST", null)]
    [InlineData(typeof(ApiTwoFactorController), nameof(ApiTwoFactorController.Get), "GET", null)]
    [InlineData(typeof(ApiAuthController), nameof(ApiAuthController.Logout), "POST", null)]
    [InlineData(typeof(OpsController), nameof(OpsController.CreateUser), "POST", null)]
    [InlineData(typeof(AccountMovesController), nameof(AccountMovesController.AddAlias), "POST", null)]
    [InlineData(typeof(AccountsController), nameof(AccountsController.DeleteOwn), "POST", null)]
    [InlineData(typeof(OAuthController), nameof(OAuthController.CreatePersonalToken), "POST", null)]
    [InlineData(typeof(OAuthController), nameof(OAuthController.AuthorisedApps), "GET", null)]
    [InlineData(typeof(OAuthController), nameof(OAuthController.Decide), "POST", null)]
    [InlineData(typeof(ApiInvitesController), nameof(ApiInvitesController.Create), "POST", null)]
    [InlineData(typeof(MastodonAccountsController), nameof(MastodonAccountsController.VerifyCredentials), "GET", AppScopes.Profile)]
    [InlineData(typeof(MastodonAccountsController), nameof(MastodonAccountsController.Statuses), "GET", AppScopes.Read)]
    [InlineData(typeof(MastodonAccountsController), nameof(MastodonAccountsController.Follow), "POST", AppScopes.WriteFollows)]
    [InlineData(typeof(MastodonAccountsController), nameof(MastodonAccountsController.Authorize), "POST", AppScopes.WriteFollows)]
    [InlineData(typeof(MastodonTimelinesController), nameof(MastodonTimelinesController.Home), "GET", AppScopes.Read)]
    [InlineData(typeof(MastodonStatusesController), nameof(MastodonStatusesController.Create), "POST", "write:posts write:comments")]
    [InlineData(typeof(MastodonStatusesController), nameof(MastodonStatusesController.Edit), "PUT", AppScopes.WritePosts)]
    [InlineData(typeof(MastodonMediaController), nameof(MastodonMediaController.Upload), "POST", "write:media write:posts")]
    [InlineData(typeof(MastodonAccountsController), nameof(MastodonAccountsController.UpdateCredentials), "PATCH", AppScopes.WriteProfile)]
    [InlineData(typeof(MastodonAccountsController), nameof(MastodonAccountsController.RemoveHeader), "DELETE", AppScopes.WriteProfile)]
    [InlineData(typeof(ApiProfileController), nameof(ApiProfileController.UploadHeader), "POST", AppScopes.WriteProfile)]
    [InlineData(typeof(MastodonStatusesController), nameof(MastodonStatusesController.Delete), "DELETE", "write:posts write:comments")]
    [InlineData(typeof(MastodonStatusesController), nameof(MastodonStatusesController.Favourite), "POST", AppScopes.WriteLikes)]
    [InlineData(typeof(MastodonStatusesController), nameof(MastodonStatusesController.Reblog), "POST", AppScopes.WriteBoosts)]
    [InlineData(typeof(MastodonNotificationsController), nameof(MastodonNotificationsController.List), "GET", AppScopes.Read)]
    [InlineData(typeof(MastodonSearchController), nameof(MastodonSearchController.Search), "GET", AppScopes.Read)]
    [InlineData(typeof(MastodonEmptyController), nameof(MastodonEmptyController.Markers), "GET", AppScopes.Read)]
    public void AcceptedScopes_AreDeclared_OrAppsAreKeptOut(Type controller, string action, string method, string? expected)
        => Assert.Equal(expected, AppScopeFilter.AcceptedScopes(Descriptor(controller, action), method) is { } scopes ? string.Join(' ', scopes) : null);

    [Fact]
    public async Task Filter_LetsATokenThroughOnlyWithTheScope()
    {
        var h = new Harness();
        var (_, readOnly) = (await h.Apps.CreatePersonalAsync(h.User.Id, "reader", ["read"]))!.Value;
        var (_, poster) = (await h.Apps.CreatePersonalAsync(h.User.Id, "poster", ["write"]))!.Value;
        var filter = new AppScopeFilter(h.Apps);

        var denied = await RunFilterAsync(filter, typeof(ApiImagesController), nameof(ApiImagesController.Upload), "POST", readOnly);
        Assert.False(denied.Ran);
        Assert.Equal(403, Assert.IsType<ObjectResult>(denied.Result).StatusCode);
        Assert.Contains("write:posts", denied.Headers.WWWAuthenticate.ToString());

        Assert.True((await RunFilterAsync(filter, typeof(ApiImagesController), nameof(ApiImagesController.Upload), "POST", poster)).Ran);
        Assert.True((await RunFilterAsync(filter, typeof(ApiImagesController), nameof(ApiImagesController.List), "GET", readOnly)).Ran);
        // The post limits take either scope: a token that may post reads them without read, and a reader still can.
        Assert.True((await RunFilterAsync(filter, typeof(ApiImagesController), nameof(ApiImagesController.Limits), "GET", poster)).Ran);
        Assert.True((await RunFilterAsync(filter, typeof(ApiImagesController), nameof(ApiImagesController.Limits), "GET", readOnly)).Ran);
        var (_, liker) = (await h.Apps.CreatePersonalAsync(h.User.Id, "liker", ["write:likes"]))!.Value;
        var neither = await RunFilterAsync(filter, typeof(ApiImagesController), nameof(ApiImagesController.Limits), "GET", liker);
        Assert.False(neither.Ran);
        Assert.Contains("scope=\"read\"", neither.Headers.WWWAuthenticate.ToString());
        Assert.False((await RunFilterAsync(filter, typeof(OpsController), nameof(OpsController.CreateUser), "POST", poster)).Ran);
        Assert.NotNull((await h.Db.AppTokens.AsNoTracking().SingleAsync(x => x.Name == "reader")).LastUsedUtc);
    }

    // Regression: PostyFox's token (write:posts, no read) got insufficient_scope reading back the post it had just made.
    [Fact]
    public async Task GetById_APosterWithoutRead_SeesItsOwnPostsOnly()
    {
        var h = new Harness();
        var bob = InteractionKit.AddUser(h.Db, "bob");
        var own = InteractionKit.AddPost(h.Db, h.User);
        var others = InteractionKit.AddPost(h.Db, bob);
        var (_, poster) = (await h.Apps.CreatePersonalAsync(h.User.Id, "poster", ["write:posts"]))!.Value;
        var (_, reader) = (await h.Apps.CreatePersonalAsync(h.User.Id, "reader", ["read"]))!.Value;

        Assert.IsType<OkObjectResult>(await GetByIdAsync(h, poster, own.Id));
        var refused = Assert.IsType<ObjectResult>(await GetByIdAsync(h, poster, others.Id));
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("{\"error\":\"insufficient_scope\",\"scope\":\"read\"}", JsonSerializer.Serialize(refused.Value));
        Assert.IsType<OkObjectResult>(await GetByIdAsync(h, reader, others.Id));
        // A signed-in session isn't held to scopes.
        Assert.IsType<OkObjectResult>(await GetByIdAsync(h, null, others.Id));
    }

    // Runs the scope filter, then the action on the same request, as MVC does.
    private static async Task<IActionResult?> GetByIdAsync(Harness h, string? token, Guid id)
    {
        var controller = new ApiImagesController(
            new PostgresImageRepository(h.Db),
            new InteractionKit.NoPosting(),
            TestLikes.For(h.Db),
            new PostgresAnnounceActivityRepository(h.Db),
            token is null ? new InteractionKit.Viewers(h.User) : h.Auth,
            InteractionKit.FollowsFor(h.Db),
            Microsoft.Extensions.Options.Options.Create(new PostOptions()),
            TestBoosts.For(h.Db), new SubmissionKeys(h.Db))
        {
            ControllerContext = InteractionKit.Context()
        };
        var http = controller.HttpContext;
        http.Request.Method = "GET";
        if (token is not null)
        {
            http.Request.Headers.Authorization = $"Bearer {token}";
        }

        var actionContext = new ActionContext(http, new RouteData(), Descriptor(typeof(ApiImagesController), nameof(ApiImagesController.GetById)));
        var context = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), controller);
        IActionResult? result = null;
        await new AppScopeFilter(h.Apps).OnActionExecutionAsync(context, async () =>
        {
            result = await controller.GetById(id, CancellationToken.None);
            return new ActionExecutedContext(actionContext, [], controller);
        });
        return context.Result ?? result;
    }

    [Fact]
    public async Task Filter_LeavesSessionsAndUnknownTokensToTheAction()
    {
        var h = new Harness();
        var filter = new AppScopeFilter(h.Apps);

        Assert.True((await RunFilterAsync(filter, typeof(OpsController), nameof(OpsController.CreateUser), "POST", "a-session-token")).Ran);
        Assert.True((await RunFilterAsync(filter, typeof(OpsController), nameof(OpsController.CreateUser), "POST", "sfa_revoked-or-unknown")).Ran);
    }

    // ---- the HTTP endpoints ----

    [Fact]
    public async Task Endpoints_RegisterAuthorizeAndSwapTheCode_AsAMastodonClientWould()
    {
        var h = new Harness();
        var controller = h.Controller(json: new { client_name = "Uploader", redirect_uris = Callback, scopes = "read write:posts", website = "https://app.example" });
        var registered = Json(await controller.Register(CancellationToken.None));
        var clientId = registered.GetProperty("client_id").GetString()!;
        Assert.Equal(["read", "write:posts"], registered.GetProperty("scopes").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(Callback, registered.GetProperty("redirect_uri").GetString());

        var described = Json(await h.Controller().Describe(clientId, Callback, "read write:posts", "code", Challenge(Verifier), "S256", CancellationToken.None));
        Assert.Equal("Uploader", described.GetProperty("app").GetProperty("name").GetString());
        Assert.Equal(2, described.GetProperty("scopes").GetArrayLength());

        var signedIn = h.Controller(bearer: await h.SessionAsync());
        var decided = Json(await signedIn.Decide(new AuthorizeDecision(clientId, Callback, "read write:posts", "code", Challenge(Verifier), "S256", "xyz", true), CancellationToken.None));
        var redirect = new Uri(decided.GetProperty("redirectTo").GetString()!);
        Assert.StartsWith(Callback + "?code=", redirect.ToString());
        Assert.Contains("state=xyz", redirect.Query);
        var code = Uri.UnescapeDataString(redirect.Query.Split('&')[0]["?code=".Length..]);

        var tokens = Json(await h.Controller(form: new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["redirect_uri"] = Callback,
            ["code_verifier"] = Verifier
        }).Token(CancellationToken.None));
        Assert.Equal("Bearer", tokens.GetProperty("token_type").GetString());
        Assert.Equal("read write:posts", tokens.GetProperty("scope").GetString());
        Assert.StartsWith("sfr_", tokens.GetProperty("refresh_token").GetString());

        var refreshed = Json(await h.Controller(form: new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()
        }, basic: (clientId, registered.GetProperty("client_secret").GetString()!)).Token(CancellationToken.None));
        Assert.NotEqual(tokens.GetProperty("access_token").GetString(), refreshed.GetProperty("access_token").GetString());
    }

    [Fact]
    public async Task Endpoints_TokenExpiry_FollowsWhereTheAppRegistered_NotItsScopeNames()
    {
        var h = new Harness();
        var form = new { client_name = "App", redirect_uris = Callback, scopes = "read write" };
        var mastodon = Json(await h.Controller(json: form).Register(CancellationToken.None)).GetProperty("client_id").GetString();
        var native = Json(await h.Controller(json: new { client_name = "App", redirect_uris = Callback, scopes = "read:statuses follow" }).RegisterApp(CancellationToken.None)).GetProperty("client_id").GetString();

        Assert.True((await h.Db.OAuthApps.SingleAsync(x => x.ClientId == mastodon)).TokensDoNotExpire);
        Assert.False((await h.Db.OAuthApps.SingleAsync(x => x.ClientId == native)).TokensDoNotExpire);
    }

    [Fact]
    public void WriteMedia_OnlyUploads()
    {
        Assert.True(AppScopes.TryParse("write:media", out var scopes));
        Assert.Equal([AppScopes.WriteMedia], scopes);
        Assert.False(AppScopes.Grants(scopes, AppScopes.WritePosts));
    }

    [Fact]
    public async Task Endpoints_Refusal_SendsAccessDeniedBack()
    {
        var h = new Harness();
        var (app, _) = await h.RegisterAsync("read");

        var decided = Json(await h.Controller(bearer: await h.SessionAsync()).Decide(new AuthorizeDecision(app.ClientId, Callback, "read", "code", null, null, "s", false), CancellationToken.None));

        Assert.Equal($"{Callback}?error=access_denied&state=s", decided.GetProperty("redirectTo").GetString());
        Assert.Empty(h.Db.OAuthCodes);
    }

    [Fact]
    public async Task Endpoints_OutOfBand_ShowsTheCode()
    {
        var h = new Harness();
        var (app, _, _) = await h.Apps.RegisterAsync("CLI", [AppAuthorizations.OutOfBand], "read", null);

        var decided = Json(await h.Controller(bearer: await h.SessionAsync()).Decide(new AuthorizeDecision(app!.ClientId, null, "read", "code", null, null, null, true), CancellationToken.None));

        Assert.False(string.IsNullOrEmpty(decided.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task Endpoints_DecideNeedsSignIn_AndBadRequestsAnswerOAuthErrors()
    {
        var h = new Harness();
        Assert.IsType<UnauthorizedResult>(await h.Controller().Decide(new AuthorizeDecision("x", Callback, "read", "code", null, null, null, true), CancellationToken.None));
        var bad = Assert.IsType<ObjectResult>(await h.Controller().Describe("nobody", Callback, "read", "code", null, null, CancellationToken.None));
        Assert.Equal(401, bad.StatusCode);
        var unsupported = Assert.IsType<ObjectResult>(await h.Controller(form: new() { ["grant_type"] = "password" }).Token(CancellationToken.None));
        Assert.Equal(400, unsupported.StatusCode);
        Assert.Contains("unsupported_grant_type", JsonSerializer.Serialize(unsupported.Value));
    }

    [Fact]
    public async Task Endpoints_PersonalTokens_ShowTheTokenOnce()
    {
        var h = new Harness();
        var controller = h.Controller(bearer: await h.SessionAsync());

        var created = Json(await controller.CreatePersonalToken(new CreatePersonalTokenRequest("Backup", ["read", "write:albums"]), CancellationToken.None));
        Assert.StartsWith("sfa_", created.GetProperty("token").GetString());
        var listed = Json(await controller.PersonalTokens(CancellationToken.None));
        var token = Assert.Single(listed.GetProperty("tokens").EnumerateArray());
        Assert.False(token.TryGetProperty("token", out _));
        Assert.Equal(AppScopes.All.Count, listed.GetProperty("scopes").GetArrayLength());

        Assert.IsType<BadRequestObjectResult>(await controller.CreatePersonalToken(new CreatePersonalTokenRequest("", ["read"]), CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await controller.CreatePersonalToken(new CreatePersonalTokenRequest("x", ["admin"]), CancellationToken.None));
        Assert.IsType<NoContentResult>(await controller.RevokePersonalToken(created.GetProperty("id").GetGuid(), CancellationToken.None));
        Assert.IsType<NotFoundResult>(await controller.RevokePersonalToken(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public void Metadata_DescribesTheEndpoints()
    {
        var metadata = Json(new Harness().Controller().Metadata());
        Assert.Equal("https://photos.example/oauth/token", metadata.GetProperty("token_endpoint").GetString());
        // Studiofed's own registration, whose tokens expire, not Mastodon's.
        Assert.Equal("https://photos.example/api/apps", metadata.GetProperty("app_registration_endpoint").GetString());
        Assert.Equal(["S256"], metadata.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(x => x.GetString()));
    }

    // ---- helpers ----

    private static string Challenge(string verifier)
        => Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static JsonElement Json(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);

    private static ControllerActionDescriptor Descriptor(Type controller, string action) => new()
    {
        ControllerTypeInfo = controller.GetTypeInfo(),
        MethodInfo = controller.GetMethods().First(x => x.Name == action)
    };

    private static async Task<(bool Ran, IActionResult? Result, IHeaderDictionary Headers)> RunFilterAsync(AppScopeFilter filter, Type controller, string action, string method, string token)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Headers.Authorization = $"Bearer {token}";
        var actionContext = new ActionContext(http, new RouteData(), Descriptor(controller, action));
        var context = new ActionExecutingContext(actionContext, [], new Dictionary<string, object?>(), controller: null!);
        var ran = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, [], controller: null!));
        });
        return (ran, context.Result, http.Response.Headers);
    }

    private sealed class Harness
    {
        public Harness()
        {
            Db = TestInbox.NewDb();
            User = new LocalUser { Username = "alice", PasswordHash = Passwords.Hash("old password!") };
            Db.LocalUsers.Add(User);
            Db.SaveChanges();
            Apps = new AppAuthorizations(Db, Microsoft.Extensions.Options.Options.Create(new AppsOptions()));
            Auth = new AuthService(Db, new PostgresUserRepository(Db), Microsoft.Extensions.Options.Options.Create(new AuthOptions()), new SignUpEmail(), NullLogger<AuthService>.Instance);
        }

        public AppDbContext Db { get; }
        public LocalUser User { get; }
        public AppAuthorizations Apps { get; }
        public AuthService Auth { get; }

        public async Task<(OAuthApp App, string Secret)> RegisterAsync(string scopes, bool mastodonClient = false)
        {
            var (app, secret, _) = await Apps.RegisterAsync("App", [Callback], scopes, null, mastodonClient);
            return (app!, secret!);
        }

        public async Task<string> CodeAsync(OAuthApp app, string scopes, string? challenge)
        {
            var (request, _) = await Apps.CheckAsync(app.ClientId, Callback, scopes, "code", challenge, challenge is null ? null : "S256");
            return (await Apps.IssueCodeAsync(request!, User.Id))!;
        }

        public async Task<TokenGrant> GrantAsync(OAuthApp app, string scopes)
        {
            var code = await CodeAsync(app, scopes, Challenge(Verifier));
            return (await Apps.ExchangeCodeAsync(app.ClientId, null, code, Callback, Verifier)).Grant!;
        }

        /// <summary>A request with the access token, as <see cref="AppScopeFilter"/> records it.</summary>
        public async Task UseAsync(TokenGrant grant) => await Apps.TouchAsync((await Apps.FindActiveAsync(grant.AccessToken))!);

        /// <summary>Makes every replaced token one that was replaced before the overlap.</summary>
        public async Task AgeReplacedAsync()
        {
            foreach (var token in await Db.AppTokens.Where(x => x.ReplacedUtc != null).ToListAsync())
            {
                token.ReplacedUtc -= AppAuthorizations.RefreshOverlap * 2;
            }

            await Db.SaveChangesAsync();
        }

        public Task<string> SessionAsync() => Passwords.CreateSessionAsync(Db, User.Id, 7, CancellationToken.None);

        public OAuthController Controller(object? json = null, Dictionary<string, StringValues>? form = null, string? bearer = null, (string Id, string Secret)? basic = null)
        {
            var http = new DefaultHttpContext();
            http.Request.Scheme = "https";
            http.Request.Host = new HostString("photos.example");
            if (json is not null)
            {
                var body = JsonSerializer.SerializeToUtf8Bytes(json);
                http.Request.ContentType = "application/json";
                http.Request.ContentLength = body.Length;
                http.Request.Body = new MemoryStream(body);
            }

            if (form is not null)
            {
                http.Request.ContentType = "application/x-www-form-urlencoded";
                http.Request.Form = new FormCollection(form);
            }

            if (bearer is not null)
            {
                http.Request.Headers.Authorization = $"Bearer {bearer}";
            }

            if (basic is { } credentials)
            {
                http.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.Id}:{credentials.Secret}"));
            }

            return new OAuthController(Apps, Auth, new PublicUrls(Microsoft.Extensions.Options.Options.Create(new FederationOptions { PublicBaseUrl = "https://photos.example" })))
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
        }
    }
}
