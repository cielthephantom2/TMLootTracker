namespace TMLootTracker
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.IO;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Text;
    using GameHelper;
    using GameOffsets.Objects.States.InGameState;
    using GameHelper.Localization;
    using GameHelper.Plugin;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using ImGuiNET;
    using Newtonsoft.Json;

    // A completed (or currently-tracked) map run.
    public sealed class MapRun
    {
        public string Name = string.Empty;   // localized area name (display only)
        public string Hash = string.Empty;    // AreaHash — the unique instance id (dedup key)
        public int AreaLevel;
        public TimeSpan ActiveTime;            // wall time spent inside the map (paused in hideout/town)
        // Accumulated net inventory delta for this run: itemPath -> Δcount (across all hideout exits,
        // re-baselined on same-map re-entry). Positive = gained.
        public Dictionary<string, long> Gained = new(StringComparer.Ordinal);
        // Monster kills tallied during the run, indexed by rarity (0 Normal · 1 Magic · 2 Rare · 3 Unique).
        public HashSet<uint> SeenDrops = new();
        public int[] Kills = new int[4];
        public Dictionary<string, int> CustomItemCounts = new(StringComparer.Ordinal);
    }

    public sealed partial class TMLootTrackerCore : PCore<TMLootTrackerSettings>
    {
        // Resolve the bag layout from the exact GameOffsets assembly shipped by the host.
        private static int Offset<T>(string field) where T:struct => (int)System.Runtime.InteropServices.Marshal.OffsetOf<T>(field);
        private static readonly int ServerDataPlayerVectorOffset = Offset<ServerDataOffsets>(nameof(ServerDataOffsets.PlayerServerDataPtr));
        private static readonly int PlayerInventoriesVectorOffset = Offset<ServerDataStructure>(nameof(ServerDataStructure.PlayerInventories));
        private static readonly int InventoryArrayStride = System.Runtime.InteropServices.Marshal.SizeOf<InventoryArrayStruct>();
        private static readonly int InventoryArrayIdOffset = Offset<InventoryArrayStruct>(nameof(InventoryArrayStruct.InventoryId));
        private static readonly int InventoryArrayPtr0Offset = Offset<InventoryArrayStruct>(nameof(InventoryArrayStruct.InventoryPtr0));
        private static readonly int InventoryTotalBoxesOffset = Offset<InventoryStruct>(nameof(InventoryStruct.TotalBoxes));
        private static readonly int InventoryItemListOffset = Offset<InventoryStruct>(nameof(InventoryStruct.ItemList));
        private static readonly int InventoryItemItemOffset = Offset<InventoryItemStruct>(nameof(InventoryItemStruct.Item));
        private const int MainInventory1Id = (int)InventoryName.MainInventory1;

        private IntPtr processHandle = IntPtr.Zero;
        private int handlePid;

        // ── Map-run state machine (dedup by AreaHash, timer paused in hideout/town) ──
        private MapRun? current;                 // the map currently being tracked (provisional until a new map starts)
        private DateTime? runStartUtc;           // when the running timer started; null = paused (in hideout/town)
        private string lastProcessedZoneHash = string.Empty; // last zone we reacted to (transition edge detector)
        private Dictionary<string, long>? baseline; // inventory snapshot taken on map entry; delta is measured against it
        private DateTime nextBaselineRead;
        private bool inventoryDelayed;
        private bool baselinePending;            // set on map entry; the baseline is captured on the first readable frame
        private Dictionary<string, long>? prevSnapshot; // previous live snapshot; pickup toasts diff against it (null = re-establish)

        private readonly List<MapRun> completed = new();
        private DateTime sessionStartUtc = DateTime.UtcNow;
        private bool onMapArea;                  // true while the current area is a map (not hideout/town)


        // UI icons (64x64 PNG in icons\), name (filename w/o ext) -> ImGui texture handle.
        private readonly Dictionary<string, IntPtr> iconHandles = new(StringComparer.OrdinalIgnoreCase);

        // UI localization: dictionaries in <plugin>/Localization/<lang-code>.json, resolved against GameHelper's
        // selected UI language (OverlayLocalization.CurrentLanguage), fallback en-US.json then the English literal.
        // Lazy so it's ready even if a Draw* runs before OnEnable.
        // Localization removed from GameHelper, returning English fallback
        private string L(string key, string fallback) => fallback;
        private string LF(string key, string fallback, params object[] args) => string.Format(fallback, args);
        private string Title(string key, string fallback, string id) => $"{fallback}###{id}";

        private string SettingPathname => Path.Join(this.DllDirectory, "config", "settings.txt");
        private string IconsDir => Path.Join(this.DllDirectory, "icons");

        // Inventory-aggregation keys are "<rarity-digit><metadata-path>" (see BuildItemKey), so
        // same-base different-rarity items stay distinct. Splits one back into its parts; a key without
        // the separator (legacy save) is treated as Normal.
        private const char ItemKeySep = '';

        private static (int rarity, string path, string renderArt) SplitItemKey(string key)
        {
            int sep = key.IndexOf(ItemKeySep);
            if (sep < 0) return (0, key, string.Empty);
            int r = (sep == 1 && key[0] >= '0' && key[0] <= '3') ? key[0] - '0' : 0;
            var rest = key[(sep + 1)..];
            int sep2 = rest.IndexOf(ItemKeySep);
            if (sep2 < 0) return (r, rest, string.Empty);
            return (r, rest[..sep2], rest[(sep2 + 1)..]);
        }

        private static string BuildItemKey(int rarity, string path, string renderArt) =>
            string.IsNullOrEmpty(renderArt)
                ? $"{(char)('0' + (rarity & 3))}{ItemKeySep}{path}"
                : $"{(char)('0' + (rarity & 3))}{ItemKeySep}{path}{ItemKeySep}{renderArt}";

        public override void OnEnable(bool isGameOpened)
        {
            if (File.Exists(this.SettingPathname))
            {
                var content = File.ReadAllText(this.SettingPathname);
                this.Settings = JsonConvert.DeserializeObject<TMLootTrackerSettings>(content)
                                ?? new TMLootTrackerSettings();
            }

            ItemBases.Load(this.DllDirectory);
            this.Settings.InitializeCurrencyTracking();
            this.Settings.UiSizePercent = Math.Clamp(this.Settings.UiSizePercent, MinUiSize, MaxUiSize);
            this.sessionStartUtc = DateTime.UtcNow;
            this.LoadIcons();
            this.prices = new PriceService(Path.Join(this.DllDirectory, "config", "price_cache.json"));
            this.iconDownloads = new IconDownloader(this.IconsDir);
            this.LoadActiveState(); // resume an in-progress session that survived a close/crash

        }

        public override void OnDisable()
        {
            this.ResetGroundScan();
            this.SaveActiveState(); // persist the live session on a clean GH close
            this.ResetHandle();
            this.prices?.Dispose();
            this.prices = null;
            this.iconDownloads?.Dispose();
            this.iconDownloads = null;
            this.UnloadIcons();
            this.ClearPickupToasts();
        }

        // Load the 64x64 PNG icons shipped in icons\ into the overlay (name = filename without ext).
        // Missing folder/files are non-fatal: the strip just renders text without icons.
        private void LoadIcons()
        {
            try
            {
                if (!Directory.Exists(this.IconsDir)) return;
                foreach (var path in Directory.EnumerateFiles(this.IconsDir, "*.png", SearchOption.AllDirectories))
                    this.LoadIcon(IconKey(Path.GetRelativePath(this.IconsDir, path)), path);
            }
            catch
            {
                // icons are optional
            }
        }

        private void LoadIcon(string key, string path)
        {
            try
            {
                Core.Overlay.AddOrGetImagePointer(path, false, out var handle, out _, out _);
                if (handle != IntPtr.Zero) this.iconHandles[key] = handle;
            }
            catch
            {
                // skip a single bad image
            }
        }

        private IconDownloader? iconDownloads;

        // Textures can only be created on the render thread, so finished downloads are picked up here.
        private void LoadDownloadedIcons()
        {
            while (this.iconDownloads != null && this.iconDownloads.TryTakeReady(out var key, out var path))
                this.LoadIcon(key, path);
        }

        private void UnloadIcons()
        {
            try
            {
                if (Directory.Exists(this.IconsDir))
                    foreach (var path in Directory.EnumerateFiles(this.IconsDir, "*.png", SearchOption.AllDirectories))
                        Core.Overlay.RemoveImage(path);
            }
            catch
            {
                // best-effort
            }

            this.iconHandles.Clear();
        }

        internal static void WriteJson(string path,string json)
        {
            var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try { File.WriteAllText(temp,json); File.Move(temp,path,true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public override void SaveSettings()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(this.SettingPathname)!);
            WriteJson(this.SettingPathname, JsonConvert.SerializeObject(this.Settings, Formatting.Indented));
        }

        private const int MinUiSize = 50, MaxUiSize = 150;
        private float OverlayZoom => Math.Clamp(this.Settings.UiSizePercent, MinUiSize, MaxUiSize) / 100f;

        private static void PushTrackerStyle(float zoom)
        {
            var style = ImGui.GetStyle();
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, style.WindowPadding * zoom);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, style.ItemSpacing * zoom);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemInnerSpacing, style.ItemInnerSpacing * zoom);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, style.FramePadding * zoom);
            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, style.CellPadding * zoom);
            ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarSize, Math.Max(6f, style.ScrollbarSize * zoom));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, style.WindowMinSize * zoom);
        }

        private static void PopTrackerStyle() => ImGui.PopStyleVar(7);

        public override void DrawSettings()
        {
            this.LoadDownloadedIcons();
            this.UpdatePrices();
            ImGui.SetNextItemWidth(Math.Clamp(ImGui.GetContentRegionAvail().X - 150f, 65f, 320f));
            ImGui.SliderInt("Overlay size##tracker", ref this.Settings.UiSizePercent, MinUiSize, MaxUiSize,
                "%d%%", ImGuiSliderFlags.AlwaysClamp);
            if (ImGui.GetContentRegionAvail().X > 200f) ImGui.SameLine();
            if (ImGui.Button("100%##tracker")) this.Settings.UiSizePercent = 100;

            // Collapsed-by-default group for the HUD layout knobs (no DefaultOpen flag = starts closed).
            if (ImGui.CollapsingHeader(this.Title("lt.settings", "Settings", "lt_settings")))
            {
                ImGui.SeparatorText(this.L("lt.compact_bar", "Compact bar (hideout)"));
                ImGui.SliderFloat(this.L("lt.compact_height", "Compact bar height (px)"), ref this.Settings.CompactHeight, 70f, 200f, "%.0f");
                ImGui.SliderFloat(this.L("lt.compact_width", "Compact bar width (px)"), ref this.Settings.CompactWidth, 200f, 1920f, "%.0f");
                ImGui.TextDisabled(this.L("lt.compact_width_hint",
                    "Requested width of the compact bar. Capped to the experience-bar width, so it\n" +
                    "never extends past the XP bar regardless of this value."));
                ImGui.SliderInt(this.L("lt.history_size", "History size"), ref this.Settings.HistorySize, 5, 200);
                ImGui.TextDisabled(this.L("lt.history_size_hint", "Completed-map rows kept in the session history (table + memory); oldest dropped past this."));

                ImGui.Spacing();
                ImGui.SeparatorText(this.L("lt.bars", "Bars (map strip + compact)"));
                ImGui.Checkbox(this.L("lt.anchor_right", "Anchor to right side"), ref this.Settings.BarOnRight);
                ImGui.SliderFloat(this.L("lt.offset_bottom", "Offset from bottom (px)"), ref this.Settings.BarBottomOffset, 0f, 300f, "%.0f");
                ImGui.TextDisabled(this.L("lt.offset_bottom_hint",
                    "Distance the bars sit up from the bottom of the game window. Raise it until\n" +
                    "they clear the experience bar / skill bar at your resolution and UI scale."));
                ImGui.SliderFloat(this.L("lt.bar_opacity", "Bar opacity"), ref this.Settings.BarOpacity, 0f, 1f, "%.2f");
                ImGui.Checkbox(this.L("lt.show_kills", "Show kill counts"), ref this.Settings.ShowKills);
                ImGui.TextDisabled(this.L("lt.show_kills_hint", "Per-rarity monsters slain this run (Normal · Magic · Rare · Unique)."));

                ImGui.Spacing();
                ImGui.SeparatorText(this.L("lt.pickup_notifs", "Pickup notifications"));
                ImGui.Checkbox(this.L("lt.show_toasts", "Show pickup toasts"), ref this.Settings.ShowPickupToasts);
                ImGui.TextDisabled(this.L("lt.show_toasts_hint",
                    "A brief toast (item name + quantity) above the map strip when you pick an item up.\n" +
                    "Up to 3 at once; same-item pickups merge. Only while actively on a map."));
                ImGui.BeginDisabled(!this.Settings.ShowPickupToasts);
                ImGui.SliderFloat(this.L("lt.toast_duration", "Toast duration (s)"), ref this.Settings.NotifyDurationSec, 1f, 6f, "%.1f");
                ImGui.EndDisabled();
            }

            ImGui.Spacing();
            if (ImGui.Button(this.L("lt.new_session", "New session")))
            {
                this.ResetSession();
            }

            ImGui.SameLine(0f, 20f);
            if (ImGui.Button(this.L("lt.view_history", "View session history")))
            {
                this.LoadSessions();
                this.showSessionHistory = true;
            }

            ImGui.SliderInt(this.L("lt.sessions_keep", "Sessions to keep"), ref this.Settings.MaxSessions, 1, 200);
            ImGui.TextDisabled(this.L("lt.sessions_keep_hint", "Older sessions are deleted once this many are stored. A session is saved on \"New session\"."));

            ImGui.Spacing();
            this.DrawPriceSettings();

            ImGui.Spacing();
            ImGui.SeparatorText(this.L("lt.active_session", "Active session"));
            if (this.onMapArea) ImGui.TextDisabled(this.baselinePending ? "Waiting for main inventory" :
                this.inventoryDelayed ? "Inventory unavailable - keeping previous totals" : "Inventory tracking active");
            this.DrawActiveSessionTable();

            ImGui.Spacing();
            ImGui.Separator();

            ImGui.SeparatorText(this.L("lt.custom_tracking", "Custom Tracking"));

            if (ImGui.BeginTable("custom_tracking_tbl", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("Item");
                ImGui.TableSetupColumn(this.L("lt.col_metadata", "Metadata Path"), ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn(this.L("lt.col_icon", "Icon path or name"), ImGuiTableColumnFlags.WidthFixed, 150f);
                ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 40f);
                ImGui.TableHeadersRow();

                for (int i = 0; i < this.Settings.CustomTrackedItems.Count; i++)
                {
                    var item = this.Settings.CustomTrackedItems[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    this.DrawTrackedIcon(item);
                    ImGui.SameLine(0, 4);
                    ImGui.TextUnformatted(item.Label);
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1f);
                    if (ImGui.InputText($"###meta_{i}", ref item.MetadataPath, 256))
                        this.ResetGroundScan();
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1f);
                    ImGui.InputText($"###icon_{i}", ref item.IconName, 512);
                    ImGui.TableNextColumn();
                    if (ImGui.Button($"-###rm_{i}"))
                    {
                        this.Settings.CustomTrackedItems.RemoveAt(i);
                        this.ResetGroundScan();
                        i--;
                    }
                }
                ImGui.EndTable();
            }
            if (ImGui.Button(this.L("lt.add_item", "+ Add Tracked Item")))
            {
                this.Settings.CustomTrackedItems.Add(new CustomTrackedItem());
            }

        }

        public override void DrawUI()
        {
            this.LoadDownloadedIcons();
            this.UpdatePrices();
            this.DrawSessionHistoryWindow();
            this.DrawSessionDetailWindow();
            this.DrawMapLootWindow();

            if (Core.States.GameCurrentState != GameStateTypes.InGameState)
            {
                return;
            }

            var state=Core.States.InGameStateObject;
            if (state?.CurrentAreaInstance?.AreaHash is null or "" or "0" ||
                string.IsNullOrEmpty(state.CurrentWorldInstance?.AreaDetails?.Name)) return;
            this.UpdateAreaState();
            this.ScanKills();
            this.UpdateLiveInventory();
            this.UpdateGroundItems();
            this.MaybeAutoSaveSession();

            // Unrecognized XP-bar fingerprints must not suppress the entire tracker.
            if (Core.Process.Foreground && !IsLargePanelOpen())
            {
                PushTrackerStyle(this.OverlayZoom);
                try
                {
                    if (this.onMapArea) this.DrawMapBar();
                    else this.DrawCompactBar();
                    this.DrawPickupToasts();
                }
                finally { PopTrackerStyle(); }
            }
        }

        // Wipe all session state and restart the session clock. Archives the session being ended to
        // the on-disk history first (New session = end + save + start fresh).
        private void ResetSession()
        {
            this.SaveCurrentSession();
            this.completed.Clear();
            this.current = null;
            this.runStartUtc = null;
            this.baseline = null;
            this.baselinePending = false;
            this.prevSnapshot = null;
            this.lastProcessedZoneHash = string.Empty;
            this.sessionStartUtc = DateTime.UtcNow;
            this.ResetKillTally();
            this.ClearPickupToasts();
            this.DeleteActiveState(); // archived to history above; the autosave mirror is now obsolete

        }


        // Autosave the live session at most every ~20s, so a crash mid-map loses only the last few
        // seconds of loot rather than the whole session. Zone transitions also force a save (banked maps
        // are persisted immediately); this timer only adds protection for long stays inside one map.
        private void MaybeAutoSaveSession()
        {
            var now = DateTime.UtcNow;
            if (now < this.nextAutoSaveUtc)
            {
                return;
            }

            this.nextAutoSaveUtc = now.AddSeconds(20);
            if (this.completed.Count > 0)
            {
                this.SaveActiveState();
            }
        }

        // Frame-polled area state machine. Reacts on a zone-hash transition edge; also lazily captures
        // a pending map-entry baseline once the inventory becomes readable (after the loading screen).
        private void UpdateAreaState()
        {
            var ingame = Core.States.InGameStateObject;
            var area = ingame.CurrentAreaInstance;
            var details = ingame.CurrentWorldInstance.AreaDetails;

            string inst = area.AreaHash;
            // Skip transient loading frames (no hash / no area name yet).
            if (string.IsNullOrEmpty(inst) || inst=="0" || string.IsNullOrEmpty(details.Name))
            {
                return;
            }

            if (inst != this.lastProcessedZoneHash)
            {
                this.lastProcessedZoneHash = inst;
                this.ResetGroundScan();
                this.HandleZoneTransition(area, details, inst);
            }

            // Capture the map-entry baseline on the first frame the inventory reads cleanly (the
            // transition fires before the inventory is populated, so we defer the snapshot).
            if (!this.baselinePending || DateTime.UtcNow<this.nextBaselineRead) return;
            this.nextBaselineRead=DateTime.UtcNow.AddMilliseconds(200);
            if (this.TrySnapshotInventory(out var snap))
            {
                this.inventoryDelayed=false;
                this.baseline = snap;
                this.baselinePending = false;
            }
        }

        // Extra non-combat hubs that aren't flagged IsHideout/IsTown by the game data but should be
        // treated like the hideout for loot tracking (no run opened, the outgoing leg is folded on exit).
        // Matched by area Id (language-independent) — the display name is localized AND ambiguous:
        // "Abyss_Hub" (the safe staging hub) and the "Abyss_Pinnacle" boss arena share the name
        // "The Well of Souls", so a name match would wrongly mark the boss map as safe.
        private static readonly HashSet<string> SafeZoneIds = new(StringComparer.Ordinal)
        {
            "Abyss_Hub",   // The Well of Souls — safe staging hub (NOT Abyss_Pinnacle, which is a map)
        };

        private static bool IsSafeZone(GameHelper.RemoteObjects.FilesStructures.WorldAreaDat details)
            => SafeZoneIds.Contains(details.Id);

        private void HandleZoneTransition(GameHelper.RemoteObjects.States.InGameStateObjects.AreaInstance area,
            GameHelper.RemoteObjects.FilesStructures.WorldAreaDat details, string inst)
        {
            bool isMap = !details.IsHideout && !details.IsTown && !IsSafeZone(details);
            bool wasOnMap = this.onMapArea; // map-ness of the area we're leaving (before we overwrite it)
            this.onMapArea = isMap;
            var now = DateTime.UtcNow;

            if (isMap)
            {
                // Bank the outgoing run's time before switching away from it.
                this.BankActiveTime(now);

                // Map → map transition (a sub-area, or straight map→map): the outgoing leg's inventory
                // delta has NOT been folded yet — only hideout/town exits fold it (the else branch below).
                // Fold it now, against the still-current run and its live baseline, before we switch
                // `current` away; otherwise loot picked up since entry is lost. Skipped when arriving from
                // hideout/town (wasOnMap == false): that leg was already folded on exit and the baseline is
                // about to be re-taken, so folding here would double-count it (and absorb stash changes).
                if (wasOnMap && this.current != null && this.baseline != null && this.TrySnapshotInventory(out var legSnap))
                {
                    MergeInto(this.current.Gained, Diff(legSnap, this.baseline));
                }

                if (this.current != null && this.current.Hash == inst)
                {
                    // Straight re-entry of the same instance we were just on — keep it active.
                }
                else if (this.FindRun(inst) is { } existing)
                {
                    // Returning to a map already in history (back from a sub-area, or from the hideout):
                    // resume that very run by its instance hash and keep accumulating into it.
                    this.current = existing;
                }
                else
                {
                    // A genuinely new map instance: open a run and add it to history straight away, so
                    // the table (compact bar) shows it even before the run is "finished".
                    this.current = new MapRun
                    {
                        Name = details.Name,
                        Hash = inst,
                        AreaLevel = area.CurrentAreaLevel,
                        ActiveTime = TimeSpan.Zero,
                    };
                    this.completed.Add(this.current);
                    this.TrimCompleted();
                }

                this.runStartUtc = now;

                // (Re-)baseline once the inventory is readable, so items left in stash don't count as loss.
                this.baseline = null;
                this.baselinePending = true;
                this.nextBaselineRead=DateTime.MinValue;
                this.liveLegDelta.Clear(); // drop the previous map's leg so it can't leak before re-baseline
                this.prevSnapshot = null; // re-establish pickup tracking; corpses-on-entry aren't pickups

                // Drop stale per-monster bookkeeping. Counts already booked live on current.Kills, so this
                // only ensures corpses present on (re)entry aren't mistaken for fresh kills.
                this.ResetKillTally();
            }
            else if (this.current != null)
            {
                // Left the map into hideout/town: pause the timer, bank elapsed time, and fold this
                // leg's inventory delta into the run's running total. The run stays in the table.
                this.BankActiveTime(now);

                if (this.baseline != null && this.TrySnapshotInventory(out var snap))
                {
                    MergeInto(this.current.Gained, Diff(snap, this.baseline));
                }

                this.baselinePending = false; // not on a map now
            }

            // Persist the session right after a transition: a just-completed/banked map is now crash-safe.
            this.SaveActiveState();
        }

        // Bank the active run's still-running time into its total and pause the timer (idempotent:
        // a no-op when nothing is running).
        private void BankActiveTime(DateTime now)
        {
            if (this.current != null && this.runStartUtc is { } start)
            {
                this.current.ActiveTime += now - start;
                this.runStartUtc = null;
            }
        }

        // Find a tracked run by its instance hash (newest first), or null. Hashes are instance-unique,
        // so a hit means we are literally back in that same map instance.
        private MapRun? FindRun(string hash)
        {
            for (int i = this.completed.Count - 1; i >= 0; i--)
            {
                if (this.completed[i].Hash == hash)
                {
                    return this.completed[i];
                }
            }

            return null;
        }

        // Drop the oldest runs past the history limit, but never the run that's currently active.
        private void TrimCompleted()
        {
            while (this.completed.Count > this.Settings.HistorySize)
            {
                if (ReferenceEquals(this.completed[0], this.current))
                {
                    break;
                }

                this.completed.RemoveAt(0);
            }
        }

        // Active time of the current run including the live (unbanked) segment.
        private TimeSpan CurrentLiveTime()
        {
            if (this.current == null)
            {
                return TimeSpan.Zero;
            }

            var t = this.current.ActiveTime;
            if (this.runStartUtc is { } start)
            {
                t += DateTime.UtcNow - start;
            }

            return t;
        }

        // ── Valuation (step 4) ───────────────────────────────────────────
        // Throttled "current leg" delta (since the active baseline) so the provisional total updates
        // while the player is still on the map without a per-frame component walk.
        private DateTime nextLiveSnapUtc = DateTime.MinValue;
        private Dictionary<string, long> liveLegDelta = new(StringComparer.Ordinal);

        // Throttled snapshot of the live inventory (~2 Hz), driving BOTH the provisional run total
        // (liveLegDelta = snapshot − baseline) and the pickup-toast detector (snapshot − prevSnapshot).
        // Called once per frame from DrawUI so a single memory read serves both; the bar then just reads
        // the cached liveLegDelta. No-op unless actively on a map (timer running, baseline taken).
        private void UpdateLiveInventory()
        {
            if (this.current == null || this.runStartUtc == null || this.baseline == null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (now < this.nextLiveSnapUtc)
            {
                return;
            }

            this.nextLiveSnapUtc = now.AddMilliseconds(500);
            this.inventoryDelayed=!this.TrySnapshotInventory(out var snap);
            if (this.inventoryDelayed) return;

            this.liveLegDelta = Diff(snap, this.baseline);

            // Pickup toasts: compare to the PREVIOUS snapshot (not the baseline) so each ~500ms tick's
            // positive deltas are the items just picked up. prevSnapshot is null on the first tick after
            // (re)entry — establish it then without firing (existing items aren't "pickups").
            if (this.Settings.ShowPickupToasts)
            {
                if (this.prevSnapshot != null)
                {
                    this.DetectPickups(snap);
                }

                this.prevSnapshot = snap;
            }
            else
            {
                this.prevSnapshot = null;
            }
        }

        private DateTime nextGroundSnapUtc = DateTime.MinValue;
        // Untracked items are immutable for a given ground entity and item address.
        // Keep this separate from SeenDrops, which is persisted and only records counted drops.
        private readonly Dictionary<uint, IntPtr> untrackedDrops = new();
        private readonly Queue<(Entity Entity, uint Id, IntPtr Address)> pendingDrops = new();
        private bool seedLegacyDrops;

        private void ResetGroundScan()
        {
            this.untrackedDrops.Clear();
            this.pendingDrops.Clear();
            this.nextGroundSnapUtc = DateTime.MinValue;
        }

        private CustomTrackedItem? FindTracked(string path) =>
            this.Settings.CustomTrackedItems.FirstOrDefault(item => item.Matches(path));

        private string ItemLabel(string key)
        {
            var (rarity, path, art) = SplitItemKey(key);
            return FindTracked(path)?.Label ?? (art.Length > 0 ? art : CustomTrackedItem.LabelFor(path));
        }

        private static string IconKey(string path)
        {
            string key = CustomTrackedItem.Normalize(path);
            if (key.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || key.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                key = key[..^4];
            return key;
        }

        // The configured icon when it exists, else the item's own art, downloading whichever is missing.
        private string ResolveIcon(CustomTrackedItem item)
        {
            string configured = IconKey(item.IconName);
            if (this.iconHandles.ContainsKey(configured)) return configured;
            string art = ItemBases.Art(CustomTrackedItem.Normalize(item.MetadataPath));
            if (art.Length > 0 && this.iconHandles.ContainsKey(art)) return art;
            this.iconDownloads?.Request(art.Length > 0 ? art : configured);
            return configured;
        }

        private void DrawTrackedIcon(CustomTrackedItem item)
        {
            float size = ImGui.GetTextLineHeight();
            var origin = ImGui.GetCursorScreenPos();
            var draw = ImGui.GetWindowDrawList();
            if (!DrawInlineIcon(ResolveIcon(item)))
            {
                ImGui.Dummy(new System.Numerics.Vector2(size));
                draw.AddCircle(origin + new System.Numerics.Vector2(size / 2), size * .32f,
                    ImGui.GetColorU32(ImGuiCol.TextDisabled));
            }
            int marks = item.Matches("Metadata/Items/Currency/CurrencyAddModToRare2") ||
                item.Matches("Metadata/Items/Currency/CurrencyRerollRare2") ? 1 :
                item.Matches("Metadata/Items/Currency/CurrencyAddModToRare3") ||
                item.Matches("Metadata/Items/Currency/CurrencyRerollRare3") ? 2 : 0;
            for (int i = 0; i < marks; i++)
            {
                var dot = origin + new System.Numerics.Vector2(size * (.79f - .33f * i), size * .79f);
                draw.AddCircleFilled(dot, size * .16f, ImGui.GetColorU32(new System.Numerics.Vector4(0,0,0,1)));
                draw.AddCircleFilled(dot, size * .1f, ImGui.GetColorU32(ImGuiCol.Text));
            }
        }

        private void DrawTrackedCount(CustomTrackedItem item, long count, bool tooltip, float zoom = 1f)
        {
            ImGui.BeginGroup();
            DrawTrackedIcon(item);
            ImGui.SameLine(0, 3 * zoom);
            ImGui.TextUnformatted(count.ToString());
            ImGui.EndGroup();
            if (tooltip && ImGui.IsItemHovered()) ImGui.SetTooltip(item.Label);
        }

        private int DrawTrackedCounts(Dictionary<string, int> counts, float width, bool tooltip = false, float zoom = 1f)
        {
            float used = 0;
            int lines = 1;
            foreach (var item in Settings.CustomTrackedItems)
            {
                if (!counts.TryGetValue(item.MetadataPath, out int count) || count <= 0) continue;
                float needed = ImGui.GetTextLineHeight() + 3 * zoom + ImGui.CalcTextSize(count.ToString()).X;
                if (used > 0 && used + 8 * zoom + needed <= width)
                {
                    ImGui.SameLine(0, 8 * zoom);
                    used += 8 * zoom;
                }
                else if (used > 0)
                {
                    lines++;
                    used = 0;
                }
                DrawTrackedCount(item, count, tooltip, zoom);
                used += needed;
            }
            return lines;
        }

        private void UpdateGroundItems()
        {
            if (this.current == null || !this.onMapArea || this.Settings.CustomTrackedItems.Count == 0)
            {
                return;
            }

            var now = DateTime.UtcNow;
            if (this.pendingDrops.Count == 0 && now < this.nextGroundSnapUtc) return;

            var area = Core.States.InGameStateObject?.CurrentAreaInstance;
            if (area == null || string.IsNullOrEmpty(this.current.Hash) || area.AreaHash != this.current.Hash) return;

            long start = Stopwatch.GetTimestamp();
            if (this.pendingDrops.Count == 0)
            {
                this.nextGroundSnapUtc = now.AddMilliseconds(500);
                // Older saves have totals but no IDs. Keep the same seeding decision across frames.
                this.seedLegacyDrops = current.SeenDrops.Count == 0 && current.CustomItemCounts.Count > 0;
                foreach (var pair in area.AwakeEntities)
                {
                    var entity = pair.Value;
                    if (!entity.IsValid || current.SeenDrops.Contains(entity.Id) ||
                        !entity.TryGetComponent<WorldItem>(out var drop)) continue;
                    var ptr = drop.ItemEntityAddress;
                    if (ptr == IntPtr.Zero || (this.untrackedDrops.TryGetValue(entity.Id, out var old) && old == ptr))
                        continue;
                    this.pendingDrops.Enqueue((entity, entity.Id, ptr));
                }
            }

            // Large loot bursts should not block the overlay. Recheck pending items
            // because the player may have picked them up since the scan.
            while (this.pendingDrops.Count > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 2)
            {
                var (entity, id, address) = this.pendingDrops.Dequeue();
                if (!entity.IsValid || entity.Id != id || current.SeenDrops.Contains(id) ||
                    !entity.TryGetComponent<WorldItem>(out var worldItem) || worldItem.ItemEntityAddress != address) continue;
                var item = ReadItem(address);
                if (item == null) continue;
                var tracked = this.FindTracked(item.Path);
                if (tracked == null)
                {
                    this.untrackedDrops[id] = address;
                    continue;
                }
                int amount;
                try { amount = item.TryGetComponent<Stack>(out var stack) ? stack.Count : 1; }
                catch (TargetInvocationException) { continue; }
                if (amount <= 0 || worldItem.ItemEntityAddress != address) continue;
                current.SeenDrops.Add(id);
                if (this.seedLegacyDrops) continue;
                current.CustomItemCounts.TryGetValue(tracked.MetadataPath, out int existing);
                current.CustomItemCounts[tracked.MetadataPath] = existing + amount;
            }
        }

        // The run's net gains shown live: folded legs (current.Gained) plus the in-progress leg
        // (the cached liveLegDelta, refreshed by UpdateLiveInventory).
        private Dictionary<string, long> CurrentGainedLive()
        {
            if (this.current == null)
            {
                return new Dictionary<string, long>(StringComparer.Ordinal);
            }

            // Only with a live baseline (timer running AND the map-entry snapshot taken) is liveLegDelta
            // valid for this map; until then it may be stale from the previous map, so show folded-only.
            if (this.runStartUtc != null && this.baseline != null)
            {
                var combined = new Dictionary<string, long>(this.current.Gained, StringComparer.Ordinal);
                MergeInto(combined, this.liveLegDelta);
                return combined;
            }

            return this.current.Gained;
        }

    }
}
