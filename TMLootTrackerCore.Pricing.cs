namespace TMLootTracker
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Linq;
    using ImGuiNET;

    public sealed partial class TMLootTrackerCore
    {
        private PriceService? prices;

        private void UpdatePrices(bool force = false) =>
            this.prices?.Update(this.Settings.League, this.Settings.PriceRefreshMinutes,
                this.Settings.CustomTrackedItems.Where(item => ItemBases.IsKnown(CustomTrackedItem.Normalize(item.MetadataPath)))
                    .Select(item => item.Label), force);

        // Total value of tracked counts, and how many kinds of item had no price.
        private static (double Divine, int Unpriced) Value(PriceSnapshot snapshot, Dictionary<string, int> counts)
        {
            double total = 0;
            int unpriced = 0;
            foreach (var (path, count) in counts)
            {
                if (count <= 0) continue;
                if (snapshot.Divine.TryGetValue(CustomTrackedItem.LabelFor(path), out double each)) total += each * count;
                else unpriced++;
            }

            return (total, unpriced);
        }

        private static string FormatPriceTime(DateTime utc)
        {
            var local = utc.ToLocalTime();
            return local.ToString(local.Date == DateTime.Now.Date ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        // Vietnamese captions ship as images in icons\text: the overlay's default font range has no
        // Vietnamese letters. Without the image the unaccented text is shown.
        private void DrawCaption(string key, string unaccented)
        {
            if (!this.iconHandles.TryGetValue("text/" + key, out var handle) || !CaptionAspect.TryGetValue(key, out float aspect))
            {
                ImGui.TextUnformatted(unaccented);
                return;
            }

            float height = ImGui.GetTextLineHeight();
            ImGui.Image(handle, new System.Numerics.Vector2(height * aspect, height), System.Numerics.Vector2.Zero,
                System.Numerics.Vector2.One, ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
        }

        // Width / height of each caption image.
        private static readonly Dictionary<string, float> CaptionAspect = new()
        {
            ["total"] = 245f / 36,
            ["loading"] = 145f / 36,
            ["failed"] = 380f / 36,
            ["none"] = 425f / 36,
            ["unpriced"] = 188f / 36,
            ["short"] = 106f / 36,
        };

        // Running totals, at the newest prices.
        private void DrawEstimate(Dictionary<string, int> counts)
        {
            var snapshot = this.prices?.For(this.Settings.League);
            if (snapshot == null)
            {
                this.DrawPriceStatus();
                return;
            }

            var (divine, unpriced) = Value(snapshot, counts);
            this.DrawEstimate(snapshot.FetchedUtc.ToLocalTime(), snapshot.League, divine, unpriced);
        }

        private void DrawPriceStatus()
        {
            if (this.prices is { Busy: false, Error.Length: > 0 }) this.DrawCaption("failed", "Khong lay duoc gia tu poe.ninja");
            else this.DrawCaption("loading", "Dang tai gia");
        }

        // Tong gia tri tam tinh ( date / league ) [Divine] : amount
        private void DrawEstimate(DateTime priceDate, string league, double divine, int unpriced)
        {
            this.DrawCaption("total", "Tong gia tri tam tinh");
            ImGui.SameLine(0, 0);
            ImGui.TextUnformatted($" ( {priceDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} / {league} ) ");
            ImGui.SameLine(0, 0);
            this.DrawDivineAmount(divine);
            if (unpriced <= 0) return;
            ImGui.SameLine(0, 0);
            ImGui.TextUnformatted($"  ( {unpriced} ");
            ImGui.SameLine(0, 0);
            this.DrawCaption("unpriced", "loai chua co gia");
            ImGui.SameLine(0, 0);
            ImGui.TextUnformatted(" )");
        }

        private void DrawDivineAmount(double value)
        {
            if (!this.DrawInlineIcon("Art/2DItems/Currency/CurrencyModValues")) ImGui.TextUnformatted("div");
            ImGui.SameLine(0, 0);
            ImGui.TextUnformatted($" : {value.ToString("#,0.00", CultureInfo.InvariantCulture)}");
        }

        // A saved session is never shown at current prices: it uses the prices stored when it ended or,
        // if it has none, those of the day it ended, which are then stored too.
        private void DrawSessionEstimate(SessionRecord rec, Dictionary<string, int> totals)
        {
            if (rec.ValueDivine == null && !this.TryPriceSession(rec, totals))
            {
                this.DrawPriceStatus();
                return;
            }

            if (rec.ValueDivine is not { } value || rec.PricedUtc is not { } priced)
                this.DrawCaption("none", "Khong co gia tai thoi diem tong ket");
            else // a day's price is stored as that UTC date, an exact one as the moment it was fetched
                this.DrawEstimate(rec.PricedByDay ? priced : priced.ToLocalTime(), rec.ValueLeague, value, rec.UnpricedItems);
        }

        // False while the daily prices are still loading. When poe.ninja has none, the session stays unpriced.
        private bool TryPriceSession(SessionRecord rec, Dictionary<string, int> totals)
        {
            var paths = totals.Where(pair => pair.Value > 0).Select(pair => pair.Key).ToArray();
            var day = this.prices?.ForDay(this.Settings.League, rec.EndUtc, paths.Select(CustomTrackedItem.LabelFor));
            if (day == null) return false;
            if (day.Count == 0) return true;

            rec.UnitPrices.Clear();
            foreach (var path in paths)
                if (day.TryGetValue(CustomTrackedItem.LabelFor(path), out double each)) rec.UnitPrices[path] = each;
            (rec.ValueDivine, rec.UnpricedItems) = ValueAtStoredPrices(rec, totals);
            rec.ValueLeague = this.Settings.League;
            rec.PricedUtc = rec.EndUtc.Date;
            rec.PricedByDay = true;
            try
            {
                WriteJson(rec.FilePath, Newtonsoft.Json.JsonConvert.SerializeObject(rec, Newtonsoft.Json.Formatting.Indented));
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Still shown now; priced again from the same day next time.
            }

            return true;
        }

        private static (double Divine, int Unpriced) ValueAtStoredPrices(SessionRecord rec, Dictionary<string, int> totals)
        {
            double value = 0;
            int unpriced = 0;
            foreach (var (path, count) in totals)
            {
                if (count <= 0) continue;
                if (rec.UnitPrices.TryGetValue(path, out double each)) value += each * count;
                else unpriced++;
            }

            return (value, unpriced);
        }

        private static Dictionary<string, int> SumCounts(IEnumerable<Dictionary<string, int>> maps)
        {
            var total = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var map in maps)
                foreach (var (path, count) in map)
                    total[path] = total.GetValueOrDefault(path) + count;
            return total;
        }

        private void DrawPriceSettings()
        {
            ImGui.SeparatorText("Pricing (poe.ninja)");
            ImGui.SetNextItemWidth(Math.Clamp(ImGui.GetContentRegionAvail().X - 150f, 65f, 320f));
            if (ImGui.BeginCombo("League##tracker_league", this.Settings.League))
            {
                foreach (var league in this.prices?.Leagues ?? Array.Empty<string>())
                    if (ImGui.Selectable(league, league == this.Settings.League)) this.Settings.League = league;
                ImGui.EndCombo();
            }

            ImGui.SetNextItemWidth(Math.Clamp(ImGui.GetContentRegionAvail().X - 150f, 65f, 320f));
            ImGui.SliderInt("Price refresh (min)##tracker_refresh", ref this.Settings.PriceRefreshMinutes, 5, 60,
                "%d", ImGuiSliderFlags.AlwaysClamp);
            ImGui.BeginDisabled(this.prices == null || this.prices.Busy);
            if (ImGui.Button("Refresh prices")) this.UpdatePrices(force: true);
            ImGui.EndDisabled();
            ImGui.SameLine();
            var snapshot = this.prices?.For(this.Settings.League);
            string status = this.prices?.Busy == true ? "Loading prices" :
                snapshot != null ? $"Prices from {FormatPriceTime(snapshot.FetchedUtc)}" : "No prices for this league yet";
            if (snapshot != null && snapshot.Divine.TryGetValue("Exalted Orb", out double exalted) && exalted > 0)
                status += $", 1 div = {(1 / exalted).ToString("0.#", CultureInfo.InvariantCulture)} ex";
            ImGui.TextDisabled(status);
            if (this.prices is { Error.Length: > 0 } failed) ImGui.TextWrapped($"Last price error: {failed.Error}");
        }
    }
}
