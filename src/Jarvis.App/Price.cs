using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jarvis.App;

// v4.6.1 — price questions answered with real market data, never a URL.
// Bug: "what is the gold price" missed every price route, went to the
// small local brain, which replied tool JSON open_url (Bing) and it
// leaked into chat with a confidence line. Now price intent is parsed
// locally first and answered from Stooq / CoinGecko / Frankfurter.
public sealed record PriceAsk(string Kind, string Key, string Label);

public static class PriceIntent
{
    static readonly Dictionary<string, (string id, string label)> Crypto = new()
    {
        ["bitcoin"] = ("bitcoin", "Bitcoin (BTC)"), ["btc"] = ("bitcoin", "Bitcoin (BTC)"),
        ["ethereum"] = ("ethereum", "Ethereum (ETH)"), ["eth"] = ("ethereum", "Ethereum (ETH)"),
        ["dogecoin"] = ("dogecoin", "Dogecoin (DOGE)"), ["doge"] = ("dogecoin", "Dogecoin (DOGE)"),
        ["solana"] = ("solana", "Solana (SOL)"), ["sol"] = ("solana", "Solana (SOL)"),
        ["xrp"] = ("ripple", "XRP"), ["ripple"] = ("ripple", "XRP"),
    };
    static readonly Dictionary<string, string> Currency = new()
    {
        ["dollar"] = "USD", ["usd"] = "USD", ["euro"] = "EUR", ["eur"] = "EUR",
        ["pound"] = "GBP", ["gbp"] = "GBP", ["yen"] = "JPY", ["jpy"] = "JPY",
        ["taka"] = "BDT", ["bdt"] = "BDT", ["dirham"] = "AED", ["aed"] = "AED",
    };

    public static PriceAsk? Parse(string q)
    {
        string t = Regex.Replace(Fuzzy.Fix(q.Trim().ToLowerInvariant()), @"\s+", " ")
            .TrimEnd('.', '!', '?').Trim();
        t = Regex.Replace(t, @"^(jarvis[, ]+|please |tell me |check )", "");
        // currency conversion: "usd to inr", "1 dollar in rupees"
        var m = Regex.Match(t, @"^(?:1\s+)?(dollar|usd|euro|eur|pound|gbp|yen|jpy|taka|bdt|dirham|aed)\s+(?:to|in|into)\s+(inr|rupees?|rs)$");
        if (m.Success) return new PriceAsk("currency", Currency[m.Groups[1].Value], m.Groups[1].Value);
        var hm = Regex.Match(t, @"^how much (?:is|does) (?:a |an |the )?(.+?)(?: cost)?$");
        if (hm.Success && hm.Groups[1].Value.Length is >= 2 and <= 60 &&
            !hm.Groups[1].Value.Contains("attack"))
        {
            string item = hm.Groups[1].Value.Trim();
            if (item is "gold" or "sona") return new PriceAsk("gold", "xauusd", "Gold");
            if (Crypto.TryGetValue(item, out var hc)) return new PriceAsk("crypto", hc.id, hc.label);
            return new PriceAsk("web", item, item);
        }
        var cm = Regex.Match(t, @"^(?:cost of|rate of) (.+)$");
        if (cm.Success && cm.Groups[1].Value.Length is >= 2 and <= 60)
            return new PriceAsk("web", cm.Groups[1].Value.Trim(), cm.Groups[1].Value.Trim());
        // strip question wrappers: what is / what's / tell me the ... price
        string core = Regex.Replace(t,
            @"^(what is|what's|whats|how much is|how much|tell me|give me|check|show me|current|today'?s)\s+", "");
        core = Regex.Replace(core, @"^(the|a|an)\s+", "");
        core = Regex.Replace(core, @"\s+(today|now|right now|in india|in inr|in rupees)$", "");
        // "<thing> price" / "price of <thing>" / "<thing> rate"
        string? thing = null;
        m = Regex.Match(core, @"^(.+?)\s+(price|rate)$");
        if (m.Success) thing = m.Groups[1].Value.Trim();
        m = Regex.Match(core, @"^(?:price|rate) of (.+)$");
        if (m.Success) thing = m.Groups[1].Value.Trim();
        m = Regex.Match(core, @"^(?:price|quote) ([a-z0-9.\-]+)$");
        if (m.Success) thing = m.Groups[1].Value.Trim();
        if (thing == null) return null;
        thing = Regex.Replace(thing, @"^(the|a|an|current|today'?s)\s+", "").Trim();
        if (thing is "gold" or "sona") return new PriceAsk("gold", "xauusd", "Gold");
        if (thing is "silver" or "chandi" or "chandi price") return new PriceAsk("silver", "xagusd", "Silver");
        if (Crypto.TryGetValue(thing, out var c)) return new PriceAsk("crypto", c.id, c.label);
        if (Currency.TryGetValue(thing, out var cur)) return new PriceAsk("currency", cur, thing);
        // share/stock: "aapl share", "reliance.ns stock", plain ticker
        string sym = Regex.Replace(thing, @"\s+(share|stock|shares)$", "").Trim();
        if (Regex.IsMatch(sym, @"^[a-z][a-z0-9.\-]{0,14}$") &&
            (thing != sym || sym.Contains('.') || sym.Length <= 5))
            return new PriceAsk("stock", sym.ToUpperInvariant(), sym.ToUpperInvariant());
        // v4.7 any item: "iphone 15 price", "price of a gaming laptop",
        // "how much is a ps5" -> web price answer (never tool JSON/URL).
        if (thing.Length is >= 2 and <= 60 &&
            !Regex.IsMatch(thing, @"^(xss|sql|phishing|gravity|python|java|love|life)$"))
            return new PriceAsk("web", thing, thing);
        return null;
    }
}

public static class PriceAnswer
{
    static readonly HttpClient Http = SsrfGuard.PinnedClient(15, allowRedirect: true);

    static async Task<double?> UsdInrAsync(CancellationToken ct)
    {
        try
        {
            string json = await Http.GetStringAsync(
                "https://api.frankfurter.app/latest?from=USD&to=INR", ct);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("rates").GetProperty("INR").GetDouble();
        }
        catch { return null; }
    }

    public static async Task<string> AnswerAsync(PriceAsk ask, CancellationToken ct = default)
    {
        try
        {
            if (ask.Kind is "gold" or "silver")
            {
                var quote = await MarketData.QuoteRawAsync(ask.Key, ask.Label, ct);
                if (quote == null) return await WebFallbackAsync(ask, ct);
                double? usdInr = await UsdInrAsync(ct);
                string inr = usdInr is double fx
                    ? $"\nIndia approx: ₹{quote.Price * fx / 31.1035:N0} per gram, " +
                      $"₹{quote.Price * fx / 31.1035 * 10:N0} per 10 gram (1 USD = ₹{fx:N2}). " +
                      "Local jeweller rate may differ (making charge/tax extra)."
                    : "";
                return $"{ask.Label} price: ${quote.Price:N2} per troy ounce, Sir " +
                       $"({quote.Source}, {quote.When}).{inr}";
            }
            if (ask.Kind == "crypto")
            {
                string json = await Http.GetStringAsync(
                    $"https://api.coingecko.com/api/v3/simple/price?ids={ask.Key}&vs_currencies=usd,inr", ct);
                using var doc = JsonDocument.Parse(json);
                var el = doc.RootElement.GetProperty(ask.Key);
                double usd = el.GetProperty("usd").GetDouble();
                double inr = el.GetProperty("inr").GetDouble();
                return $"{ask.Label} price: ${usd:N2} / ₹{inr:N0}, Sir (CoinGecko, live). " +
                       "Crypto moves fast. Financial advice na.";
            }
            if (ask.Kind == "currency")
            {
                string json = await Http.GetStringAsync(
                    $"https://api.frankfurter.app/latest?from={ask.Key}&to=INR", ct);
                using var doc = JsonDocument.Parse(json);
                double rate = doc.RootElement.GetProperty("rates").GetProperty("INR").GetDouble();
                string date = doc.RootElement.GetProperty("date").GetString() ?? "";
                return $"1 {ask.Key} = ₹{rate:N2}, Sir (Frankfurter/ECB rate, {date}).";
            }
            // stock
            var q2 = await MarketData.QuoteAsync(ask.Key, ct);
            if (q2 == null) return await WebFallbackAsync(ask, ct);
            string cur = ask.Key.EndsWith(".NS") || ask.Key.EndsWith(".BO") ? "₹" : "$";
            return $"{q2.Symbol} share price: {cur}{q2.Price:N2}, Sir " +
                   $"({q2.Source}, {q2.When}). Delayed hote pare. Financial advice na.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return await WebFallbackAsync(ask, ct); }
    }

    static async Task<string> WebFallbackAsync(PriceAsk ask, CancellationToken ct)
    {
        try
        {
            var hits = await WebSearch.SearchAsync(ask.Label + " price today India", ct);
            if (hits.Count > 0)
            {
                // Direct answer from snippets; source titles only, no URLs.
                string extract = WebSearch.SummarizeExtract(
                    ask.Label + " price", hits);
                extract = Regex.Replace(extract, @"https?://\S+", "").Trim();
                return $"{ask.Label} price, Sir (web theke):\n" + extract +
                       "\nDam dokan/site onujayi alada hote pare.";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return $"{ask.Label} price ekhon check korte parlam na, Sir — internet/market source " +
               "answer dilo na. Fake price di na. Ektu pore abar bolo.";
    }

    public static List<string> SelfTest()
    {
        var fails = new List<string>();
        void Eq(string q, string kind)
        {
            var a = PriceIntent.Parse(q);
            if (a == null || a.Kind != kind) fails.Add($"price-parse:{q}->{a?.Kind ?? "null"}");
        }
        Eq("what is the gold price", "gold");
        Eq("what is gold price", "gold");
        Eq("gold price", "gold");
        Eq("price of gold", "gold");
        Eq("what is the silver price today", "silver");
        Eq("bitcoin price", "crypto");
        Eq("what is btc price", "crypto");
        Eq("what is the dollar price", "currency");
        Eq("usd to inr", "currency");
        Eq("aapl share price", "stock");
        Eq("what is AAPL price", "stock");
        Eq("price RELIANCE.NS", "stock");
        if (PriceIntent.Parse("what is xss attack") != null) fails.Add("price-xss-not-null");
        if (PriceIntent.Parse("open notepad") != null) fails.Add("price-open-not-null");
        if (PriceIntent.Parse("show me a car") != null) fails.Add("price-car-not-null");
        Eq("iphone 15 price", "web");
        Eq("price of a gaming laptop", "web");
        Eq("how much is a ps5", "web");
        Eq("what is the GOLD price", "gold");
        Eq("petrol price today", "web");
        return fails;
    }
}
