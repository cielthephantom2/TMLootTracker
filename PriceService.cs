namespace TMLootTracker
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    // One immutable set of prices. Published whole, so the overlay never sees a half-updated table.
    public sealed class PriceSnapshot
    {
        public string League = string.Empty;
        public DateTime FetchedUtc;
        public Dictionary<string, double> Divine = new(StringComparer.OrdinalIgnoreCase); // item name -> divines
        public Dictionary<string, string> Pages = new(StringComparer.OrdinalIgnoreCase);   // item name -> "type&id=detailsId"
        public HashSet<string> Requested = new(StringComparer.OrdinalIgnoreCase);          // tracked names looked for
    }

    // Currency prices from the poe.ninja PoE2 economy API, fetched off the render thread.
    internal sealed class PriceService : IDisposable
    {
        internal const string DefaultLeague = "Conquerors of Wraeclast";
        private const string Api = "https://poe.ninja/poe2/api/";
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(60);

        // Requested only while a tracked item is still missing from the Currency page.
        private static readonly string[] OtherTypes =
        {
            "Fragments", "Runes", "Essences", "Ritual", "Idols", "Abyss", "Breach", "Delirium", "Expedition",
            "Verisium", "SoulCores", "UncutGems", "LineageSupportGems",
        };

        private readonly HttpClient http;
        private readonly CancellationTokenSource stop = new();
        private readonly string cachePath;
        private volatile PriceSnapshot? snapshot;
        private volatile string[] leagues = { DefaultLeague };
        private volatile string error = string.Empty;
        private volatile bool busy;
        private volatile bool leaguesLoaded;
        private volatile bool leaguesTried;
        private DateTime nextAttemptUtc;
        private string attemptedLeague = string.Empty;

        internal PriceService(string cachePath, HttpMessageHandler? handler = null)
        {
            this.cachePath = cachePath;
            this.http = handler == null ? new HttpClient() : new HttpClient(handler);
            this.http.Timeout = TimeSpan.FromSeconds(15);
            this.http.DefaultRequestHeaders.Add("User-Agent", "GameHelper-Plugin");
            try
            {
                if (File.Exists(cachePath))
                    this.snapshot = JsonConvert.DeserializeObject<PriceSnapshot>(File.ReadAllText(cachePath));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // A bad cache is replaced by the next fetch.
            }
        }

        internal IReadOnlyList<string> Leagues => this.leagues;
        internal string Error => this.error;
        internal bool Busy => this.busy;

        // Prices of another league are never used.
        internal PriceSnapshot? For(string league)
        {
            var current = this.snapshot;
            return current != null && string.Equals(current.League, league, StringComparison.OrdinalIgnoreCase)
                ? current : null;
        }

        // Called every frame from the render thread; starts at most one background fetch.
        internal void Update(string league, int refreshMinutes, IEnumerable<string> trackedNames, bool force = false)
        {
            if (this.busy || this.stop.IsCancellationRequested || string.IsNullOrWhiteSpace(league)) return;
            var now = DateTime.UtcNow;
            bool changed = !string.Equals(this.attemptedLeague, league, StringComparison.OrdinalIgnoreCase);
            if (!force && !changed && now < this.nextAttemptUtc) return;

            var names = trackedNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var current = this.For(league);
            if (!force && this.leaguesTried && current != null && now - current.FetchedUtc < TimeSpan.FromMinutes(refreshMinutes) &&
                names.All(current.Requested.Contains) && current.Pages.Count > 0)
            {
                this.attemptedLeague = league;
                this.nextAttemptUtc = now.AddSeconds(2);
                return;
            }

            this.attemptedLeague = league;
            this.nextAttemptUtc = now + RetryDelay;
            this.busy = true;
            _ = Task.Run(() => this.FetchAsync(league, names, this.stop.Token));
        }

        private async Task FetchAsync(string league, string[] names, CancellationToken token)
        {
            try
            {
                if (!this.leaguesLoaded) await this.FetchLeaguesAsync(token).ConfigureAwait(false);
                this.leaguesTried = true;

                var prices = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                var pages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                await this.FetchTypeAsync(league, "Currency", prices, pages, token).ConfigureAwait(false);
                if (prices.Count == 0) throw new InvalidDataException("no prices for this league");

                string partial = string.Empty;
                foreach (var type in OtherTypes)
                {
                    if (names.All(prices.ContainsKey)) break;
                    await Task.Delay(250, token).ConfigureAwait(false);
                    try
                    {
                        await this.FetchTypeAsync(league, type, prices, pages, token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (!token.IsCancellationRequested)
                    {
                        partial = $"{type}: {e.Message}";
                    }
                }

                token.ThrowIfCancellationRequested();
                var fresh = new PriceSnapshot
                {
                    League = league,
                    FetchedUtc = DateTime.UtcNow,
                    Divine = prices,
                    Pages = pages,
                    Requested = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase),
                };
                this.snapshot = fresh;
                this.error = partial;
                this.SaveCache(fresh);
            }
            catch (Exception e)
            {
                // Keep the last prices; their timestamp is shown next to every value.
                if (!token.IsCancellationRequested) this.error = e.Message;
            }
            finally
            {
                this.busy = false;
            }
        }

        private async Task FetchLeaguesAsync(CancellationToken token)
        {
            try
            {
                var root = JObject.Parse(await this.http.GetStringAsync(Api + "data/index-state", token).ConfigureAwait(false));
                var found = new[] { "economyLeagues", "oldEconomyLeagues" }
                    .SelectMany(key => root[key] as JArray ?? new JArray())
                    .Select(entry => entry["name"]?.ToString())
                    .Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name!)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (found.Length == 0) return;
                this.leagues = found;
                this.leaguesLoaded = true;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // Prices can still load for the selected league; the list is retried with the next fetch.
            }
        }

        private async Task FetchTypeAsync(string league, string type, Dictionary<string, double> prices,
            Dictionary<string, string> pages, CancellationToken token)
        {
            var url = $"{Api}economy/exchange/current/overview?league={Uri.EscapeDataString(league)}&type={type}";
            var json = await this.http.GetStringAsync(url, token).ConfigureAwait(false);
            ParseOverview(json, prices);
            foreach (var item in JObject.Parse(json)["items"] as JArray ?? new JArray())
                if (item["name"]?.ToString() is { Length: > 0 } name && item["detailsId"]?.ToString() is { Length: > 0 } id)
                    pages[name] = $"{type}&id={Uri.EscapeDataString(id)}";
        }

        // Daily divine rates by "league|item". An empty table means poe.ninja has no history for it.
        private readonly ConcurrentDictionary<string, Dictionary<DateTime, double>> history = new(StringComparer.OrdinalIgnoreCase);
        private volatile bool historyBusy;
        private DateTime nextHistoryUtc;

        // Prices of the given UTC day. Null until every item was looked up; starts that lookup itself.
        // Items without a rate for that day are left out.
        internal Dictionary<string, double>? ForDay(string league, DateTime utc, IEnumerable<string> itemNames)
        {
            var pages = this.For(league)?.Pages;
            if (pages == null || pages.Count == 0) return null;
            var names = itemNames.Distinct(StringComparer.OrdinalIgnoreCase).Where(pages.ContainsKey).ToArray();
            var missing = names.Where(name => name != "Divine Orb" && !this.history.ContainsKey($"{league}|{name}")).ToArray();
            if (missing.Length > 0)
            {
                if (!this.historyBusy && DateTime.UtcNow >= this.nextHistoryUtc && !this.stop.IsCancellationRequested)
                {
                    this.historyBusy = true;
                    this.nextHistoryUtc = DateTime.UtcNow + RetryDelay;
                    _ = Task.Run(() => this.FetchHistoryAsync(league, missing, pages, this.stop.Token));
                }

                return null;
            }

            var day = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
                if (name == "Divine Orb") day[name] = 1;
                else if (this.history[$"{league}|{name}"].TryGetValue(utc.Date, out double rate)) day[name] = rate;
            return day;
        }

        private async Task FetchHistoryAsync(string league, string[] names, Dictionary<string, string> pages, CancellationToken token)
        {
            try
            {
                foreach (var name in names)
                {
                    var url = $"{Api}economy/exchange/current/details?league={Uri.EscapeDataString(league)}&type={pages[name]}";
                    this.history[$"{league}|{name}"] =
                        ParseHistory(await this.http.GetStringAsync(url, token).ConfigureAwait(false));
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                if (!token.IsCancellationRequested) this.error = e.Message;
            }
            finally
            {
                this.historyBusy = false;
            }
        }

        internal static Dictionary<DateTime, double> ParseHistory(string json)
        {
            var days = new Dictionary<DateTime, double>();
            var pair = (JObject.Parse(json)["pairs"] as JArray)?.FirstOrDefault(p => p["id"]?.ToString() == "divine");
            foreach (var entry in pair?["history"] as JArray ?? new JArray())
                if (entry["timestamp"]?.Value<DateTime?>() is { } time && entry["rate"]?.Value<double?>() is > 0 and { } rate)
                    days[time.ToUniversalTime().Date] = rate;
            return days;
        }

        // primaryValue is expressed in core.primary. That is normally divine; otherwise convert with
        // the Divine Orb's own line, or skip the page rather than report a wrong unit.
        internal static void ParseOverview(string json, Dictionary<string, double> prices)
        {
            var root = JObject.Parse(json);
            if (root["lines"] is not JArray lines || root["items"] is not JArray items) return;
            double perDivine = root["core"]?["primary"]?.ToString() == "divine" ? 1
                : lines.FirstOrDefault(line => line["id"]?.ToString() == "divine")?["primaryValue"]?.Value<double?>() ?? 0;
            if (perDivine <= 0) return;

            var names = new Dictionary<string, string>();
            foreach (var item in items)
                if (item["id"]?.ToString() is { } id && item["name"]?.ToString() is { Length: > 0 } name) names[id] = name;
            foreach (var line in lines)
            {
                double value = line["primaryValue"]?.Value<double?>() ?? 0;
                if (value > 0 && line["id"]?.ToString() is { } id && names.TryGetValue(id, out var name))
                    prices[name] = value / perDivine;
            }
        }

        private void SaveCache(PriceSnapshot fresh)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(this.cachePath)!);
                TMLootTrackerCore.WriteJson(this.cachePath, JsonConvert.SerializeObject(fresh));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The cache only speeds up the next start.
            }
        }

        public void Dispose()
        {
            this.stop.Cancel();
            this.http.Dispose();
        }
    }
}
