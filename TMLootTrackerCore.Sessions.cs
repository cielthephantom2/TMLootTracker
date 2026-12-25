namespace TMLootTracker
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.IO;
    using ImGuiNET;
    using Newtonsoft.Json;

    // ── Persisted session-history model ──────────────────────────────────
    public sealed class SessionLootLine
    {
        public string Label = string.Empty; // English display name (or art id fallback)
        public long Count;
    }

    // A completed map within a saved session.
    public sealed class SessionMap
    {
        public string Name = string.Empty;
        public double ActiveSeconds;         // wall time spent inside the map
        public Dictionary<string, int> CustomItemCounts = new(StringComparer.Ordinal);
        public List<SessionLootLine> Loot = new();
    }

    // A finished tracking session (everything between two "New session" presses).
    public sealed class SessionRecord
    {
        public DateTime StartUtc;
        public DateTime EndUtc;
        public List<SessionMap> Maps = new();

        // Estimated value of the tracked currency at the prices of the session's end. Null in older files
        // and when no prices were loaded, until it is filled in from that day's prices (PricedByDay).
        public double? ValueDivine;
        public string ValueLeague = string.Empty;
        public DateTime? PricedUtc;
        public bool PricedByDay;
        public int UnpricedItems;
        public Dictionary<string, double> UnitPrices = new(StringComparer.Ordinal); // metadata path -> divines at that time

        // On-disk path, filled on load so the row can be deleted. Not serialized.
        [JsonIgnore]
        public string FilePath = string.Empty;


        public double TotalActiveSeconds()
        {
            double s = 0;
            foreach (var m in this.Maps) s += m.ActiveSeconds;
            return s;
        }

    }

    public sealed class ActiveSessionState
    {
        public DateTime StartUtc;
        public List<MapRun> Completed = new();
    }

    public sealed partial class TMLootTrackerCore
    {
        private string SessionsDir => Path.Join(this.DllDirectory, "config", "sessions");
        private string ActiveSessionPathname => Path.Join(this.DllDirectory, "config", "active.json");
        private DateTime nextAutoSaveUtc = DateTime.MinValue;

        // Autosave the live session to active.json. Called on zone transitions, on a ~20s timer (to catch
        // mid-map loot), and on disable. The currently-active run gets its un-folded live leg + running
        // time baked into the saved copy, so a crash keeps progress up to the last autosave; the in-memory
        // state is untouched (active.json is a mirror, never read back during normal play). Best-effort.
        private void SaveActiveState()
        {
            try
            {
                if (this.completed.Count == 0)
                {
                    this.DeleteActiveState();
                    return;
                }

                var state = new ActiveSessionState { StartUtc = this.sessionStartUtc };
                foreach (var r in this.completed)
                {
                    bool isActive = ReferenceEquals(r, this.current) && this.runStartUtc != null;
                    state.Completed.Add(new MapRun
                    {
                        Name = r.Name,
                        Hash = r.Hash,
                        AreaLevel = r.AreaLevel,
                        ActiveTime = isActive ? this.CurrentLiveTime() : r.ActiveTime,
                        Gained = new Dictionary<string, long>(isActive ? this.CurrentGainedLive() : r.Gained, StringComparer.Ordinal),
                        SeenDrops = new HashSet<uint>(r.SeenDrops),
                        Kills = (int[])r.Kills.Clone(),
                        CustomItemCounts = new Dictionary<string, int>(r.CustomItemCounts, StringComparer.Ordinal),
                    });
                }

                Directory.CreateDirectory(Path.GetDirectoryName(this.ActiveSessionPathname)!);
                WriteJson(this.ActiveSessionPathname, JsonConvert.SerializeObject(state, Formatting.Indented));
            }
            catch
            {
                // best-effort; a failed autosave just means this tick isn't crash-protected.
            }
        }

        // Restore a live session from active.json (called on enable). Brings back the completed map list
        // (loot/time/kills) with the timer paused; re-entering a map resumes its run by hash and keeps
        // accumulating. No-op if there's nothing to restore.
        private void LoadActiveState()
        {
            try
            {
                if (!File.Exists(this.ActiveSessionPathname))
                {
                    return;
                }

                var state = JsonConvert.DeserializeObject<ActiveSessionState>(File.ReadAllText(this.ActiveSessionPathname));
                if (state?.Completed == null || state.Completed.Count == 0)
                {
                    return;
                }

                this.completed.Clear();
                this.completed.AddRange(state.Completed);
                this.sessionStartUtc = state.StartUtc == default ? DateTime.UtcNow : state.StartUtc;
                this.current = null;
                this.runStartUtc = null;
                this.baseline = null;
                this.baselinePending = false;
                this.prevSnapshot = null;
                this.lastProcessedZoneHash = string.Empty;
            }
            catch
            {
                // a corrupt autosave just means we start fresh.
            }
        }

        private void DeleteActiveState()
        {
            try
            {
                if (File.Exists(this.ActiveSessionPathname))
                {
                    File.Delete(this.ActiveSessionPathname);
                }
            }
            catch
            {
                // ignore
            }
        }

        // History-window state (transient, not persisted).
        private bool showSessionHistory;
        private List<SessionRecord>? sessionCache;
        private SessionRecord? detailSession;
        private SessionMap? lootMap;
        private MapRun? lootRun;
        private object? deletePending; // row waiting for its second Delete click
        private DateTime deletePendingUntil;
        private string deleteError = string.Empty;

        // ── Persistence ──────────────────────────────────────────────────
        // Snapshot the session being ended (the completed runs, plus the in-progress one banked first)
        // and write it to its own json under config/sessions. No-op when nothing was run.
        private void SaveCurrentSession()
        {
            this.BankActiveTime(DateTime.UtcNow); // include the active run's still-running time
            if (this.completed.Count == 0)
            {
                return;
            }

            var rec = this.BuildSessionRecord(this.sessionStartUtc, DateTime.UtcNow);
            this.WriteSession(rec);
            this.TrimSessions();
        }

        private SessionRecord BuildSessionRecord(DateTime startUtc, DateTime endUtc)
        {
            var rec = new SessionRecord
            {
                StartUtc = startUtc,
                EndUtc = endUtc,
            };

            foreach (var r in this.completed)
            {
                rec.Maps.Add(this.BuildSessionMap(r));
            }

            if (this.prices?.For(this.Settings.League) is { } snapshot)
            {
                var totals = SumCounts(this.completed.Select(run => run.CustomItemCounts));
                (rec.ValueDivine, rec.UnpricedItems) = Value(snapshot, totals);
                foreach (var path in totals.Keys)
                    if (snapshot.Divine.TryGetValue(CustomTrackedItem.LabelFor(path), out double each)) rec.UnitPrices[path] = each;
                rec.ValueLeague = snapshot.League;
                rec.PricedUtc = snapshot.FetchedUtc;
            }

            return rec;
        }

        private SessionMap BuildSessionMap(MapRun r)
        {
            var m = new SessionMap { Name = r.Name, ActiveSeconds = r.ActiveTime.TotalSeconds };
            foreach (var kv in r.CustomItemCounts) m.CustomItemCounts[kv.Key] = kv.Value;
            foreach (var kv in r.Gained)
            {
                if (kv.Value == 0) continue;
                m.Loot.Add(new SessionLootLine { Label = ItemLabel(kv.Key), Count = kv.Value });
            }

            m.Loot.Sort((a, b) => b.Count.CompareTo(a.Count));
            return m;
        }

        private void WriteSession(SessionRecord rec)
        {
            try
            {
                Directory.CreateDirectory(this.SessionsDir);
                // Timestamp filename → lexical order == chronological order (used by the trim).
                var name = $"session_{rec.StartUtc:yyyyMMdd_HHmmss_fff}.json";
                WriteJson(Path.Join(this.SessionsDir, name), JsonConvert.SerializeObject(rec, Formatting.Indented));
            }
            catch
            {
                // history is best-effort; a failed write just means this session isn't archived.
            }
        }

        // Drop the oldest session files past the keep-limit.
        private void TrimSessions()
        {
            try
            {
                if (!Directory.Exists(this.SessionsDir)) return;
                var files = Directory.GetFiles(this.SessionsDir, "session_*.json");
                int max = Math.Max(1, this.Settings.MaxSessions);
                if (files.Length <= max) return;
                Array.Sort(files, StringComparer.Ordinal); // oldest first
                for (int i = 0; i < files.Length - max; i++)
                {
                    File.Delete(files[i]);
                }
            }
            catch
            {
                // ignore
            }
        }

        // (Re)load all saved sessions from disk into the cache, newest first.
        private void LoadSessions()
        {
            var list = new List<SessionRecord>();
            try
            {
                if (Directory.Exists(this.SessionsDir))
                {
                    foreach (var path in Directory.GetFiles(this.SessionsDir, "session_*.json"))
                    {
                        try
                        {
                            var rec = JsonConvert.DeserializeObject<SessionRecord>(File.ReadAllText(path));
                            if (rec != null)
                            {
                                rec.FilePath = path;
                                list.Add(rec);
                            }
                        }
                        catch
                        {
                            // skip a corrupt file
                        }
                    }
                }
            }
            catch
            {
                // ignore
            }

            list.Sort((a, b) => b.StartUtc.CompareTo(a.StartUtc));
            this.sessionCache = list;
        }

        private void DeleteSession(SessionRecord rec)
        {
            try
            {
                if (!string.IsNullOrEmpty(rec.FilePath) && File.Exists(rec.FilePath))
                {
                    File.Delete(rec.FilePath);
                }
            }
            catch
            {
                // ignore
            }

            this.sessionCache?.Remove(rec);
            if (ReferenceEquals(this.detailSession, rec))
            {
                this.detailSession = null;
                this.lootMap = null;
            }
        }

        // Remove one map from a saved session and rewrite its file, valued at the prices stored with it.
        private void DeleteSessionMap(SessionRecord rec, SessionMap map)
        {
            int index = rec.Maps.IndexOf(map);
            if (index < 0) return;
            var before = (rec.ValueDivine, rec.UnpricedItems);
            rec.Maps.RemoveAt(index);
            if (rec.ValueDivine != null)
            {
                // Files from 0.5.0 have a total but no unit prices; those are priced again by day.
                if (rec.UnitPrices.Count == 0) rec.ValueDivine = null;
                else (rec.ValueDivine, rec.UnpricedItems) = ValueAtStoredPrices(rec, SumCounts(rec.Maps.Select(m => m.CustomItemCounts)));
            }

            try
            {
                WriteJson(rec.FilePath, JsonConvert.SerializeObject(rec, Formatting.Indented));
                this.deleteError = string.Empty;
                if (ReferenceEquals(this.lootMap, map)) this.lootMap = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                rec.Maps.Insert(index, map); // the file still has it
                (rec.ValueDivine, rec.UnpricedItems) = before;
                this.deleteError = $"Could not delete the map: {e.Message}";
            }
        }

        // The map being played keeps recording, so it can only be deleted after leaving it.
        private bool IsRunning(MapRun run) => this.onMapArea && ReferenceEquals(run, this.current);

        private void DeleteRun(MapRun run)
        {
            if (this.IsRunning(run) || !this.completed.Remove(run)) return;
            if (ReferenceEquals(run, this.current))
            {
                this.current = null;
                this.runStartUtc = null;
                this.baseline = null;
                this.baselinePending = false;
                this.prevSnapshot = null;
                this.liveLegDelta.Clear();
            }

            if (ReferenceEquals(this.lootRun, run)) this.lootRun = null;
            this.SaveActiveState();
        }

        private void DrawSessionHistoryWindow()
        {
            if (!this.showSessionHistory)
            {
                return;
            }

            ImGui.SetNextWindowSize(new System.Numerics.Vector2(760, 380), ImGuiCond.FirstUseEver);
            bool open = true;
            if (ImGui.Begin(this.Title("lt.session_history", "Session history", "lt_session_history"), ref open))
            {
                if (ImGui.Button(this.L("lt.refresh", "Refresh")))
                {
                    this.LoadSessions();
                }

                ImGui.SameLine();
                ImGui.TextDisabled(this.LF("lt.sessions_summary", "{0} saved · keeping last {1}", this.sessionCache?.Count ?? 0, this.Settings.MaxSessions));

                if (ImGui.BeginTable("sessions_tbl", 4,
                        ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
                {
                    ImGui.TableSetupColumn(this.L("lt.col_date", "Date"));
                    ImGui.TableSetupColumn(this.L("lt.col_length", "Length"), ImGuiTableColumnFlags.WidthFixed, 70);
                    ImGui.TableSetupColumn(this.L("lt.col_maps", "Maps"), ImGuiTableColumnFlags.WidthFixed, 50);
                    ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 150);
                    ImGui.TableHeadersRow();

                    SessionRecord? toDelete = null;
                    var cache = this.sessionCache;
                    if (cache != null)
                    {
                        for (int i = 0; i < cache.Count; i++)
                        {
                            var rec = cache[i];
                            ImGui.TableNextRow();
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted($"{rec.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(FormatDuration(rec.EndUtc - rec.StartUtc));
                            ImGui.TableNextColumn();
                            ImGui.TextUnformatted(rec.Maps.Count.ToString());
                            ImGui.TableNextColumn();
                            if (ImGui.SmallButton($"{this.L("lt.details", "Details")}##s{i}"))
                            {
                                this.detailSession = rec;
                                this.lootMap = null;
                            }

                            ImGui.SameLine();
                            if (ImGui.SmallButton($"{this.L("lt.delete", "Delete")}##s{i}"))
                            {
                                toDelete = rec;
                            }
                        }
                    }

                    ImGui.EndTable();

                    if (toDelete != null)
                    {
                        this.DeleteSession(toDelete);
                    }
                }
            }

            ImGui.End();
            if (!open)
            {
                this.showSessionHistory = false;
            }
        }

        // One session in full: the six aggregates + the per-map table, each map openable for its loot.
        private void DrawSessionDetailWindow()
        {
            var rec = this.detailSession;
            if (rec == null)
            {
                return;
            }

            ImGui.SetNextWindowSize(new System.Numerics.Vector2(620, 420), ImGuiCond.FirstUseEver);
            bool open = true;
            if (ImGui.Begin($"{this.L("lt.session", "Session")} {rec.StartUtc.ToLocalTime():yyyy-MM-dd HH:mm}###session_detail", ref open))
            {
                int maps = rec.Maps.Count;
                double activeS = rec.TotalActiveSeconds();
                var avgTime = maps > 0 ? TimeSpan.FromSeconds(activeS / maps) : TimeSpan.Zero;

                ImGui.Text(this.LF("lt.duration", "Duration: {0}", FormatDuration(rec.EndUtc - rec.StartUtc)));
                ImGui.Text(this.LF("lt.maps_completed", "Maps completed: {0}", maps));
                ImGui.Text(this.LF("lt.avg_time_map", "AVG time in map: {0}", FormatDuration(avgTime)));

                var totalCustom = SumCounts(rec.Maps.Select(map => map.CustomItemCounts));
                if (totalCustom.Count > 0)
                {
                    DrawTrackedCounts(totalCustom, ImGui.GetContentRegionAvail().X, tooltip: true);
                    this.DrawSessionEstimate(rec, totalCustom);
                }

                if (this.deleteError.Length > 0) ImGui.TextWrapped(this.deleteError);
                ImGui.Separator();

                var (opened, deleted) = this.DrawCurrencyTable("detail_maps_tbl", totalCustom, rec.Maps.Count,
                    i => (rec.Maps[i], rec.Maps[i].Name, rec.Maps[i].CustomItemCounts, TimeSpan.FromSeconds(rec.Maps[i].ActiveSeconds)),
                    ImGui.GetContentRegionAvail().Y, newestFirst: false);
                if (opened >= 0)
                {
                    this.lootMap = rec.Maps[opened];
                    this.lootRun = null; // history view takes over from any active-session view
                }

                if (deleted >= 0) this.DeleteSessionMap(rec, rec.Maps[deleted]);
            }

            ImGui.End();
            if (!open)
            {
                this.detailSession = null;
                this.lootMap = null;
            }
        }

        private void DrawMapLootWindow()
        {
            SessionMap? m;
            if (this.lootRun != null)
            {
                m = this.BuildSessionMap(this.lootRun);
            }
            else
            {
                m = this.lootMap;
            }

            if (m == null)
            {
                return;
            }


            ImGui.SetNextWindowSize(new System.Numerics.Vector2(420, 360), ImGuiCond.FirstUseEver);
            bool open = true;
            if (ImGui.Begin($"{this.L("lt.loot", "Loot")} — {m.Name}###map_loot", ref open))
            {
                ImGui.TextDisabled($"· {FormatDuration(TimeSpan.FromSeconds(m.ActiveSeconds))}");
                ImGui.Separator();

                if (ImGui.BeginTable("map_loot_tbl", 2,
                        ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
                {
                    ImGui.TableSetupColumn(this.L("lt.col_item", "Item"));
                    ImGui.TableSetupColumn(this.L("lt.col_count", "Count"), ImGuiTableColumnFlags.WidthFixed, 60);
                    ImGui.TableHeadersRow();

                    foreach (var line in m.Loot)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(ItemBases.NameFromId(line.Label));
                        ImGui.TableNextColumn();
                        ImGui.TextColored(line.Count >= 0 ? GreenCol : RedCol, $"{line.Count:+0;-0}");
                    }

                    ImGui.EndTable();
                }
            }

            ImGui.End();
            if (!open)
            {
                this.lootMap = null;
                this.lootRun = null;
            }
        }

        private static string CurrencyHeading(CustomTrackedItem item) =>
            item.Label.EndsWith(" Orb", StringComparison.Ordinal) ? item.Label[..^4] : item.Label;

        // One column per currency: Exalted, Chaos and Divine tiers first, then the other tracked items,
        // then anything these maps recorded that is no longer tracked.
        private CustomTrackedItem[] CurrencyColumns(Dictionary<string, int> totals)
        {
            int Rank(CustomTrackedItem item)
            {
                int index = Array.FindIndex(CustomTrackedItem.Currency, preset => preset.Matches(item.MetadataPath));
                return index < 0 ? int.MaxValue : index;
            }

            return this.Settings.CustomTrackedItems.Where(item => !string.IsNullOrWhiteSpace(item.MetadataPath))
                .Concat(totals.Where(pair => pair.Value > 0 && FindTracked(pair.Key) == null)
                    .Select(pair => new CustomTrackedItem { MetadataPath = pair.Key }))
                .DistinctBy(item => item.MetadataPath).OrderBy(Rank).ToArray();
        }

        private void DrawSessionCurrencyCount(CustomTrackedItem item, int count)
        {
            ImGui.BeginGroup();
            ImGui.TextUnformatted(count.ToString());
            ImGui.SameLine(0, 3);
            DrawTrackedIcon(item);
            ImGui.EndGroup();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(item.Label);
        }

        private void DrawActiveSessionTable()
        {
            if (this.completed.Count == 0)
            {
                ImGui.TextDisabled(this.L("lt.no_maps", "No maps completed yet this session."));
                return;
            }


            var totals = SumCounts(this.completed.Select(run => run.CustomItemCounts));
            if (totals.Count > 0)
            {
                DrawTrackedCounts(totals, ImGui.GetContentRegionAvail().X, tooltip: true);
                this.DrawEstimate(totals);
            }

            int visibleMaps = Math.Min(20, this.completed.Count);
            float rowHeight = MathF.Ceiling(ImGui.GetTextLineHeight() + 2 * ImGui.GetStyle().CellPadding.Y);
            float tableHeight = (visibleMaps + 2) * rowHeight + ImGui.GetStyle().ScrollbarSize + 2;
            var (opened, deleted) = this.DrawCurrencyTable("active_runs_currency_tbl", totals, this.completed.Count,
                i => (this.completed[i], this.completed[i].Name, this.completed[i].CustomItemCounts,
                    ReferenceEquals(this.completed[i], this.current) ? this.CurrentLiveTime() : this.completed[i].ActiveTime),
                tableHeight, newestFirst: true);
            if (opened >= 0)
            {
                this.lootMap = null;
                this.lootRun = this.completed[opened];
            }

            if (deleted >= 0) this.DeleteRun(this.completed[deleted]);
        }

        // STT | Map | one column per currency | Time | Loot, Delete, under a frozen Total row. STT is the
        // map's order in the session. Returns the maps whose Loot or confirmed Delete was pressed, or -1.
        private (int Opened, int Deleted) DrawCurrencyTable(string id, Dictionary<string, int> totals, int rows,
            Func<int, (object Key, string Name, Dictionary<string, int> Counts, TimeSpan Time)> row, float height, bool newestFirst)
        {
            var items = this.CurrencyColumns(totals);
            // ImGui supports at most 64 columns. Preserve extra custom trackers in the last currency cell.
            int individual = items.Length <= 60 ? items.Length : 59;
            bool overflow = individual < items.Length;
            int opened = -1, deleted = -1;
            if (!ImGui.BeginTable(id, 4 + individual + (overflow ? 1 : 0),
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX,
                    new System.Numerics.Vector2(0f, Math.Max(1f, height)))) return (opened, deleted);

            ImGui.TableSetupScrollFreeze(2, 2);
            ImGui.TableSetupColumn("STT", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 2.2f);
            ImGui.TableSetupColumn(this.L("lt.col_map", "Map"), ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 14);
            for (int col = 0; col < individual; col++)
            {
                string heading = CurrencyHeading(items[col]);
                float needed = Math.Max(ImGui.CalcTextSize(heading).X,
                    ImGui.CalcTextSize(totals.GetValueOrDefault(items[col].MetadataPath).ToString()).X + 3 + ImGui.GetTextLineHeight());
                ImGui.TableSetupColumn($"{heading}##currency{col}", ImGuiTableColumnFlags.WidthFixed,
                    Math.Clamp(needed + 4, ImGui.GetFontSize() * 3, ImGui.GetFontSize() * 14));
            }

            if (overflow) ImGui.TableSetupColumn("Other", ImGuiTableColumnFlags.WidthFixed, 100);
            ImGui.TableSetupColumn(this.L("lt.col_time", "Time"), ImGuiTableColumnFlags.WidthFixed, 64);
            ImGui.TableSetupColumn("##action", ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("LootDelete").X +
                4 * ImGui.GetStyle().FramePadding.X + ImGui.GetStyle().ItemSpacing.X + 4);
            ImGui.TableHeadersRow();

            void Counts(string number, string name, Dictionary<string, int> counts)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(number);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(name);
                for (int col = 0; col < individual; col++)
                    if (ImGui.TableNextColumn() && counts.TryGetValue(items[col].MetadataPath, out int count) && count > 0)
                        DrawSessionCurrencyCount(items[col], count);
                if (!overflow || !ImGui.TableNextColumn()) return;
                for (int col = individual; col < items.Length; col++)
                    if (counts.TryGetValue(items[col].MetadataPath, out int count) && count > 0)
                        DrawSessionCurrencyCount(items[col], count);
            }

            Counts(string.Empty, "Total", totals);
            for (int i = 0; i < rows; i++)
            {
                int index = newestFirst ? rows - 1 - i : i;
                var (key, name, counts, time) = row(index);
                Counts((index + 1).ToString(), name, counts);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(FormatDuration(time));
                ImGui.TableNextColumn();
                if (ImGui.SmallButton($"{this.L("lt.loot", "Loot")}##{id}{index}")) opened = index;
                ImGui.SameLine();
                bool running = key is MapRun run && this.IsRunning(run);
                bool confirming = ReferenceEquals(this.deletePending, key) && DateTime.UtcNow < this.deletePendingUntil;
                ImGui.BeginDisabled(running);
                if (ImGui.SmallButton($"{(confirming ? "Sure?" : "Delete")}###delete{id}{index}"))
                {
                    if (confirming) deleted = index;
                    this.deletePending = confirming ? null : key;
                    this.deletePendingUntil = DateTime.UtcNow.AddSeconds(3);
                }

                ImGui.EndDisabled();
                if (running && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip("Leave this map before deleting it");
            }

            ImGui.EndTable();
            return (opened, deleted);
        }
    }
}
