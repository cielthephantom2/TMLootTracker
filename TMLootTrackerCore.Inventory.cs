namespace TMLootTracker
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Text;
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.States.InGameStateObjects;
    using GameHelper.RemoteObjects.UiElement;
    using ImGuiNET;

    public sealed partial class TMLootTrackerCore
    {
        // Game-UI scale factor applied to the bars' font and fixed metrics: the auto factor
        // (DisplaySize.Y / 1600 — the game's own UI height-scale base) times the manual UiScale knob,
        // so the overlay shrinks/grows with the HUD across resolutions instead of clipping its content.
        private float UiScaleFactor()
        {
            float auto = ImGui.GetIO().DisplaySize.Y / 1600f;
            // Apply zoom after the old resolution floor so small clients can still shrink.
            float calibration = float.IsFinite(this.Settings.UiScale) ? this.Settings.UiScale : 1.2f;
            return Math.Clamp(auto * calibration, 0.5f, 3f) * this.OverlayZoom;
        }


        private float mapBarHeight;

        private const float MapBarZoom = 1f;

        private void DrawMapBar()
        {
            var padding = ImGui.GetStyle().WindowPadding * MapBarZoom;
            var spacing = ImGui.GetStyle().ItemSpacing * MapBarZoom;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, padding);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, spacing);
            try { DrawMapBarContents(); }
            finally { ImGui.PopStyleVar(2); }
        }

        private void DrawMapBarContents()
        {
            // Anchor the strip's bottom edge to the experience-bar element (its real scaled screen rect,
            // so it tracks resolution / UI scale), on the chosen side, then lift it by BarBottomOffset so
            // it clears the bar. Falls back to the viewport bottom if the element can't be resolved.
            float anchorX, anchorY;
            if (TryGetExperienceBarRect(out var xpPos, out var xpSize))
            {
                anchorY = xpPos.Y - this.Settings.BarBottomOffset;
                anchorX = this.Settings.BarOnRight ? xpPos.X + xpSize.X : xpPos.X;
            }
            else
            {
                var vp = ImGui.GetMainViewport();
                const float margin = 8f;
                anchorX = this.Settings.BarOnRight ? vp.Pos.X + vp.Size.X - margin : vp.Pos.X + margin;
                anchorY = vp.Pos.Y + vp.Size.Y - this.Settings.BarBottomOffset;
            }

            var pivot = new System.Numerics.Vector2(this.Settings.BarOnRight ? 1f : 0f, 1f);
            ImGui.SetNextWindowPos(new System.Numerics.Vector2(anchorX, anchorY), ImGuiCond.Always, pivot);
            ImGui.SetNextWindowBgAlpha(Math.Clamp(this.Settings.BarOpacity, 0f, 1f));
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs |
                ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize |
                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoMove;
            if (!ImGui.Begin("##loottracker_bar", flags))
            {
                ImGui.End();
                return;
            }

            ImGui.SetWindowFontScale(this.UiScaleFactor() * MapBarZoom);

            string name = this.current?.Name ?? "—";
            float gap = Math.Clamp(10f * this.UiScaleFactor(), 5f * this.OverlayZoom, 14f * this.OverlayZoom) * MapBarZoom;   // space between segments
            float pad = 5f * MapBarZoom * this.OverlayZoom;    // space between an icon and its value

            ImGui.BeginGroup();
            // [map] name
            if (this.DrawInlineIcon("Map")) ImGui.SameLine(0f, pad);
            ImGui.TextUnformatted(name);

            // [time] mm:ss
            ImGui.SameLine(0f, gap);
            if (this.DrawInlineIcon("Time")) ImGui.SameLine(0f, pad);
            ImGui.TextUnformatted(FormatDuration(this.CurrentLiveTime()));


            // <n>[normal] <n>[magic] <n>[rare] <n>[unique]  — monsters slain this run, by rarity.
            if (this.Settings.ShowKills && this.current != null)
            {
                var k = this.current.Kills;
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("NormalMob", k[0]);
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("MagicMob", k[1]);
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("RareMob", k[2]);
                ImGui.SameLine(0f, gap);
                this.DrawKillStat("UniqueMob", k[3]);
            }

            ImGui.EndGroup();
            float statsWidth = ImGui.GetItemRectSize().X;
            this.mapBarHeight = ImGui.GetWindowHeight();
            ImGui.End();

            var counts = this.current?.CustomItemCounts;
            if (counts == null || !this.Settings.CustomTrackedItems.Any(item =>
                counts.TryGetValue(item.MetadataPath, out int count) && count > 0))
                return;

            float rowGap = 2f * MapBarZoom * this.OverlayZoom;
            var currencyAnchor = new System.Numerics.Vector2(anchorX, anchorY - this.mapBarHeight - rowGap);
            ImGui.SetNextWindowPos(currencyAnchor, ImGuiCond.Always, pivot);
            ImGui.SetNextWindowBgAlpha(Math.Clamp(this.Settings.BarOpacity, 0f, 1f));
            if (ImGui.Begin("##loottracker_map_currency", flags))
            {
                ImGui.SetWindowFontScale(this.UiScaleFactor() * MapBarZoom);
                this.DrawTrackedCounts(counts, statsWidth, zoom: MapBarZoom * this.OverlayZoom);
                this.DrawEstimate(counts);
                this.mapBarHeight += rowGap + ImGui.GetWindowHeight();
            }
            ImGui.End();
        }


        // Renders "<count><icon>" inline (count then the rarity icon), the layout used for the
        // kill tallies on the strip. Falls back to count-only text when the icon isn't loaded.
        private void DrawKillStat(string iconKey, int count)
        {
            ImGui.TextUnformatted(count.ToString());
            if (this.iconHandles.TryGetValue(iconKey, out var handle) && handle != IntPtr.Zero)
            {
                ImGui.SameLine(0f, 4f * MapBarZoom * this.OverlayZoom);
                var s = ImGui.GetTextLineHeight();
                ImGui.Image(handle, new System.Numerics.Vector2(s, s));
            }
        }

        // ── Compact hideout bar ──────────────────────────────────────────
        // A session readout pinned into the empty band above the bottom HUD; the sole hideout/town UI.
        // Its bottom edge sits at the same viewport line as the map strip (BarBottomOffset up from the
        // window bottom) so it clears the HUD. Its width is the user-set CompactWidth but is always
        // clamped to the experience-bar width so it can't spill past it; once narrower than the bar it's
        // pinned to the chosen side of the XP bar via the same BarOnRight knob as the map strip. A pure
        // read-out (the New-session button lives in the plugin settings now).
        private void DrawCompactBar()
        {
            float h = Math.Clamp(this.Settings.CompactHeight, 60f, 400f) * this.OverlayZoom;
            float reqW = Math.Max(this.Settings.CompactWidth, 200f) * this.OverlayZoom;
            float x, y, w, pivotX;
            if (TryGetExperienceBarRect(out var xpPos, out var xpSize))
            {
                w = Math.Min(xpSize.X, reqW);
                y = xpPos.Y - this.Settings.BarBottomOffset; // bottom edge lifted off the XP bar
                // Capped narrower than the XP bar — pin it to the chosen side of the bar.
                x = this.Settings.BarOnRight ? xpPos.X + xpSize.X : xpPos.X;
                pivotX = this.Settings.BarOnRight ? 1f : 0f;
            }
            else
            {
                var vp = ImGui.GetMainViewport();
                const float margin = 8f;
                w = Math.Min(vp.Size.X - 220f, reqW);
                x = this.Settings.BarOnRight ? vp.Pos.X + vp.Size.X - margin : vp.Pos.X + margin;
                y = vp.Pos.Y + vp.Size.Y - this.Settings.BarBottomOffset;
                pivotX = this.Settings.BarOnRight ? 1f : 0f;
            }

            ImGui.SetNextWindowPos(new System.Numerics.Vector2(x, y), ImGuiCond.Always, new System.Numerics.Vector2(pivotX, 1f));
            ImGui.SetNextWindowSize(new System.Numerics.Vector2(w, h), ImGuiCond.Always);
            ImGui.SetNextWindowBgAlpha(Math.Clamp(this.Settings.BarOpacity, 0f, 1f));
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoNav |
                ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollbar;
            if (!ImGui.Begin("##loottracker_compact", flags))
            {
                ImGui.End();
                return;
            }

            float s = this.UiScaleFactor();
            ImGui.SetWindowFontScale(s);

            var totalActive = TimeSpan.FromTicks(this.completed.Sum(run => run.ActiveTime.Ticks));
            int maps = this.completed.Count;
            TimeSpan avgTime = maps > 0 ? totalActive / maps : TimeSpan.Zero;
            float colGap = 28f * s;
            var totalCustomItems = SumCounts(this.completed.Select(run => run.CustomItemCounts));

            // Column 1 — per-map aggregates (with icons). The New-session button now lives in the
            // plugin settings, so the bar is a pure read-out and the left band is freed for the table.
            ImGui.BeginGroup();
            if (this.DrawInlineIcon("Map")) ImGui.SameLine(0f, 5f * this.OverlayZoom);
            ImGui.Text(this.LF("lt.maps", "Maps: {0}", maps));
            if (this.DrawInlineIcon("Time")) ImGui.SameLine(0f, 5f * this.OverlayZoom);
            ImGui.Text(this.LF("lt.avg_time", "AVG Time: {0}", FormatDuration(avgTime)));
            if (this.prices?.For(this.Settings.League) is { } snapshot)
            {
                this.DrawCaption("short", "Tam tinh");
                ImGui.SameLine(0f, 5f * this.OverlayZoom);
                this.DrawDivineAmount(Value(snapshot, totalCustomItems).Divine);
            }
            ImGui.EndGroup();

            ImGui.SameLine(0f, colGap);
            ImGui.BeginGroup();
            // Session: <timer> (moved here from the old controls column so each band is 3 rows).
            if (this.DrawInlineIcon("Time")) ImGui.SameLine(0f, 5f * this.OverlayZoom);
            ImGui.Text(this.LF("lt.session_timer", "Session: {0}", FormatDuration(DateTime.UtcNow - this.sessionStartUtc)));

            DrawTrackedCounts(totalCustomItems, ImGui.GetWindowWidth() * .36f, zoom: this.OverlayZoom);

            ImGui.EndGroup();

            // Column 3 — completed-map table (newest first), filling the remaining width/height.
            ImGui.SameLine(0f, colGap);
            ImGui.BeginGroup();
            if (ImGui.BeginTable("compact_runs", 2,
                    ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY,
                    new System.Numerics.Vector2(0f, Math.Max(1f, ImGui.GetContentRegionAvail().Y))))
            {
                ImGui.TableSetupColumn(this.L("lt.col_map", "Map"));
                ImGui.TableSetupColumn(this.L("lt.col_time", "Time"), ImGuiTableColumnFlags.WidthFixed, 60f * s);
                ImGui.TableHeadersRow();
                for (int i = this.completed.Count - 1; i >= 0; i--)
                {
                    var r = this.completed[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(r.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(FormatDuration(r.ActiveTime));
                }

                ImGui.EndTable();
            }

            ImGui.EndGroup();

            ImGui.End();
        }

        // Draws a loaded icon (icons\<key>.png) inline at the current text-line height so it lines up
        // with adjacent text. Returns false (drawing nothing) if the icon isn't loaded, so callers can
        // skip the trailing spacing.
        private bool DrawInlineIcon(string key)
        {
            if (!this.iconHandles.TryGetValue(key, out var handle) || handle == IntPtr.Zero)
            {
                return false;
            }

            var s = ImGui.GetTextLineHeight();
            ImGui.Image(handle, new System.Numerics.Vector2(s, s));
            return true;
        }

        // ── Soft binding to fork-only core members ───────────────────────
        // LootTracker may be loaded against a stock GameHelper whose ImportantUiElements lacks the
        // fork's additions (ExperienceBar, IsAnyLargePanelOpen). Binding to them by name via reflection
        // — rather than a direct member access — means a missing member degrades gracefully (the bar
        // anchors to the viewport instead of the XP bar; it no longer auto-hides on the Atlas) instead
        // of throwing MissingMethodException when the overlay method is JIT-compiled, which would blank
        // the whole plugin. The PropertyInfos are resolved once and cached.
        private static bool gameUiReflectionReady;
        private static PropertyInfo? expBarProp;
        private static PropertyInfo? largePanelProp;
        private static PropertyInfo? atlasProp;
        private static PropertyInfo? worldMapProp;

        private static void EnsureGameUiReflection(object gameUi)
        {
            if (gameUiReflectionReady)
            {
                return;
            }

            var t = gameUi.GetType();
            expBarProp = t.GetProperty("ExperienceBar");
            largePanelProp = t.GetProperty("IsAnyLargePanelOpen");
            // The endgame Atlas is a separate panel from the world-travel map and isn't always folded
            // into IsAnyLargePanelOpen by every fork, so we also probe these element members directly.
            atlasProp = t.GetProperty("Atlas");
            worldMapProp = t.GetProperty("WorldMapPanel");
            gameUiReflectionReady = true;
        }

        // True when a large blocking panel covers the screen (inventory / passive tree / world map /
        // endgame Atlas). We OR the core's own IsAnyLargePanelOpen (when present) with a direct check of
        // the Atlas / WorldMapPanel elements, because not every fork folds the endgame Atlas into that
        // flag. Members absent on the running core are simply skipped (compact bar just stays up).
        private static bool IsLargePanelOpen()
        {
            var gameUi = Core.States.InGameStateObject?.GameUi;
            if (gameUi == null)
            {
                return false;
            }

            EnsureGameUiReflection(gameUi);
            if (largePanelProp?.GetValue(gameUi) is bool open && open)
            {
                return true;
            }

            return IsElementVisible(atlasProp, gameUi) || IsElementVisible(worldMapProp, gameUi);
        }

        // Reads a UiElementBase-typed GameUi property by reflection and returns its IsVisible, false if
        // the member is absent / null / not a UiElementBase on the running core.
        private static bool IsElementVisible(PropertyInfo? prop, object gameUi)
        {
            return prop?.GetValue(gameUi) is UiElementBase el && el.Address != IntPtr.Zero && el.IsVisible;
        }

        // Scaled screen rect of the experience bar. Primary path resolves it by Flags fingerprint by
        // walking GameUi's UI tree ourselves (fork-independent — see TMLootTrackerCore.UiTree.cs); the
        // reflection path is a fallback for a fork that exposes GameUi.ExperienceBar directly.
        private bool TryGetExperienceBarRect(out System.Numerics.Vector2 pos, out System.Numerics.Vector2 size)
        {
            if (this.TryGetExperienceBarRectByFp(out pos, out size))
            {
                return true;
            }

            if (TryGetExperienceBarRectByReflection(out pos, out size)) return true;
            var vp=ImGui.GetMainViewport();
            if (vp.Size.X<100 || vp.Size.Y<100) return false;
            pos=vp.Pos+new System.Numerics.Vector2(8,vp.Size.Y-12);
            size=new System.Numerics.Vector2(vp.Size.X-16,4);
            return true;
        }

        // Fallback: a fork whose ImportantUiElements exposes ExperienceBar (its UiElementBase already
        // carries the scaled rect). Absent on most forks, in which case this returns false.
        private static bool TryGetExperienceBarRectByReflection(out System.Numerics.Vector2 pos, out System.Numerics.Vector2 size)
        {
            pos = default;
            size = default;
            var gameUi = Core.States.InGameStateObject?.GameUi;
            if (gameUi == null)
            {
                return false;
            }

            EnsureGameUiReflection(gameUi);
            if (expBarProp?.GetValue(gameUi) is not UiElementBase xp ||
                xp.Address == IntPtr.Zero || !xp.IsVisible)
            {
                return false;
            }

            pos = xp.Position;
            size = xp.Size;
            return size.X > 1f && size.Y > 1f;
        }

        private static readonly System.Numerics.Vector4 GreenCol = new(0.5f, 0.9f, 0.5f, 1f);
        private static readonly System.Numerics.Vector4 RedCol = new(0.9f, 0.5f, 0.5f, 1f);

        // ── Snapshot / delta ─────────────────────────────────────────────
        // Aggregated MainInventory1 contents: itemPath -> total count (stack-aware). False if unreadable.
        private bool TrySnapshotInventory(out Dictionary<string, long> snap)
        {
            snap = new Dictionary<string, long>(StringComparer.Ordinal);
            if (!this.TryReadMainInventory(out _, out _, out _, out var items))
            {
                return false;
            }

            foreach (var (path, count) in items)
            {
                snap.TryGetValue(path, out var c);
                snap[path] = c + count;
            }

            return true;
        }

        // now - baseline, per item path; only non-zero deltas are kept.
        private static Dictionary<string, long> Diff(Dictionary<string, long> now, Dictionary<string, long> baseline)
        {
            var d = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var kv in now)
            {
                baseline.TryGetValue(kv.Key, out var b);
                long delta = kv.Value - b;
                if (delta != 0) d[kv.Key] = delta;
            }

            foreach (var kv in baseline)
            {
                if (!now.ContainsKey(kv.Key)) d[kv.Key] = -kv.Value;
            }

            return d;
        }

        private static void MergeInto(Dictionary<string, long> acc, Dictionary<string, long> delta)
        {
            foreach (var kv in delta)
            {
                acc.TryGetValue(kv.Key, out var c);
                long v = c + kv.Value;
                if (v == 0) acc.Remove(kv.Key);
                else acc[kv.Key] = v;
            }
        }

        private static string LastSegment(string path)
        {
            int i = path.LastIndexOf('/');
            return i >= 0 && i < path.Length - 1 ? path[(i + 1)..] : path;
        }

        // ── Inventory raw read (self-contained; offsets documented in TMLootTrackerCore.cs) ──
        // Resolves MainInventory1 and returns the metadata path + stack count of every distinct item.
        private bool TryReadMainInventory(out IntPtr inventoryAddr, out int boxesX, out int boxesY,
            out List<(string Path, int Count)> items)
        {
            inventoryAddr = IntPtr.Zero;
            boxesX = 0;
            boxesY = 0;
            items = new List<(string, int)>();

            if (!this.EnsureProcess())
            {
                return false;
            }

            var serverData = Core.States.InGameStateObject.CurrentAreaInstance.ServerDataObject;
            if (serverData == null || serverData.Address == IntPtr.Zero)
            {
                return false;
            }

            // ServerData +0x48 -> vector<IntPtr>; element [0] is the player data block.
            if (!this.TryReadStdVector(serverData.Address + ServerDataPlayerVectorOffset, out var pdFirst, out _))
            {
                return false;
            }

            IntPtr playerData = this.ReadPtr(pdFirst);
            if (playerData == IntPtr.Zero)
            {
                return false;
            }

            // playerData +0x320 -> vector<InventoryArrayStruct> (stride 0x18).
            if (!this.TryReadStdVector(playerData + PlayerInventoriesVectorOffset, out var invFirst, out var invLast))
            {
                return false;
            }

            long count = ((long)invLast - (long)invFirst) / InventoryArrayStride;
            if (count <= 0 || count > 4096)
            {
                return false;
            }

            for (long i = 0; i < count; i++)
            {
                IntPtr entry = invFirst + (int)(i * InventoryArrayStride);
                int id = this.ReadInt(entry + InventoryArrayIdOffset);
                if (id == MainInventory1Id)
                {
                    inventoryAddr = this.ReadPtr(entry + InventoryArrayPtr0Offset);
                    break;
                }
            }

            if (inventoryAddr == IntPtr.Zero)
            {
                return false;
            }

            boxesX = this.ReadInt(inventoryAddr + InventoryTotalBoxesOffset);
            boxesY = this.ReadInt(inventoryAddr + InventoryTotalBoxesOffset + 4);

            // ItemList: vector<IntPtr> slot->invItemPtr mapping (length X*Y; Zero = empty; dups for big items).
            if (!this.TryReadStdVector(inventoryAddr + InventoryItemListOffset, out var itFirst, out var itLast))
            {
                return false;
            }

            long bytes=itLast.ToInt64()-itFirst.ToInt64();
            if (!ValidBag(boxesX,boxesY,bytes)) return false;
            var data=new byte[(int)bytes];
            if (!ReadProcessMemory(this.processHandle,itFirst,data,(nuint)data.Length,out var read) || read!=(nuint)data.Length)
                return false;
            var seen=new HashSet<IntPtr>();
            for (int i=0;i<data.Length;i+=IntPtr.Size)
            {
                var slot=(IntPtr)BitConverter.ToInt64(data,i);
                if (slot==0 || !seen.Add(slot)) continue;
                var address=this.ReadPtr(slot+InventoryItemItemOffset);
                if (!TryReadTrackedItem(address,out var key,out var amount)) return false;
                items.Add((key,amount));
            }
            return this.TryReadStdVector(inventoryAddr+InventoryItemListOffset,out var check,out var end) &&
                check==itFirst && end==itLast;
        }

        private static bool ValidBag(int x,int y,long bytes) =>
            x is >0 and <=64 && y is >0 and <=64 && bytes==(long)x*y*IntPtr.Size;

        // Item uses the host's own component lookup and string decoding.
        private static readonly ConstructorInfo? ItemConstructor=typeof(Item).GetConstructor(
            BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance,null,new[]{typeof(IntPtr)},null);

        // WorldItem already gives us the inner Item. Avoid running the UI slot validator
        // (which queries the game module for every candidate) for ground drops.
        private static Item? ReadItem(IntPtr address)
        {
            if (address == IntPtr.Zero || ItemConstructor == null) return null;
            try
            {
                if (ItemConstructor.Invoke(new object[] {address}) is not Item item || !item.IsValid ||
                    string.IsNullOrEmpty(item.Path)) return null;
                if (!ItemBases.IsKnown(item.Path) && item.TryGetComponent<Base>(out var itemBase))
                    ItemBases.Learn(item.Path, itemBase.BaseItemName);
                return item;
            }
            catch (TargetInvocationException) { return null; }
        }

        private static bool TryReadTrackedItem(IntPtr address,out string key,out int count)
        {
            key="";
            count=1;
            var item = ReadItem(address);
            if (item == null) return false;
            try
            {
                if (item.TryGetComponent<Stack>(out var stack)) count=stack.Count;
                if (count<=0) return false;
                int rarity=item.TryGetComponent<Mods>(out var mods) ? (int)mods.Rarity : 0;
                string art=rarity==3 && item.TryGetComponent<RenderItem>(out var render)
                    ? ArtIdFromDdsPath(render.ResourcePath) : "";
                key=BuildItemKey(rarity,item.Path,art);
                return true;
            }
            catch (TargetInvocationException) { return false; }
        }

        private static string ArtIdFromDdsPath(string ddsPath)
        {
            if (string.IsNullOrEmpty(ddsPath)) return string.Empty;
            var seg = LastSegment(ddsPath);
            int dot = seg.LastIndexOf('.');
            return dot > 0 ? seg[..dot] : seg;
        }

        private static string FormatDuration(TimeSpan t)
        {
            if (t.TotalHours >= 1)
            {
                return $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}";
            }

            return $"{t.Minutes:D2}:{t.Seconds:D2}";
        }

        // ── Raw process-memory helpers (mirrors RunecraftHelperCore; self-contained) ──
        private bool EnsureProcess()
        {
            int pid = (int)Core.Process.Pid;
            if (pid == 0)
            {
                if (this.handlePid != 0) this.ResetHandle();
                return false;
            }

            if (pid == this.handlePid && this.processHandle != IntPtr.Zero) return true;

            this.ResetHandle();
            this.processHandle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
            if (this.processHandle == IntPtr.Zero) return false;
            this.handlePid = pid;
            return true;
        }

        private void ResetHandle()
        {
            if (this.processHandle != IntPtr.Zero)
            {
                CloseHandle(this.processHandle);
                this.processHandle = IntPtr.Zero;
            }

            this.handlePid = 0;
            this.resolvedExpBar=IntPtr.Zero;
        }

        private IntPtr ReadPtr(IntPtr addr)
        {
            if (addr == IntPtr.Zero) return IntPtr.Zero;
            var buf = new byte[8];
            if (!ReadProcessMemory(this.processHandle, addr, buf, (uint)buf.Length, out _)) return IntPtr.Zero;
            long v = BitConverter.ToInt64(buf, 0);
            if (v < 0x10000 || v > 0x7FFFFFFFFFFF) return IntPtr.Zero;
            return (IntPtr)v;
        }

        private int ReadInt(IntPtr addr)
        {
            if (addr == IntPtr.Zero) return 0;
            var buf = new byte[4];
            if (!ReadProcessMemory(this.processHandle, addr, buf, (uint)buf.Length, out _)) return 0;
            return BitConverter.ToInt32(buf, 0);
        }

        private bool TryReadStdVector(IntPtr addr, out IntPtr first, out IntPtr last)
        {
            first = IntPtr.Zero;
            last = IntPtr.Zero;
            var buf = new byte[16];
            if (!ReadProcessMemory(this.processHandle, addr, buf, (uint)buf.Length, out _)) return false;
            first = (IntPtr)BitConverter.ToInt64(buf, 0);
            last = (IntPtr)BitConverter.ToInt64(buf, 8);
            if (first == IntPtr.Zero) return false;
            ulong f = (ulong)(long)first;
            if (f < 0x10000 || f > 0x7FFFFFFFFFFFul) return false;
            if ((long)last < (long)first) return false;
            return true;
        }

        // Null-terminated ASCII string (used for component names).
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint dwSize, out nuint lpNumberOfBytesRead);
    }
}
