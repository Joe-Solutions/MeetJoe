using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MeetJoe.Application.Auth;
using MeetJoe.Application.Common;
using MeetJoe.Contracts;
using MeetJoe.Domain;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace MeetJoe.Api.Auth;

internal static class AuthEndpoints
{
    private const string InvalidCredentials = "The email or password is incorrect.";
    private const string ResetProvider = "MeetJoe";
    private const string ResetTokenName = "PasswordResetPayload";
    private static readonly TimeSpan ResetCodeLifetime = TimeSpan.FromHours(1);
    private const string ResetCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/auth/register", RegisterAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AuthSetup.RateLimitPolicy);

        app.MapPost("/api/auth/forgot-password", ForgotPasswordAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AuthSetup.RateLimitPolicy);

        app.MapPost("/api/auth/reset-password", ResetPasswordAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AuthSetup.RateLimitPolicy);

        app.MapPost(AuthConstants.TokenEndpoint, ExchangeAsync)
            .AllowAnonymous()
            .RequireRateLimiting(AuthSetup.RateLimitPolicy)
            .DisableAntiforgery();
    }

    private static async Task<IResult> RegisterAsync(
        RegisterRequest request, UserManager<User> users, TimeProvider time)
    {
        var user = User.Create(request.Email, request.DisplayName, time.GetUtcNow());
        var result = await users.CreateAsync(user, request.Password ?? string.Empty);
        if (!result.Succeeded)
        {
            // The user name is the email, so Identity reports a taken address twice.
            var messages = result.Errors.Where(e => e.Code != "DuplicateUserName").Select(e => e.Description);
            throw AppException.Validation(string.Join(" ", messages));
        }

        return Results.Created("/api/me", new UserSummaryDto(user.Id, user.DisplayName));
    }

    private static async Task<IResult> ForgotPasswordAsync(
        ForgotPasswordRequest request,
        UserManager<User> users,
        IEmailSender email,
        IOptions<PublicUrlsOptions> urls,
        TimeProvider time)
    {
        // Always the same response so callers cannot probe for registered emails.
        var accepted = Results.Ok(new { message = "If that email is registered, we sent a reset code." });

        var address = request.Email?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(address)) return accepted;

        var user = await users.FindByEmailAsync(address);
        if (user is null) return accepted;

        var identityToken = await users.GeneratePasswordResetTokenAsync(user);
        var code = CreateResetCode();
        var expires = time.GetUtcNow().Add(ResetCodeLifetime).ToUnixTimeSeconds();
        var payload = $"{expires}|{code}|{identityToken}";
        await users.SetAuthenticationTokenAsync(user, ResetProvider, ResetTokenName, payload);

        var (subject, html) = PasswordResetMail.Build(
            code, urls.Value.ResetPasswordDeepLink(user.Email!, code));
        await email.SendAsync(user.Email!, subject, html);
        return accepted;
    }

    private static async Task<IResult> ResetPasswordAsync(
        ResetPasswordRequest request,
        UserManager<User> users,
        TimeProvider time)
    {
        var address = request.Email?.Trim() ?? string.Empty;
        var code = (request.Code ?? string.Empty).Trim().ToUpperInvariant();
        var password = request.NewPassword ?? string.Empty;

        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(code) || string.IsNullOrEmpty(password))
            throw AppException.Validation("Enter your email, reset code, and a new password.");

        if (password.Length < 10)
            throw AppException.Validation("Passwords must be at least 10 characters.");

        var user = await users.FindByEmailAsync(address)
                   ?? throw AppException.Validation("That reset code is invalid or has expired.");

        var payload = await users.GetAuthenticationTokenAsync(user, ResetProvider, ResetTokenName);
        if (payload is null || !TryParseResetPayload(payload, out var expires, out var storedCode, out var identityToken))
            throw AppException.Validation("That reset code is invalid or has expired.");

        if (time.GetUtcNow().ToUnixTimeSeconds() > expires)
        {
            await users.RemoveAuthenticationTokenAsync(user, ResetProvider, ResetTokenName);
            throw AppException.Validation("That reset code is invalid or has expired.");
        }

        if (!FixedTimeEqualsUtf8(storedCode, code))
            throw AppException.Validation("That reset code is invalid or has expired.");

        var result = await users.ResetPasswordAsync(user, identityToken, password);
        if (!result.Succeeded)
        {
            var messages = result.Errors.Select(e => e.Description);
            throw AppException.Validation(string.Join(" ", messages));
        }

        await users.RemoveAuthenticationTokenAsync(user, ResetProvider, ResetTokenName);
        await users.ResetAccessFailedCountAsync(user);
        return Results.Ok(new { message = "Password updated. You can sign in now." });
    }

    private static string CreateResetCode()
    {
        Span<char> chars = stackalloc char[8];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = ResetCodeAlphabet[RandomNumberGenerator.GetInt32(ResetCodeAlphabet.Length)];
        return new string(chars);
    }

    private static bool TryParseResetPayload(
        string payload, out long expiresUnix, out string code, out string identityToken)
    {
        expiresUnix = 0;
        code = string.Empty;
        identityToken = string.Empty;
        var parts = payload.Split('|', 3);
        if (parts.Length != 3) return false;
        if (!long.TryParse(parts[0], out expiresUnix)) return false;
        if (string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[2])) return false;
        code = parts[1];
        identityToken = parts[2];
        return true;
    }

    private static bool FixedTimeEqualsUtf8(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task<IResult> ExchangeAsync(HttpContext http, UserManager<User> users)
    {
        var request = http.GetOpenIddictServerRequest()
                      ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

        if (request.IsPasswordGrantType())
        {
            var user = await users.FindByEmailAsync(request.Username ?? string.Empty);
            if (user is null) return Reject(InvalidCredentials);
            if (await users.IsLockedOutAsync(user))
                return Reject("Too many failed sign-in attempts. Try again in a few minutes.");

            if (!await users.CheckPasswordAsync(user, request.Password ?? string.Empty))
            {
                await users.AccessFailedAsync(user);
                return Reject(InvalidCredentials);
            }

            await users.ResetAccessFailedCountAsync(user);
            return SignIn(user, request.GetScopes());
        }

        if (request.IsRefreshTokenGrantType())
        {
            var result = await http.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            var subject = result.Principal?.GetClaim(Claims.Subject);
            var user = subject is null ? null : await users.FindByIdAsync(subject);
            if (user is null || await users.IsLockedOutAsync(user))
                return Reject("The session is no longer valid. Sign in again.");

            return SignIn(user, result.Principal!.GetScopes());
        }

        return Reject("The specified grant type is not supported.", Errors.UnsupportedGrantType);
    }

    private static IResult SignIn(User user, IEnumerable<string> requestedScopes)
    {
        var identity = new ClaimsIdentity(
            TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);

        identity.SetClaim(Claims.Subject, user.Id.ToString())
            .SetClaim(Claims.Name, user.DisplayName)
            .SetClaim(Claims.Email, user.Email);

        // offline_access is what makes OpenIddict issue a refresh token.
        identity.SetScopes(requestedScopes.Intersect([Scopes.OfflineAccess]));
        identity.SetDestinations(_ => [Destinations.AccessToken]);

        return Results.SignIn(
            new ClaimsPrincipal(identity),
            authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static IResult Reject(string description, string error = Errors.InvalidGrant)
    {
        var properties = new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
        });
        return Results.Forbid(properties, [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
    }
}
