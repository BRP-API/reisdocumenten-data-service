using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;

namespace Brp.Shared.Infrastructure.Logging;

/// <summary>
/// Een melding die tijdens het verwerken van een request ontstaat. Meldingen worden niet als eigen logregel geschreven,
/// maar komen in 'metadata.meldingen' van de requestlog.
/// </summary>
public class Melding
{
    [JsonProperty("melding")]
    public required string Tekst { get; init; }
}

public static class MeldingHelpers
{
    public static void AddMelding(this HttpContext httpContext, string tekst)
    {
        if (httpContext.Items[LogConstants.Meldingen] is not List<Melding> meldingen)
        {
            meldingen = [];
            httpContext.Items[LogConstants.Meldingen] = meldingen;
        }

        meldingen.Add(new Melding { Tekst = tekst });
    }

    /// <summary>
    /// Voegt een melding toe over een afhankelijkheid (downstream api, database, IdP) die niet beschikbaar is.
    /// De melding noemt altijd de afhankelijkheid, ook als de oorzaak dat niet doet.
    /// </summary>
    public static void AddMeldingNietBeschikbaar(this HttpContext httpContext, string oorzaak, string soort, string? naam)
    {
        var tekst = EersteRegel(oorzaak);
        if (!string.IsNullOrWhiteSpace(naam) && !tekst.Contains(naam, StringComparison.OrdinalIgnoreCase))
        {
            tekst = $"{tekst} ({soort}: {naam})";
        }

        httpContext.AddMelding(tekst);
    }

    /// <summary>
    /// Exceptions bevatten soms de volledige stacktrace in het bericht; de eerste regel bevat de oorzaak.
    /// </summary>
    public static string EersteRegel(string tekst) => tekst.Split('\n', 2)[0].TrimEnd();
}
