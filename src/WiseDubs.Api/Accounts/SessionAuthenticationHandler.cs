using System.Text.Encodings.Web;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace WiseDubs.Api.Accounts;

public sealed class SessionAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly AccountStore store;

    public SessionAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder, AccountStore store)
        : base(options, logger, encoder)
    {
        this.store = store;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Tokens.TryRead(Request, out var token))
        {
            return AuthenticateResult.NoResult();
        }

        var account = await store.AuthenticateAsync(Tokens.Hash(token), Context.RequestAborted);
        if (account is null)
        {
            return AuthenticateResult.NoResult();
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, account.Id.ToString()),
            new(ClaimTypes.Name, account.DisplayName)
        };
        if (account.Role == "Administrator")
        {
            claims.Add(new Claim(ClaimTypes.Role, account.Role));
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}
