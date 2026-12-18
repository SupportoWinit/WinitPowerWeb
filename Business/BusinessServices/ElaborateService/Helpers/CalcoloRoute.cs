using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Threading;
using log4net;

public class CalcoloRoute
{
    public double DistanzaKm { get; set; }
    public double DurataMinuti { get; set; }

    /// <summary>
    /// true quando il servizio non ha risposto (quota esaurita, errore, timeout) e i valori sono una stima
    /// in linea d'aria: il viaggio li può usare ma non vanno salvati in Tab_Dist, così al prossimo
    /// calcolo riuscito la distanza viene ricalcolata. Con Stimato = false uno 0 è una distanza reale.
    /// </summary>
    public bool Stimato { get; set; }
}

public class CalcoloPercorsoService
{
    private static readonly ILog _log = LogManager.GetLogger(typeof(CalcoloPercorsoService));

    // api.openrouteservice.org è stato dismesso il 24/11/2026 (HTTP 410): stesso servizio e stessa chiave sul nuovo host HeiGIT
    private const string Url = "https://api.heigit.org/openrouteservice/v2/directions/driving-car/json";

    /// <summary>Rapporto medio tra percorso stradale e distanza in linea d'aria usato per la stima.</summary>
    private const double CoefficienteStradale = 1.3;

    /// <summary>Velocità media (km/h) usata per stimare la durata.</summary>
    private const double VelocitaMediaKmH = 50;

    /// <summary>Per quanto tempo non si chiama più il servizio dopo una risposta di quota esaurita / chiave non valida.</summary>
    private static readonly TimeSpan PausaDopoQuota = TimeSpan.FromHours(1);

    /// <summary>Ticks fino ai quali il servizio è considerato non disponibile.</summary>
    private static long _servizioSospesoFinoTicks;

    private static readonly HttpClient _client = CreaClient();

    private const string ApiKey = "eyJvcmciOiI1YjNjZTM1OTc4NTExMTAwMDFjZjYyNDgiLCJpZCI6IjJmZjdhYWQ5MTI4MzRjODlhZDViYTI3Njc2MGFiMWEwIiwiaCI6Im11cm11cjY0In0=";

    private static HttpClient CreaClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        return client;
    }

    /// <summary>
    /// Calcola distanza e durata stradale tra due punti.
    /// Se il servizio non risponde correttamente ritorna una stima con <see cref="CalcoloRoute.Stimato"/> = true;
    /// uno 0 con Stimato = false è invece una distanza reale (stesso punto o percorso nullo).
    /// </summary>
    public async Task<CalcoloRoute> CalcolaPercorsoAsync(double lat1, double lon1, double lat2, double lon2)
    {
        // stesso punto: la distanza è realmente zero, non serve chiamare il servizio
        if (lat1 == lat2 && lon1 == lon2)
            return new CalcoloRoute();

        // servizio sospeso dopo una quota esaurita: si usa direttamente la stima
        if (DateTime.Now.Ticks < Interlocked.Read(ref _servizioSospesoFinoTicks))
            return Stima(lat1, lon1, lat2, lon2);

        try
        {
            var requestBody = new
            {
                coordinates = new List<List<double>>
                {
                    new List<double> { lon1, lat1 },
                    new List<double> { lon2, lat2 }
                }
            };

            using (var content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json"))
            using (var response = await _client.PostAsync(Url, content).ConfigureAwait(false))
            {
                var responseString = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    int statusCode = (int)response.StatusCode;

                    // 429 = quota/limite superato, 401/403 = chiave non valida o disabilitata: inutile riprovare subito
                    if (statusCode == 429 || statusCode == 401 || statusCode == 403)
                    {
                        Interlocked.Exchange(ref _servizioSospesoFinoTicks, DateTime.Now.Add(PausaDopoQuota).Ticks);
                        _log.Error(String.Format("OpenRouteService non disponibile (HTTP {0}), calcolo sospeso fino alle {1:HH:mm}: si usano distanze stimate. Risposta: {2}",
                            statusCode, DateTime.Now.Add(PausaDopoQuota), responseString));
                    }
                    else
                    {
                        _log.Warn(String.Format("OpenRouteService ha risposto HTTP {0} per ({1},{2}) -> ({3},{4}): si usa una distanza stimata. Risposta: {5}",
                            statusCode, lat1, lon1, lat2, lon2, responseString));
                    }

                    return Stima(lat1, lon1, lat2, lon2);
                }

                using (var document = JsonDocument.Parse(responseString))
                {
                    JsonElement summary = document.RootElement.GetProperty("routes")[0].GetProperty("summary");

                    // ORS omette distance/duration quando valgono 0: in quel caso la distanza è realmente nulla
                    double distanza = summary.TryGetProperty("distance", out JsonElement dist) ? dist.GetDouble() : 0;
                    double durata = summary.TryGetProperty("duration", out JsonElement dur) ? dur.GetDouble() : 0;

                    return new CalcoloRoute
                    {
                        DistanzaKm = distanza / 1000.0,
                        DurataMinuti = durata / 60
                    };
                }
            }
        }
        catch (Exception ex)
        {
            // timeout, rete non disponibile, risposta non interpretabile
            _log.Warn(String.Format("Calcolo percorso fallito per ({0},{1}) -> ({2},{3}): si usa una distanza stimata. Errore: {4}",
                lat1, lon1, lat2, lon2, ex.Message));

            return Stima(lat1, lon1, lat2, lon2);
        }
    }

    /// <summary>
    /// Stima di backup: distanza in linea d'aria (Haversine) per un coefficiente stradale, durata a velocità media.
    /// </summary>
    private static CalcoloRoute Stima(double lat1, double lon1, double lat2, double lon2)
    {
        const double raggioTerraKm = 6371.0;

        double dLat = (lat2 - lat1) * Math.PI / 180.0;
        double dLon = (lon2 - lon1) * Math.PI / 180.0;
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                   Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                   Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        double lineaAriaKm = raggioTerraKm * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));

        double distanzaKm = lineaAriaKm * CoefficienteStradale;

        return new CalcoloRoute
        {
            DistanzaKm = distanzaKm,
            DurataMinuti = distanzaKm / VelocitaMediaKmH * 60,
            Stimato = true
        };
    }
}