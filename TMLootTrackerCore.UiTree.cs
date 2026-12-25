namespace TMLootTracker
{
    using System;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using GameHelper;
    using GameHelper.Plugin;
    using GameOffsets.Objects.UiElement;

    public sealed partial class TMLootTrackerCore
    {
        private static readonly uint[] ExpBarFingerprints = { 0x005026F1, 0x004426F3 };
        private static readonly int UiChildrenOffset = (int)Marshal.OffsetOf<UiElementBaseOffset>(nameof(UiElementBaseOffset.ChildrensPtr));
        private static readonly int UiSelfOffset = (int)Marshal.OffsetOf<UiElementBaseOffset>(nameof(UiElementBaseOffset.Self));
        private static readonly int UiFlagsOffset = (int)Marshal.OffsetOf<UiElementBaseOffset>(nameof(UiElementBaseOffset.Flags));
        private const uint UiIsVisibleMask=0x800;
        private IntPtr resolvedExpBar;
        private DateTime nextExpBarResolveUtc=DateTime.MinValue;

        private bool TryReadFlagsRaw(IntPtr addr,out uint flags)
        {
            flags=(uint)this.ReadInt(addr+UiFlagsOffset);
            return flags!=0;
        }

        private bool TryGetExperienceBarRectByFp(out Vector2 pos,out Vector2 size)
        {
            pos=size=default;
            if (!this.EnsureProcess()) return false;
            var address=this.GetExperienceBarAddress();
            return address!=IntPtr.Zero && PluginUiElementReflection.TryGetAbsoluteRect(address,out pos,out size)
                && size.X>50 && size.Y>2;
        }

        // Cache the resolved address; revalidate it cheaply each call (Self self-pointer + terminal fp)
        // and only re-walk the tree on a throttle when it goes stale (e.g. after a zone transition
        // tears the UI down and rebuilds it).
        private IntPtr GetExperienceBarAddress()
        {
            if (this.resolvedExpBar != IntPtr.Zero)
            {
                if (this.ReadPtr(this.resolvedExpBar + UiSelfOffset) == this.resolvedExpBar &&
                    this.TryReadFlagsRaw(this.resolvedExpBar, out var f) &&
                    (f & ~UiIsVisibleMask) == (ExpBarFingerprints[^1] & ~UiIsVisibleMask))
                {
                    return this.resolvedExpBar;
                }

                this.resolvedExpBar = IntPtr.Zero;
            }

            var now = DateTime.UtcNow;
            if (now < this.nextExpBarResolveUtc)
            {
                return IntPtr.Zero;
            }

            this.nextExpBarResolveUtc = now.AddMilliseconds(500);
            var gameUi = Core.States.InGameStateObject?.GameUi?.Address ?? IntPtr.Zero;
            if (gameUi == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            this.resolvedExpBar = this.WalkFp(gameUi, ExpBarFingerprints, 0);
            return this.resolvedExpBar;
        }

        // Recursive backtracking fingerprint walk: at `step`, scan `parentAddr`'s children for ones
        // whose Flags (IsVisible bit masked) match fps[step], trying visible candidates before invisible
        // ones, and recurse until a branch reaches a valid experience bar at the bottom.
        private IntPtr WalkFp(IntPtr parentAddr, uint[] fps, int step)
        {
            if (step == fps.Length)
            {
                return this.IsExperienceBar(parentAddr) ? parentAddr : IntPtr.Zero;
            }

            if (!this.TryReadStdVector(parentAddr + UiChildrenOffset, out var first, out var last))
            {
                return IntPtr.Zero;
            }

            long n = ((long)last - (long)first) / 8;
            if (n <= 0 || n > 4000)
            {
                return IntPtr.Zero;
            }

            uint target = fps[step] & ~UiIsVisibleMask;
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantVisible = pass == 0;
                for (int i = 0; i < n; i++)
                {
                    var childAddr = this.ReadPtr(first + (nint)(i * 8));
                    if (childAddr == IntPtr.Zero || !this.TryReadFlagsRaw(childAddr, out var flags))
                    {
                        continue;
                    }

                    if ((flags & ~UiIsVisibleMask) != target)
                    {
                        continue;
                    }

                    if (((flags & UiIsVisibleMask) != 0) != wantVisible)
                    {
                        continue;
                    }

                    var deeper = this.WalkFp(childAddr, fps, step + 1);
                    if (deeper != IntPtr.Zero)
                    {
                        return deeper;
                    }
                }
            }

            return IntPtr.Zero;
        }

        private bool IsExperienceBar(IntPtr addr) =>
            PluginUiElementReflection.TryGetAbsoluteRect(addr,out _,out var size) && size.X>50 && size.Y>2;
    }
}
