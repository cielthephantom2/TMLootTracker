namespace TMLootTracker
{
    using System;
    using System.Collections.Generic;
    using System.Numerics;
    using ImGuiNET;

    public sealed partial class TMLootTrackerCore
    {
        private sealed class PickupToast
        {
            public CustomTrackedItem Item = new();
            public long Count;
            public DateTime ShownUtc;  // when it became visible (fade timer base); set on promotion
        }

        private const int MaxVisibleToasts = 3;
        private const int MaxPendingToasts = 30;   // hard cap so a loot explosion can't grow the queue unbounded
        private const float ToastFadeSec = 0.6f;   // trailing fade portion of a toast's lifetime

        private readonly List<PickupToast> activeToasts = new();
        private readonly Queue<PickupToast> pendingToasts = new();

        private void ClearPickupToasts()
        {
            this.activeToasts.Clear();
            this.pendingToasts.Clear();
        }

        private void DetectPickups(Dictionary<string, long> snap)
        {
            if (this.prevSnapshot == null)
            {
                return;
            }

            foreach (var kv in snap)
            {
                this.prevSnapshot.TryGetValue(kv.Key, out var before);
                long gained = kv.Value - before;
                if (gained <= 0)
                {
                    continue;
                }

                var tracked = FindTracked(SplitItemKey(kv.Key).path);
                if (tracked != null) this.EnqueuePickup(tracked, gained);
            }
        }

        // Merge into an existing toast for the same item (refreshing its timer) if one is live; else add
        // a new toast — visible if there's a free slot, queued otherwise.
        private void EnqueuePickup(CustomTrackedItem item, long count)
        {
            var now = DateTime.UtcNow;

            foreach (var t in this.activeToasts)
            {
                if (t.Item.Matches(item.MetadataPath))
                {
                    t.Count += count;
                    t.ShownUtc = now; // re-arm the fade so the merged pickup stays visible
                    return;
                }
            }

            foreach (var t in this.pendingToasts)
            {
                if (t.Item.Matches(item.MetadataPath))
                {
                    t.Count += count;
                    return;
                }
            }

            var toast = new PickupToast { Item = item, Count = count };
            if (this.activeToasts.Count < MaxVisibleToasts)
            {
                toast.ShownUtc = now;
                this.activeToasts.Add(toast);
            }
            else if (this.pendingToasts.Count < MaxPendingToasts)
            {
                this.pendingToasts.Enqueue(toast);
            }
        }

        // Expire finished toasts, promote queued ones into freed slots, then render the stack as a single
        // bottom-anchored window sitting just above the map strip (same side as the bars). Each row fades
        // independently over its last ToastFadeSec; the window background tracks the brightest row.
        private void DrawPickupToasts()
        {
            if (this.activeToasts.Count == 0 && this.pendingToasts.Count == 0)
            {
                return;
            }

            if (IsLargePanelOpen())
            {
                return;
            }

            var now = DateTime.UtcNow;
            float life = Math.Clamp(this.Settings.NotifyDurationSec, 1f, 6f);
            this.activeToasts.RemoveAll(t => (now - t.ShownUtc).TotalSeconds >= life);
            while (this.activeToasts.Count < MaxVisibleToasts && this.pendingToasts.Count > 0)
            {
                var t = this.pendingToasts.Dequeue();
                t.ShownUtc = now;
                this.activeToasts.Add(t);
            }

            if (this.activeToasts.Count == 0)
            {
                return;
            }

            if (!this.TryGetExperienceBarRect(out var xpPos, out var xpSize))
            {
                return;
            }

            float s = this.UiScaleFactor();

            float stripClear = this.mapBarHeight + ImGui.GetStyle().ItemSpacing.Y;
            float anchorX = this.Settings.BarOnRight ? xpPos.X + xpSize.X : xpPos.X;
            float anchorY = xpPos.Y - this.Settings.BarBottomOffset - stripClear;
            var pivot = new Vector2(this.Settings.BarOnRight ? 1f : 0f, 1f);

            float maxAlpha = 0f;
            foreach (var t in this.activeToasts)
            {
                maxAlpha = Math.Max(maxAlpha, ToastAlpha(t, now, life));
            }

            ImGui.SetNextWindowPos(new Vector2(anchorX, anchorY), ImGuiCond.Always, pivot);
            ImGui.SetNextWindowBgAlpha(Math.Clamp(this.Settings.BarOpacity, 0f, 1f) * maxAlpha);
            const ImGuiWindowFlags flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs |
                ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.AlwaysAutoResize |
                ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoMove;
            if (!ImGui.Begin("##loottracker_toasts", flags))
            {
                ImGui.End();
                return;
            }

            ImGui.SetWindowFontScale(s);


            // Oldest on top; newest at the bottom (closest to the strip). Bottom-pivot auto-resize grows
            // the window upward as rows are added, so the stack visually rises off the strip.
            foreach (var t in this.activeToasts)
            {
                float a = ToastAlpha(t, now, life);


                ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * a);
                DrawTrackedCount(t.Item, t.Count, tooltip: false, zoom: this.OverlayZoom);
                ImGui.PopStyleVar();

            }

            ImGui.End();
        }

        private static float ToastAlpha(PickupToast t, DateTime now, float life)
        {
            float age = (float)(now - t.ShownUtc).TotalSeconds;
            if (age <= life - ToastFadeSec)
            {
                return 1f;
            }

            return Math.Clamp((life - age) / ToastFadeSec, 0f, 1f);
        }

    }
}
