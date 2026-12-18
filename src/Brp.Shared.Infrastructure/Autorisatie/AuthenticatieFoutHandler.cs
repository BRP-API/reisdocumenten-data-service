using Brp.Shared.Infrastructure.Logging;
using Microsoft.AspNetCore.Http;
using System.Net.Sockets;

namespace Brp.Shared.Infrastructure.Autorisatie;

public static class AuthenticatieFoutHandler
{
    /// <summary>
    /// Sleutel in HttpContext.Items die aangeeft dat de IdP niet beschikbaar was tijdens de authenticatie.
    /// </summary>
    public const string IdpNietBeschikbaar = "idp.niet-beschikbaar";

    /// <summary>
    /// Neemt de reden waarom de authenticatie is mislukt op als melding in de requestlog.
    /// Kon de configuratie of de signing keys van de IdP niet worden opgehaald, dan wordt dat in de HttpContext vastgelegd,
    /// zodat de API een 503 teruggeeft in plaats van een 401: de consumer heeft dan niets fout gedaan.
    /// </summary>
    public static void HandleAuthenticationFailed(HttpContext httpContext, Exception exception, string? authority)
    {
        if (IsIdpNietBeschikbaar(exception))
        {
            httpContext.Items[IdpNietBeschikbaar] = true;
            httpContext.AddMeldingNietBeschikbaar(exception.Message, "idp", authority);
            return;
        }

        httpContext.AddMelding(MeldingHelpers.EersteRegel(exception.Message));
    }

    public static bool IsIdpNietBeschikbaarVoor(this HttpContext httpContext) =>
        httpContext.Items[IdpNietBeschikbaar] is true;

    // IDX20803: Unable to obtain configuration from: '...'. Microsoft.IdentityModel gooit deze als de
    // OpenID Connect configuratie (en daarmee de signing keys) van de IdP niet kan worden opgehaald.
    private static bool IsIdpNietBeschikbaar(Exception exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is HttpRequestException or SocketException or IOException or TaskCanceledException ||
                e.Message.StartsWith("IDX20803", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
