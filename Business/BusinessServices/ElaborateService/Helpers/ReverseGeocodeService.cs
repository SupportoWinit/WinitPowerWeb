using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BingMapsRESTToolkit;
using log4net;

public class Indirizzo
{
    public string Via { get; set; }
    public string Citta { get; set; }
    public string Provincia { get; set; }
    public string CAP { get; set; }
    public string Regione { get; set; }
    public string Paese { get; set; }
}

public class Location
{
    public double Latitudine { get; set; }
    public double Longitudine { get; set; }
}

internal class AddressSearchInfo
{
    public string Original { get; set; }
    public string Street { get; set; }
    public string City { get; set; }
    public string Postcode { get; set; }
}

/// <summary>
/// Stato di un servizio di geocodifica esterno: pausa automatica dopo errori di blocco/quota
/// e intervallo minimo tra due richieste.
/// </summary>
internal class GeocodeProvider
{
    private readonly SemaphoreSlim _turno = new SemaphoreSlim(1, 1);
    private long _sospesoFinoTicks;
    private DateTime _ultimaRichiesta = DateTime.MinValue;

    public GeocodeProvider(string nome, TimeSpan pausaDopoBlocco, TimeSpan intervalloMinimo)
    {
        Nome = nome;
        PausaDopoBlocco = pausaDopoBlocco;
        IntervalloMinimo = intervalloMinimo;
    }

    public string Nome { get; }
    public TimeSpan PausaDopoBlocco { get; }
    public TimeSpan IntervalloMinimo { get; }

    public bool IsSospeso => DateTime.Now.Ticks < Interlocked.Read(ref _sospesoFinoTicks);

    public void Sospendi(TimeSpan durata)
    {
        Interlocked.Exchange(ref _sospesoFinoTicks, DateTime.Now.Add(durata).Ticks);
    }

    /// <summary>Esegue la richiesta rispettando l'intervallo minimo tra una chiamata e l'altra.</summary>
    public async Task<HttpResponseMessage> InviaAsync(HttpClient client, HttpRequestMessage request)
    {
        await _turno.WaitAsync().ConfigureAwait(false);
        try
        {
            TimeSpan attesa = _ultimaRichiesta.Add(IntervalloMinimo) - DateTime.Now;
            if (attesa > TimeSpan.Zero)
                await Task.Delay(attesa).ConfigureAwait(false);

            _ultimaRichiesta = DateTime.Now;
            return await client.SendAsync(request).ConfigureAwait(false);
        }
        finally
        {
            _turno.Release();
        }
    }
}

public class ReverseGeocodeService
{
    private static readonly ILog _log = LogManager.GetLogger(typeof(ReverseGeocodeService));

    private static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    private const int MinimumGeocodeConfidence = 6;

    /// <summary>Soglia di richieste giornaliere OpenCage residue sotto la quale si scrive un avviso a log.</summary>
    private const int OpenCageSogliaAvviso = 100;

    // OpenCage: servizio a quota giornaliera, nessun limite di frequenza oltre a quello del piano
    private static readonly GeocodeProvider OpenCage = new GeocodeProvider("OpenCage", TimeSpan.FromHours(1), TimeSpan.Zero);

    // Photon pubblico (komoot): uso "ragionevole", max ~1 richiesta al secondo; se blocca si attende qualche ora
    private static readonly GeocodeProvider Photon = new GeocodeProvider("Photon", TimeSpan.FromHours(6), TimeSpan.FromSeconds(1));

    private readonly string _apiKey;

    public ReverseGeocodeService(string apiKey)
    {
        _apiKey = apiKey;
    }

    /// <summary>
    /// Esegue una chiamata a un servizio di geocodifica. Ritorna il json della risposta oppure null
    /// (servizio sospeso, errore HTTP, timeout): in caso di blocco/quota il servizio viene sospeso.
    /// </summary>
    /// <param name="descrizione">Testo da riportare a log (non deve contenere la chiave API).</param>
    private static async Task<string> EseguiAsync(GeocodeProvider provider, HttpRequestMessage request, string descrizione)
    {
        if (provider.IsSospeso)
            return null;

        try
        {
            using (request)
            using (var response = await provider.InviaAsync(Client, request).ConfigureAwait(false))
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                    return body;

                int statusCode = (int)response.StatusCode;
                string estratto = body.Length > 500 ? body.Substring(0, 500) : body;

                // 401/403 chiave non valida o bloccata, 402 quota OpenCage esaurita, 410 blocco Photon, 429 troppe richieste
                if (statusCode == 401 || statusCode == 402 || statusCode == 403 || statusCode == 410 || statusCode == 429)
                {
                    provider.Sospendi(provider.PausaDopoBlocco);
                    _log.Error(String.Format("{0} ha risposto HTTP {1} ({2}): servizio sospeso fino alle {3:dd/MM HH:mm}. Risposta: {4}",
                        provider.Nome, statusCode, descrizione, DateTime.Now.Add(provider.PausaDopoBlocco), estratto));
                }
                else
                {
                    _log.Warn(String.Format("{0} ha risposto HTTP {1} ({2}). Risposta: {3}", provider.Nome, statusCode, descrizione, estratto));
                }

                return null;
            }
        }
        catch (Exception ex)
        {
            _log.Warn(String.Format("{0}: chiamata fallita ({1}): {2}", provider.Nome, descrizione, ex.Message));
            return null;
        }
    }

    /// <summary>Segnala a log quando la quota giornaliera di OpenCage sta per esaurirsi.</summary>
    private static void ControllaQuotaOpenCage(JsonElement root)
    {
        if (root.TryGetProperty("rate", out var rate) && rate.TryGetProperty("remaining", out var remaining))
        {
            int residue = remaining.GetInt32();
            if (residue <= OpenCageSogliaAvviso && residue % 10 == 0)
                _log.Warn(String.Format("OpenCage: restano {0} richieste nella quota giornaliera", residue));
        }
    }

    public async Task<Indirizzo> OttieniIndirizzoAsync(double lat, double lon)
    {
        var url = $"https://api.opencagedata.com/geocode/v1/json?q={lat}+{lon}&key={_apiKey}&language=it&no_annotations=1";

        var content = await EseguiAsync(OpenCage, new HttpRequestMessage(HttpMethod.Get, url), $"reverse {lat},{lon}");

        if (content == null)
            return null;

        var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;
        ControllaQuotaOpenCage(root);

        if (!root.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            return null;

        var components = results[0].GetProperty("components");

        string GetProp(params string[] names)
        {
            foreach (var name in names)
            {
                if (components.TryGetProperty(name, out var value))
                    return value.GetString();
            }
            return "";
        }

        return new Indirizzo
        {
            Via = GetProp("road", "footway", "path"),
            Citta = GetProp("city", "town", "village"),
            Provincia = GetProp("state_district", "county"),
            CAP = GetProp("postcode"),
            Regione = GetProp("state"),
            Paese = GetProp("country")
        };
    }

    public async Task<Location> OttieniLocationDaIndirizzoAsync(string indirizzo)
    {
        var addressInfo = ParseAddress(indirizzo);

        foreach (var query in BuildAddressQueries(addressInfo))
        {
            var location = await TryGetLocationFromOpenCageAsync(query, addressInfo);

            if (location != null)
                return location;
        }

        foreach (var query in BuildAddressQueries(addressInfo))
        {
            var location = await TryGetLocationFromPhotonAsync(query, addressInfo);

            if (location != null)
                return location;
        }

        return null;
    }

    private async Task<Location> TryGetLocationFromOpenCageAsync(string indirizzo, AddressSearchInfo addressInfo)
    {
        var url = $"https://api.opencagedata.com/geocode/v1/json?q={Uri.EscapeDataString(indirizzo)}&key={_apiKey}&language=it&limit=5&countrycode=it&no_annotations=1";
        var json = await EseguiAsync(OpenCage, new HttpRequestMessage(HttpMethod.Get, url), $"indirizzo '{indirizzo}'");

        if (json == null)
            return null;

        var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        ControllaQuotaOpenCage(root);

        if (!root.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            return null;

        JsonElement? bestResult = null;
        var bestScore = -1;

        foreach (var result in results.EnumerateArray())
        {
            if (IsIncompatibleResult(result, addressInfo))
                continue;

            var confidence = GetConfidence(result);
            var score = confidence + GetComponentScore(result) + GetAddressMatchScore(result, addressInfo);

            if (score > bestScore)
            {
                bestScore = score;
                bestResult = result;
            }
        }

        if (!bestResult.HasValue || GetConfidence(bestResult.Value) < MinimumGeocodeConfidence)
            return null;

        var geometry = bestResult.Value.GetProperty("geometry");

        return new Location
        {
            Latitudine = geometry.GetProperty("lat").GetDouble(),
            Longitudine = geometry.GetProperty("lng").GetDouble()
        };
    }

    private async Task<Location> TryGetLocationFromPhotonAsync(string indirizzo, AddressSearchInfo addressInfo)
    {
        var url = $"https://photon.komoot.io/api/?limit=5&q={Uri.EscapeDataString(indirizzo)}";
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("PowerWeb/1.0");

        var json = await EseguiAsync(Photon, request, $"indirizzo '{indirizzo}'");

        if (json == null)
            return null;

        var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("features", out var features) || features.GetArrayLength() == 0)
            return null;

        JsonElement? bestFeature = null;
        var bestScore = -1;

        foreach (var feature in features.EnumerateArray())
        {
            if (IsIncompatiblePhotonResult(feature, addressInfo))
                continue;

            var score = GetPhotonMatchScore(feature, addressInfo);
            if (score > bestScore)
            {
                bestScore = score;
                bestFeature = feature;
            }
        }

        if (!bestFeature.HasValue || bestScore < 6)
            return null;

        var coordinates = bestFeature.Value.GetProperty("geometry").GetProperty("coordinates");

        return new Location
        {
            Longitudine = coordinates[0].GetDouble(),
            Latitudine = coordinates[1].GetDouble()
        };
    }

    private static AddressSearchInfo ParseAddress(string indirizzo)
    {
        if (String.IsNullOrWhiteSpace(indirizzo))
            return new AddressSearchInfo();

        var parts = indirizzo.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(part => part.Trim()).ToArray();
        var capMatch = Regex.Match(indirizzo, @"\b\d{5}\b");
        var street = parts.Length > 0 ? parts[0] : indirizzo;
        var houseNumber = GetHouseNumberAfterPostcode(parts, capMatch.Success ? capMatch.Value : String.Empty);

        if (!String.IsNullOrWhiteSpace(houseNumber) && !Regex.IsMatch(street, @"\b" + Regex.Escape(houseNumber) + @"\b"))
            street = String.Format("{0} {1}", street, houseNumber);

        var info = new AddressSearchInfo
        {
            Original = indirizzo,
            Street = street,
            City = GetCityFromAddressParts(parts, capMatch.Success ? capMatch.Value : String.Empty),
            Postcode = capMatch.Success ? capMatch.Value : String.Empty
        };

        return info;
    }

    private static IEnumerable<string> BuildAddressQueries(AddressSearchInfo addressInfo)
    {
        if (addressInfo == null || String.IsNullOrWhiteSpace(addressInfo.Original))
            yield break;

        var normalized = NormalizeAddress(addressInfo.Original);
        var expanded = ExpandItalianStreetAbbreviations(normalized);
        var expandedWithoutRepeatedLetters = NormalizeRepeatedLetters(expanded);
        var withoutStreetWords = RemoveStreetWords(expanded);
        var expandedStreet = ExpandItalianStreetAbbreviations(NormalizeAddress(addressInfo.Street));
        var expandedStreetWithoutRepeatedLetters = NormalizeRepeatedLetters(expandedStreet);
        var streetWithoutArticles = RemoveItalianArticles(expandedStreet);
        var streetWithoutInitials = RemoveSingleLetterInitials(streetWithoutArticles);
        var streetWithoutGivenNames = RemoveCommonItalianGivenNames(streetWithoutInitials);
        var streetWithoutHouseNumber = RemoveHouseNumbers(streetWithoutGivenNames);
        var streetWithoutRepeatedLetters = NormalizeRepeatedLetters(streetWithoutGivenNames);
        var streetWithoutRepeatedLettersAndHouseNumber = RemoveHouseNumbers(streetWithoutRepeatedLetters);
        var cityAndPostcode = String.Join(" ", new[] { addressInfo.Postcode, addressInfo.City }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedStructured = String.Join(", ", new[] { expandedStreet, cityAndPostcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedStructuredWithoutRepeatedLetters = String.Join(", ", new[] { expandedStreetWithoutRepeatedLetters, cityAndPostcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedStructuredWithoutArticles = String.Join(", ", new[] { streetWithoutArticles, cityAndPostcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedStructuredWithoutInitials = String.Join(", ", new[] { streetWithoutInitials, cityAndPostcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedStructuredWithoutGivenNames = String.Join(", ", new[] { streetWithoutGivenNames, cityAndPostcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedStructuredWithoutHouseNumber = String.Join(", ", new[] { streetWithoutHouseNumber, cityAndPostcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedStructuredWithoutRepeatedLettersAndHouseNumber = String.Join(", ", new[] { streetWithoutRepeatedLettersAndHouseNumber, cityAndPostcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var postcodeOnlyStructured = String.Join(", ", new[] { expandedStreet, addressInfo.Postcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var postcodeOnlyStructuredWithoutHouseNumber = String.Join(", ", new[] { streetWithoutHouseNumber, addressInfo.Postcode, "Italia" }.Where(value => !String.IsNullOrWhiteSpace(value)));
        var expandedWithoutArticles = RemoveItalianArticles(expanded);
        var expandedWithoutInitials = RemoveSingleLetterInitials(expandedWithoutArticles);
        var expandedWithoutGivenNames = RemoveCommonItalianGivenNames(expandedWithoutInitials);
        var expandedWithoutRepeatedGivenNames = NormalizeRepeatedLetters(expandedWithoutGivenNames);
        var streetOnlyWithoutArticles = RemoveItalianArticles(withoutStreetWords);
        var streetOnlyWithoutInitials = RemoveSingleLetterInitials(streetOnlyWithoutArticles);
        var streetOnlyWithoutGivenNames = RemoveCommonItalianGivenNames(streetOnlyWithoutInitials);
        var streetOnlyWithoutRepeatedGivenNames = NormalizeRepeatedLetters(streetOnlyWithoutGivenNames);

        foreach (var query in new[]
        {
            expandedStructured,
            expandedStructuredWithoutRepeatedLetters,
            expandedStructuredWithoutArticles,
            expandedStructuredWithoutInitials,
            expandedStructuredWithoutGivenNames,
            expandedStructuredWithoutHouseNumber,
            expandedStructuredWithoutRepeatedLettersAndHouseNumber,
            postcodeOnlyStructured,
            postcodeOnlyStructuredWithoutHouseNumber,
            addressInfo.Original,
            normalized,
            expanded,
            expandedWithoutRepeatedLetters,
            expandedWithoutArticles,
            expandedWithoutInitials,
            expandedWithoutGivenNames,
            expandedWithoutRepeatedGivenNames,
            RemoveHouseNumbers(expandedWithoutGivenNames),
            RemoveHouseNumbers(expandedWithoutRepeatedGivenNames),
            withoutStreetWords,
            streetOnlyWithoutArticles,
            streetOnlyWithoutInitials,
            streetOnlyWithoutGivenNames,
            streetOnlyWithoutRepeatedGivenNames,
            RemoveHouseNumbers(streetOnlyWithoutGivenNames),
            RemoveHouseNumbers(streetOnlyWithoutRepeatedGivenNames)
        }.Where(q => !String.IsNullOrWhiteSpace(q)).Distinct())
            yield return query;
    }

    private static string GetHouseNumberAfterPostcode(string[] parts, string postcode)
    {
        if (parts == null || String.IsNullOrWhiteSpace(postcode))
            return String.Empty;

        foreach (var part in parts.Skip(1))
        {
            var match = Regex.Match(part, @"\b" + Regex.Escape(postcode) + @"\s+(\d+[a-zA-Z]?(?:\s*[-/]\s*(?:\d+[a-zA-Z]?|[a-zA-Z]))?)\b");
            if (match.Success)
                return match.Groups[1].Value;
        }

        return String.Empty;
    }

    private static string GetCityFromAddressParts(string[] parts, string postcode)
    {
        if (parts == null || parts.Length < 2)
            return String.Empty;

        foreach (var part in parts.Skip(1))
        {
            var normalizedPart = NormalizeAddress(part);

            if (IsCountryName(normalizedPart))
                continue;

            if (!String.IsNullOrWhiteSpace(postcode) && normalizedPart.Contains(postcode))
            {
                var city = Regex.Replace(part, @"\b" + Regex.Escape(postcode) + @"\b", String.Empty).Trim();
                if (!String.IsNullOrWhiteSpace(city) && !IsHouseNumber(city))
                    return city;

                continue;
            }

            if (!Regex.IsMatch(part, @"^\d{5}$"))
                return part;
        }

        return String.Empty;
    }

    private static string NormalizeAddress(string address)
    {
        var normalized = address.ToLowerInvariant();
        normalized = normalized.Replace(",", " ");
        normalized = normalized.Replace(".", " ");
        normalized = normalized.Replace("/", " ");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();

        return normalized;
    }

    private static string ExpandItalianStreetAbbreviations(string address)
    {
        var replacements = new Dictionary<string, string>
        {
            { @"\bv\b", "via" },
            { @"\bvle\b", "viale" },
            { @"\bcso\b", "corso" },
            { @"\bpza\b", "piazza" },
            { @"\bpzza\b", "piazza" },
            { @"\blgo\b", "largo" },
            { @"\bfraz\b", "frazione" },
            { @"\bloc\b", "localita" },
            { @"\bsnc\b", "senza numero civico" }
        };

        var expanded = address;
        foreach (var replacement in replacements)
            expanded = Regex.Replace(expanded, replacement.Key, replacement.Value, RegexOptions.IgnoreCase);

        expanded = Regex.Replace(expanded, @"\bs\s+maria\b", "santa maria", RegexOptions.IgnoreCase);
        expanded = Regex.Replace(expanded, @"\bs\s+([aeiou]\w*)", "sant'$1", RegexOptions.IgnoreCase);
        expanded = Regex.Replace(expanded, @"\bs\s+([bcdfghlmnpqrstvwxyz]\w*)", "san $1", RegexOptions.IgnoreCase);

        return Regex.Replace(expanded, @"\s+", " ").Trim();
    }

    private static string RemoveStreetWords(string address)
    {
        var value = Regex.Replace(address, @"\b(via|viale|corso|piazza|piazzale|largo|localita|frazione)\b", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static string RemoveItalianArticles(string address)
    {
        var value = Regex.Replace(address, @"\b(del|dello|della|dei|degli|delle|di|da|dal|dalla|dai|dagli|alle|alla|al|ai|agli|il|lo|la|i|gli|le)\b", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static string RemoveSingleLetterInitials(string address)
    {
        var value = Regex.Replace(address, @"\b[a-zA-Z]\b", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static string RemoveCommonItalianGivenNames(string address)
    {
        var value = Regex.Replace(address, @"\b(antonio|angelo|anna|aldo|andrea|carlo|cesare|dante|enrico|francesco|franco|giacomo|giorgio|giovanni|giuseppe|guglielmo|leonardo|luigi|maria|marco|mario|paolo|pietro|roberto|stefano|vittorio)\b", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static string RemoveHouseNumbers(string address)
    {
        var value = Regex.Replace(address, @"\b\d+[a-zA-Z]?(?:\s*[-/]\s*(?:\d+[a-zA-Z]?|[a-zA-Z]))?\b", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(value, @"\s+", " ").Trim();
    }

    private static bool IsHouseNumber(string value)
    {
        return !String.IsNullOrWhiteSpace(value) && Regex.IsMatch(value.Trim(), @"^\d+[a-zA-Z]?(?:\s*[-/]\s*(?:\d+[a-zA-Z]?|[a-zA-Z]))?$");
    }

    private static string NormalizeRepeatedLetters(string address)
    {
        return String.IsNullOrWhiteSpace(address) ? String.Empty : Regex.Replace(address, @"([a-zA-Z])\1{2,}", "$1$1", RegexOptions.IgnoreCase);
    }

    private static bool IsCountryName(string value)
    {
        return value == "italia" || value == "italy";
    }

    private static int GetConfidence(JsonElement result)
    {
        if (result.TryGetProperty("confidence", out var confidence) && confidence.ValueKind == JsonValueKind.Number)
            return confidence.GetInt32();

        return 0;
    }

    private static int GetComponentScore(JsonElement result)
    {
        if (!result.TryGetProperty("components", out var components))
            return 0;

        var score = 0;

        if (HasAnyComponent(components, "road", "pedestrian", "footway", "path"))
            score += 2;
        if (HasAnyComponent(components, "house_number"))
            score += 2;
        if (HasAnyComponent(components, "postcode"))
            score += 1;
        if (HasAnyComponent(components, "city", "town", "village", "municipality"))
            score += 1;

        return score;
    }

    private static bool IsIncompatibleResult(JsonElement result, AddressSearchInfo addressInfo)
    {
        if (addressInfo == null || !result.TryGetProperty("components", out var components))
            return false;

        var resultPostcode = GetComponentValue(components, "postcode");
        if (!String.IsNullOrWhiteSpace(addressInfo.Postcode) && !String.IsNullOrWhiteSpace(resultPostcode) && resultPostcode != addressInfo.Postcode && !HasNearbyPostcodeAndMatchingStreet(components, addressInfo, resultPostcode))
            return true;

        var resultCity = GetComponentValue(components, "city", "town", "village", "municipality");
        if (!String.IsNullOrWhiteSpace(addressInfo.City) && !String.IsNullOrWhiteSpace(resultCity) && NormalizeAddress(resultCity) != NormalizeAddress(addressInfo.City) && !HasNearbyPostcodeAndMatchingStreet(components, addressInfo, resultPostcode))
            return true;

        if (HasStreetInRequest(addressInfo) && !HasAnyComponent(components, "road", "pedestrian", "footway", "path"))
            return true;

        if (!String.IsNullOrWhiteSpace(addressInfo.City) && String.IsNullOrWhiteSpace(resultCity) && !HasAnyComponent(components, "road", "pedestrian", "footway", "path"))
            return true;

        return false;
    }

    private static int GetAddressMatchScore(JsonElement result, AddressSearchInfo addressInfo)
    {
        if (addressInfo == null || !result.TryGetProperty("components", out var components))
            return 0;

        var score = 0;
        var resultPostcode = GetComponentValue(components, "postcode");
        var resultCity = GetComponentValue(components, "city", "town", "village", "municipality");

        if (!String.IsNullOrWhiteSpace(addressInfo.Postcode))
            score += resultPostcode == addressInfo.Postcode ? 8 : HasNearbyPostcodeAndMatchingStreet(components, addressInfo, resultPostcode) ? 2 : -8;

        if (!String.IsNullOrWhiteSpace(addressInfo.City))
            score += NormalizeAddress(resultCity) == NormalizeAddress(addressInfo.City) ? 8 : -8;

        return score;
    }

    private static bool HasAnyComponent(JsonElement components, params string[] names)
    {
        foreach (var name in names)
            if (components.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null && !String.IsNullOrWhiteSpace(value.GetString()))
                return true;

        return false;
    }

    private static bool HasStreetInRequest(AddressSearchInfo addressInfo)
    {
        if (addressInfo == null || String.IsNullOrWhiteSpace(addressInfo.Street))
            return false;

        var street = RemoveStreetWords(RemoveItalianArticles(ExpandItalianStreetAbbreviations(NormalizeAddress(addressInfo.Street))));
        return !String.IsNullOrWhiteSpace(street);
    }

    private static bool HasNearbyPostcodeAndMatchingStreet(JsonElement components, AddressSearchInfo addressInfo, string resultPostcode)
    {
        return !String.IsNullOrWhiteSpace(resultPostcode)
               && HaveSamePostcodeArea(addressInfo.Postcode, resultPostcode)
               && HasRequestedStreetNameInComponents(components, addressInfo);
    }

    private static bool HaveSamePostcodeArea(string requestedPostcode, string resultPostcode)
    {
        return !String.IsNullOrWhiteSpace(requestedPostcode)
               && !String.IsNullOrWhiteSpace(resultPostcode)
               && requestedPostcode.Length >= 3
               && resultPostcode.Length >= 3
               && requestedPostcode.Substring(0, 3) == resultPostcode.Substring(0, 3);
    }

    private static bool HasRequestedStreetNameInComponents(JsonElement components, AddressSearchInfo addressInfo)
    {
        var requestedStreet = NormalizeRequestedStreet(addressInfo);
        if (String.IsNullOrWhiteSpace(requestedStreet))
            return false;

        var resultStreet = NormalizeAddress(GetComponentValue(components, "road", "pedestrian", "footway", "path"));
        return ContainsRequestedStreetTokens(resultStreet, requestedStreet);
    }

    private static string GetComponentValue(JsonElement components, params string[] names)
    {
        foreach (var name in names)
            if (components.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
                return value.GetString();

        return String.Empty;
    }

    private static bool IsIncompatiblePhotonResult(JsonElement feature, AddressSearchInfo addressInfo)
    {
        if (addressInfo == null || !feature.TryGetProperty("properties", out var properties))
            return true;

        var postcode = GetPhotonProperty(properties, "postcode");
        if (!String.IsNullOrWhiteSpace(addressInfo.Postcode) && !String.IsNullOrWhiteSpace(postcode) && postcode != addressInfo.Postcode)
            return true;

        var city = GetPhotonProperty(properties, "city");
        if (!String.IsNullOrWhiteSpace(addressInfo.City) && !String.IsNullOrWhiteSpace(city) && NormalizeAddress(city) != NormalizeAddress(addressInfo.City))
            return true;

        return !HasRequestedStreetName(properties, addressInfo);
    }

    private static int GetPhotonMatchScore(JsonElement feature, AddressSearchInfo addressInfo)
    {
        var properties = feature.GetProperty("properties");
        var score = 0;

        if (GetPhotonProperty(properties, "postcode") == addressInfo.Postcode)
            score += 3;

        if (!String.IsNullOrWhiteSpace(addressInfo.City) && NormalizeAddress(GetPhotonProperty(properties, "city")) == NormalizeAddress(addressInfo.City))
            score += 3;

        if (HasRequestedStreetName(properties, addressInfo))
            score += 6;

        return score;
    }

    private static bool HasRequestedStreetName(JsonElement properties, AddressSearchInfo addressInfo)
    {
        var requestedStreet = NormalizeRequestedStreet(addressInfo);
        if (String.IsNullOrWhiteSpace(requestedStreet))
            return false;

        var resultStreet = NormalizeAddress(String.Join(" ", new[] { GetPhotonProperty(properties, "name"), GetPhotonProperty(properties, "street") }.Where(value => !String.IsNullOrWhiteSpace(value))));
        return ContainsRequestedStreetTokens(resultStreet, requestedStreet);
    }

    private static string NormalizeRequestedStreet(AddressSearchInfo addressInfo)
    {
        return addressInfo == null ? String.Empty : NormalizeRepeatedLetters(RemoveHouseNumbers(RemoveStreetWords(RemoveItalianArticles(ExpandItalianStreetAbbreviations(NormalizeAddress(addressInfo.Street))))));
    }

    private static bool ContainsRequestedStreetTokens(string resultStreet, string requestedStreet)
    {
        var requestedTokens = requestedStreet.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Where(token => token.Length > 2).ToArray();

        return requestedTokens.Any() && requestedTokens.All(token => resultStreet.Contains(token));
    }

    private static string GetPhotonProperty(JsonElement properties, string name)
    {
        if (properties.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
            return value.GetString();

        return String.Empty;
    }

}
