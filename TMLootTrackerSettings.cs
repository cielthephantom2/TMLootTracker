namespace TMLootTracker
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using Newtonsoft.Json;
    using GameHelper.Plugin;

    public sealed class TMLootTrackerSettings : IPSettings
    {
        // How many completed-map rows to keep in the session history (table + memory); oldest dropped past this.
        public int HistorySize = 50;

        // How many finished sessions to keep on disk (config/sessions); oldest deleted past this.
        public int MaxSessions = 30;


        // Pixels from the bottom of the game window to the map strip's bottom edge. Used only as a
        // fallback when the experience-bar element can't be located (otherwise the strip auto-anchors
        // just above it).
        public float BarBottomOffset = 5f;

        // Horizontal side for the map strip: true = right (default), false = left.
        public bool BarOnRight = true;

        // Background opacity of the map strip and the compact hideout bar (0 = transparent, 1 = opaque).
        public float BarOpacity = 0.55f;

        // Show the per-rarity monster-kill counts (Normal/Magic/Rare/Unique) on the map strip.
        public bool ShowKills = true;

        // Height (px) of the compact hideout bar.
        public float CompactHeight = 115f;

        // Requested width (px) of the compact hideout bar. The effective width is clamped to the
        // experience-bar width so the bar never spills past it; this is the cap the user dials in.
        public float CompactWidth = 730f;

        // Keep the previous HUD calibration so 100% reproduces the user's old size.
        public float UiScale = 1.2f;
        public int UiSizePercent = 75;

        // ── Pickup notifications (toasts above the map strip) ──
        // Show a brief toast (item name + value) when an item is picked up on a map. Off by default.
        public bool ShowPickupToasts = false;

        // How long each toast stays on screen before it fades out (seconds; the last ~0.6s is the fade).
        public float NotifyDurationSec = 2.5f;


        // poe.ninja league used to convert tracked currency to divines, and how often to refresh prices.
        public string League = PriceService.DefaultLeague;
        public int PriceRefreshMinutes = 15;

        // The list of custom items to track on the ground.
        public List<CustomTrackedItem> CustomTrackedItems = new();
        public bool CurrencyPresetsInitialized;
        private static string NormalizeIconAlias(string? icon)
        {
            string name = (icon ?? "").Trim().ToLowerInvariant();
            return name.EndsWith(".png", StringComparison.Ordinal) ? name[..^4] : name;
        }

        internal void InitializeCurrencyTracking()
        {
            CustomTrackedItems ??= new();
            if (string.IsNullOrWhiteSpace(League)) League = PriceService.DefaultLeague;
            PriceRefreshMinutes = Math.Clamp(PriceRefreshMinutes, 5, 60);
            CustomTrackedItems.RemoveAll(item => item == null);
            foreach (var item in CustomTrackedItems)
                item.MetadataPath = CustomTrackedItem.Normalize(item.MetadataPath);

            foreach (var preset in CustomTrackedItem.Currency)
            {
                var existing = CustomTrackedItems.FirstOrDefault(item => item.Matches(preset.MetadataPath));
                if (existing == null)
                {
                    if (!CurrencyPresetsInitialized)
                        CustomTrackedItems.Add(new CustomTrackedItem { MetadataPath = preset.MetadataPath, IconName = preset.IconName });
                    continue;
                }
                var legacy = NormalizeIconAlias(existing.IconName);
                if ((!CurrencyPresetsInitialized && legacy.Length == 0) || (preset.Label, legacy) is
                    ("Exalted Orb", "exal" or "exalt" or "exalted") or
                    ("Divine Orb", "div" or "divine") or
                    ("Chaos Orb", "chao" or "chaos"))
                    existing.IconName = preset.IconName;
            }
            CurrencyPresetsInitialized = true;
        }

    }

    public class CustomTrackedItem
    {
        internal static string Normalize(string? path) => (path ?? "").Trim().Replace((char)92, '/');
        internal bool Matches(string path) => string.Equals(Normalize(MetadataPath), Normalize(path), StringComparison.OrdinalIgnoreCase);

        private static CustomTrackedItem Orb(string name, string id, string icon) => new()
        {
            DisplayName = name, MetadataPath = "Metadata/Items/Currency/" + id, IconName = "Art/2DItems/Currency/" + icon
        };

        internal static readonly CustomTrackedItem[] Currency =
        {
            Orb("Exalted Orb", "CurrencyAddModToRare", "CurrencyAddModToRare"),
            Orb("Greater Exalted Orb", "CurrencyAddModToRare2", "CurrencyAddModToRare"),
            Orb("Perfect Exalted Orb", "CurrencyAddModToRare3", "CurrencyAddModToRare"),
            Orb("Chaos Orb", "CurrencyRerollRare", "CurrencyRerollRare"),
            Orb("Greater Chaos Orb", "CurrencyRerollRare2", "CurrencyRerollRare"),
            Orb("Perfect Chaos Orb", "CurrencyRerollRare3", "CurrencyRerollRare"),
            Orb("Divine Orb", "CurrencyModValues", "CurrencyModValues")
        };

        private string DisplayName = "";
        [JsonIgnore]
        public string Label => LabelFor(MetadataPath);

        // BaseType name for a metadata path; the last path segment only when the item is unknown.
        internal static string LabelFor(string? metadataPath)
        {
            string path = Normalize(metadataPath);
            return Currency.FirstOrDefault(item => item.Matches(path))?.DisplayName
                ?? ItemBases.Name(path) ?? System.IO.Path.GetFileName(path);
        }

        public string MetadataPath = "";
        public string IconName = "";
    }
}
