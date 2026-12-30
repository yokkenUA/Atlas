using GameOffsets.Natives;
using GameOffsets.Objects.UiElement;
using System;
using System.Runtime.InteropServices;

namespace Atlas
{
    /// <summary>
    ///     Struct UiElement — thin wrapper over UiElementBaseOffset with helpers to walk
    ///     children and reinterpret a child as an AtlasNode.
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Pack = 1)]
    public struct UiElement
    {
        [FieldOffset(0x000)] public UiElementBaseOffset UiElementBase;

        private static readonly Func<uint, bool> IsVisibleBit = UiElementBaseFuncs.IsVisibleChecker;
        // Sanity cap only. The atlas node list passed 10000 children on a well-explored atlas
        // (10927 live, 2026-12-23): with the old 10000 cap it read as EMPTY, the panel walk fell
        // through to a hidden sibling and the whole overlay went blank. Matches DrawUI's 100000 (user call).
        private const int MaxChildren = 100000;

        private static int CountFromSnapshot(in StdVector vector)
        {
            if (vector.First == IntPtr.Zero || vector.Last == IntPtr.Zero)
                return 0;

            long bytes = vector.Last.ToInt64() - vector.First.ToInt64();
            if (bytes <= 0)
                return 0;

            int stride = IntPtr.Size;
            if ((bytes % stride) != 0)
                return 0;

            long count = bytes / stride;
            if (count <= 0 || count > MaxChildren)
                return 0;

            return (int)count;
        }

        public readonly int Length
        {
            get
            {
                var vector = UiElementBase.ChildrensPtr;
                return CountFromSnapshot(vector);
            }
        }

        public readonly bool IsVisible => IsVisibleBit(UiElementBase.Flags);

        public readonly UiElement GetChild(int index)
        {
            var address = GetChildAddress(index);
            return address == IntPtr.Zero ? default : Atlas.Read<UiElement>(address);
        }

        public readonly IntPtr GetChildAddress(int index)
        {
            var vector = UiElementBase.ChildrensPtr;
            int count = CountFromSnapshot(in vector);
            if ((uint)index >= (uint)count)
                return IntPtr.Zero;

            int stride = IntPtr.Size;
            var slot = IntPtr.Add(vector.First, index * stride);

            return Atlas.Read<IntPtr>(slot);
        }

        public readonly AtlasNode GetAtlasNode(int index)
        {
            var address = GetChildAddress(index);
            return address == IntPtr.Zero ? default : AtlasNode.Load(address);
        }

        public readonly uint Flags => UiElementBase.Flags;
    }

    /// <summary>
    ///     One node on the PoE2 endgame atlas (verified live for 0.5.x — 2026-06).
    ///
    ///     The atlas-node UiElement no longer carries map data inline (the 0.4.x layout where
    ///     NodeName / Flags / BiomeId lived at +0x270 / +0x290 / +0x293 is gone). Instead all
    ///     per-node map data is reached via a side allocation:
    ///
    ///         A = *(node + 0x10)         (Children StdVector .First — heap allocation larger
    ///                                     than the declared 1-element vec; game uses the tail
    ///                                     as per-node metadata storage)
    ///         B = *(A + 0x20)            (per-node data block, ~0x300 bytes)
    ///         C = *(B + 0x290)           (EndgameMaps.dat row wrapper; 0.5.5, was 0x2A0 -- which
    ///                                     now lands on the node's OTHER dat row, an atlas passive,
    ///                                     yielding a real-looking id from the wrong table)
    ///
    ///     Resolved fields:
    ///         MapId         = *(C + 0x00) → wstring header → buffer @ +0x00 (UTF-16, null-term)
    ///         Flavor text   = *(C + 0x20) → UTF-16 buffer
    ///         Completion    = *(C + 0x10) as int64 (≥ 2 → completed at least once)
    ///         BiomeId       = byte at B + 0x2CE  (0.5.5 had 0x2BE; 2026-11-07 back to 0x2CE)
    ///                         (0=Water, 1=Mountain, 2=Grass, 3=Forest, 4=Swamp, 5=Desert,
    ///                          6=Ezomyte City, 7=Faridun City, 8=Vaal City, 9=Breach City,
    ///                          10=Ocean, 11=Island, 12=Oriath City — matches biome.json)
    ///         LockStatus    = int32 at B + 0x2DC (-1 = locked / inaccessible; ≥ 0 = unlocked)
    ///         Grid coords   = node + 0x320 (x), node + 0x324 (y)  (0.5.5 had 0x310; 2026-11-07 back to 0x320)
    ///
    ///     This struct is not a memory layout — it's a snapshot read once per node per frame.
    /// </summary>
    public struct AtlasNode
    {
        public IntPtr Address;
        public UiElementBaseOffset UiElementBase;
        public string MapId;
        public byte BiomeId;
        public AtlasNodeState State;
        public StdTuple2D<int> GridPosition;
        // Accessible bit set but the gate byte still 0: a locked gated node (boss/special) that the
        // status byte alone reports as runnable. Reads as None; routes must not pass through it.
        public bool GateLocked;

        public readonly bool IsAccessible => State == AtlasNodeState.AccessibleNow || State == AtlasNodeState.CompletedBase;
        public readonly bool IsNotAccessible => !IsAccessible;
        public readonly bool IsCompleted => State == AtlasNodeState.CompletedBase;
        public static bool IsFailedAttempt => false;

        /// <summary>
        ///     The map identifier — currently the internal MapId (e.g. "MapBurialBog"). The
        ///     player-facing display name with spaces lives in a localization layer not reachable
        ///     from the atlas-node UI tree; joining with maps.json by MapId yields it.
        /// </summary>
        public readonly string MapName => MapId ?? string.Empty;

        // Per-node data block (B) field offsets, verified live for PoE2 0.5.x (FOUND.md).
        // Status byte at B+0x2CF (right after BiomeId), bits found via --status-scan:
        // 0.5.5: 0x2CF -> 0x2BF. The stale slot sits inside the `*(u64*)(node+0x32E) = -1` the widget
        // ctor writes, so it read 0xFF -- every node "completed and accessible".
        internal const int StatusByteOffset = 0x2F7;      // 1.0: B+0x2F7 (node+0x357)      // 2026-11-07 patch: +0x10 (0x2BF -> 0x2CF), verified live
        internal const int GridOffset = 0x348;         // 1.0: 0x320 -> 0x348         // node-relative (2026-11-07: 0x310 -> 0x320; 0.5.5 had moved it 0x320 -> 0x310)
        internal const int BiomeIdOffset = 0x2F6;      // 1.0: B+0x2F6 (node+0x356)      // B-relative (2026-11-07: 0x2BE -> 0x2CE; 0.5.5 had moved it 0x2CE -> 0x2BE)
        internal const int MapRowPtrOffset = 0x2B0;    // 1.0: B+0x2B0 (node+0x310)    // B-relative (0.5.5; was 0x2A0)
        // B+0x303 (node+0x363): 0x01 on every accessible/completed node (live 1.0 hf4, 2026-12-21: 55/55);
        // 0 on a locked gated node even when its accessible bit is set (user report: Crux of Nothingness
        // routes). On locked plain nodes it holds unrelated values (0x5B/0xD1), so only "== 0" is used.
        internal const int GateByteOffset = 0x303;
        private const byte AccessibleBit = 0x01;      // bit 0 = unlocked / accessible (also set on completed)
        private const byte CompletedBit = 0x02;       // bit 1 = completed at least once
        // The other bits, from the client's node content-icon builder (Ghidra 1.0c hf5, 140cbfff0;
        // live 1.0.1 hf8: bit 0x04 on 4 nodes the player saw corrupted, clear on 3 clean neighbours):
        //   0x04 corrupted        -> "Corrupted" icon (or "Sanctified" when B+0x2FD is set), unless the
        //                            node is completed-only (state 2) or a nexus
        //   0x08 corruption nexus -> "CorruptionNexus" icon ("Area contains a Corrupted Boss")
        //   0x10 powerful map boss (the ctor turns it into a badge-vector entry; read elsewhere)
        private const byte CorruptedBit = 0x04;
        private const byte NexusBit = 0x08;
        // B+0x2FD (node+0x35D): bit 0 of the cell's flag byte; on a corrupted node = cleansed.
        internal const int SanctifiedOffset = 0x2FD;

        // Gate check for a node whose state came from elsewhere (core AtlasMaps): true when the
        // gate byte is 0, i.e. an "accessible" state must not be trusted.
        public static bool ReadGateClosed(IntPtr nodeAddr)
        {
            var a = Atlas.Read<IntPtr>(IntPtr.Add(nodeAddr, 0x10));
            var b = a == IntPtr.Zero ? IntPtr.Zero : Atlas.Read<IntPtr>(IntPtr.Add(a, 0x20));
            return b != IntPtr.Zero && Atlas.Read<byte>(IntPtr.Add(b, GateByteOffset)) == 0;
        }

        // Corruption contents of a node, decided the way the client picks its icons:
        // 1 = Corruption, 2 = Cleansed, 4 = Corrupted Nexus (bit set).
        public static int ReadCorruption(IntPtr nodeAddr)
        {
            if (nodeAddr == IntPtr.Zero)
                return 0;
            var a = Atlas.Read<IntPtr>(IntPtr.Add(nodeAddr, 0x10));
            var b = a == IntPtr.Zero ? IntPtr.Zero : Atlas.Read<IntPtr>(IntPtr.Add(a, 0x20));
            if (b == IntPtr.Zero)
                return 0;
            byte s = Atlas.Read<byte>(IntPtr.Add(b, StatusByteOffset));
            if ((s & (CorruptedBit | NexusBit)) == 0)
                return 0;
            int r = (s & NexusBit) != 0 ? 4 : 0;
            int state = (s & CompletedBit) + (s & AccessibleBit);
            if (state != 2 && (s & CorruptedBit) != 0)
            {
                if (Atlas.Read<byte>(IntPtr.Add(b, SanctifiedOffset)) != 0)
                    r |= 2;
                else if ((s & NexusBit) == 0)
                    r |= 1;
            }

            return r;
        }

        public static AtlasNode Load(IntPtr nodeAddr)
        {
            var node = new AtlasNode { Address = nodeAddr };
            if (nodeAddr == IntPtr.Zero)
                return node;

            node.UiElementBase = Atlas.Read<UiElementBaseOffset>(nodeAddr);

            // Grid coords (per-node, stable offset).
            // TODO(review 2026-06): reviewer says grid coords already live in the UiElement base
            // struct, so the ad-hoc grid read is unnecessary — replace with a named field on
            // UiElementBaseOffset once the exact offset is confirmed in Ghidra.
            node.GridPosition = Atlas.Read<StdTuple2D<int>>(IntPtr.Add(nodeAddr, GridOffset));

            // Walk the chain into the per-node data block (B).
            var a = Atlas.Read<IntPtr>(IntPtr.Add(nodeAddr, 0x10));
            if (a == IntPtr.Zero)
                return node;

            var b = Atlas.Read<IntPtr>(IntPtr.Add(a, 0x20));
            if (b == IntPtr.Zero)
                return node;

            node.BiomeId = Atlas.Read<byte>(IntPtr.Add(b, BiomeIdOffset));

            // Both node states come from the status byte at B+0x2CF, each bit found via Research's
            // --status-scan (bit-scan over labelled nodes for the bit that perfectly separates the
            // groups — avoids the per-sample overfit that sank earlier guesses):
            //   bit 0x02 (completed)  : 11 known-completed vs 27 not — sole separating bit.
            //   bit 0x01 (accessible) : 2 accessible vs 14 not — sole separating bit; set on
            //                           accessible AND completed nodes.
            // Accessible-bit replaces the old "lock (B+0x2DC) == -1" test, which missed Breach-
            // region nodes (gated in-game yet lock != -1, so they wrongly showed as accessible).
            // TODO: a "failed" state exists (accessible map the player failed) — sample it to see
            // whether another bit of this byte encodes it.
            byte status = Atlas.Read<byte>(IntPtr.Add(b, StatusByteOffset));
            bool completed = (status & CompletedBit) != 0;
            bool accessible = (status & AccessibleBit) != 0;
            if (accessible && !completed && Atlas.Read<byte>(IntPtr.Add(b, GateByteOffset)) == 0)
            {
                accessible = false;
                node.GateLocked = true;
            }

            var c = Atlas.Read<IntPtr>(IntPtr.Add(b, MapRowPtrOffset));
            if (c != IntPtr.Zero)
            {
                // wrapper +0x00 → wstring header; header +0x00 → null-terminated UTF-16 buffer
                var hdr = Atlas.Read<IntPtr>(c);
                if (hdr != IntPtr.Zero)
                {
                    var buf = Atlas.Read<IntPtr>(hdr);
                    if (buf != IntPtr.Zero)
                        node.MapId = Atlas.ReadWideString(buf, 64);
                }
            }

            // Completed takes priority (a finished map reads as completed even though its
            // accessible bit is also set); then accessible → AccessibleNow; else not accessible.
            node.State = completed
                ? AtlasNodeState.CompletedBase
                : accessible
                    ? AtlasNodeState.AccessibleNow
                    : AtlasNodeState.None;

            return node;
        }
    }

    /// <summary>
    ///     Enum AtlasNodeState — encodes the three observable states a node can have on the
    ///     endgame atlas overlay.
    /// </summary>
    [Flags]
    public enum AtlasNodeState : ushort
    {
        /// <summary>Not unlocked yet (path not cleared, behind a quest / gate).</summary>
        None                = 0x0000,

        /// <summary>Unlocked but not completed.</summary>
        AccessibleNow       = 0x0001,

        /// <summary>Completed at least once.</summary>
        CompletedBase       = 0x0002,

        /// <summary>Attempted and failed — map can no longer be re-run (impassable for routing).</summary>
        Failed              = 0x0004,
    }
}
