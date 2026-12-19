namespace Atlas
{
    using GameHelper;
    using GameHelper.RemoteEnums;
    using GameHelper.RemoteObjects.Components;
    using GameOffsets.Natives;
    using GameOffsets.Objects.UiElement;
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Numerics;
    using System.Runtime.InteropServices;

    // One deployment entry of the battle struct (own at +0x228, enemy at +0x240; 1.0 hf4).
    [StructLayout(LayoutKind.Explicit, Size = 0x28)]
    internal struct ConqEntry
    {
        [FieldOffset(0x00)] public byte Row;       // 0 back, 1 front
        [FieldOffset(0x01)] public byte Col;       // 0 = rightmost on screen
        [FieldOffset(0x08)] public IntPtr Record;  // troop-type record: +0 u16 row index, +0x58 -> Id (UTF-16)
        [FieldOffset(0x10)] public int Count;
    }

    internal sealed class ConqPlaced
    {
        public int Row, Col, Index, Count;
        public string Id;
        public ConqTroop T;
    }

    internal sealed class ConqCard
    {
        public IntPtr Address;   // army card element (rect is computed per frame)
        public string Id;
        public int Count;
        public bool Placed;
        public ConqTroop T;
    }

    internal sealed class ConqBattle
    {
        public int Rows, Cols;
        public Vector2 OwnPt, EnemyPt;           // battle+0x218 / +0x220: team anchor points (logical grid)
        public int CellLen, CellWid, GapRow, GapCol; // battle+0x1F0..+0x1FC: cell size along/across the facing axis, gaps
        public bool GeometryOk;                  // anchors and cell sizes are sane
        public List<ConqPlaced> Enemy = new();
        public List<ConqPlaced> Own = new();
        public List<ConqCard> Roster;            // null = army panel not found
        public IntPtr PanelAddress;              // GameUi[119][5]
        public bool SiegeVisible;
        public int SiegeSlot = -1;               // row * cols + col reserved for the siege weapon (battle+0x290..0x292), -1 none
        public string Sig;                       // enemy + cols + sorted roster; unchanged by placement
        public string Fail;                      // last reason the read failed (debug)
    }

    public sealed partial class Atlas
    {
        private const int ConqBattleOffset = 0x28C0;
        private const int ConqEnemyVecOffset = 0x240, ConqOwnVecOffset = 0x228, ConqRowsOffset = 0x1E8, ConqColsOffset = 0x1EC;
        private const int ConqPortraitDataOffset = 0x2D8;
        private const int ConqSiegeCellOffset = 0x290;   // u8 row, u8 col, u8 active (fn 140599540 / AddPlacement)
        private const int ConqOwnPtOffset = 0x218, ConqEnemyPtOffset = 0x220, ConqCellOffset = 0x1F0;
        private const int ConqArmyPanelChild = 5;   // deployment window child holding the army panel

        // The battle is drawn by its own orthographic camera (camera node set by ConquerorsBattleWindow:
        // look-at = battle centre, offset (-1000,-1000,-1600), zoom 2.75..10), not by the player camera
        // GameHelper projects with. WorldData+0x460 = active camera object; +0xF0 = view*projection,
        // +0x260/+0x264 viewport size, +0x268/+0x26C viewport origin (1.0 hf4, camera ray fn 1413ca1e0).
        private const int ConqActiveCameraOffset = 0x460, ConqCamMatrixOffset = 0xF0, ConqCamViewportOffset = 0x260;

        // Drawn square relative to the logical cell (the game's dashed box is smaller than the cell).
        private const float ConqSquareAcrossFrac = 0.8f, ConqSquareAlongFrac = 0.6f;

        private Matrix4x4 conqCamMatrix;
        private Vector4 conqCamViewport;        // x, y, width, height
        private bool conqCamOk;

        private Dictionary<int, ConqTroop> conqByRow;
        private Dictionary<string, ConqTroop> conqById;
        private bool conqDataTried;
        private readonly HashSet<string> conqWarned = new();

        private ConqBattle conqBattle;
        private long conqNextReadTicks;
        private string conqLastFail = string.Empty;

        // json/conquerors.json (gen_conquerors.py) loaded once, lazily.
        private bool ConqEnsureData()
        {
            if (conqByRow != null)
                return true;
            if (conqDataTried)
                return false;
            conqDataTried = true;
            try
            {
                var path = Path.Join(DllDirectory, "json", "conquerors.json");
                var file = JsonConvert.DeserializeObject<ConqFile>(File.ReadAllText(path));
                var byRow = new Dictionary<int, ConqTroop>();
                var byId = new Dictionary<string, ConqTroop>(StringComparer.Ordinal);
                foreach (var t in file.Troops)
                {
                    t.Prepare();
                    byRow[t.Row] = t;
                    if (!string.IsNullOrEmpty(t.Id))
                        byId[t.Id] = t;
                }
                var recruits = new Dictionary<int, ConqRecruitRow>();
                foreach (var r in file.Recruits ?? Array.Empty<ConqRecruitRow>())
                    recruits[r.Row] = r;
                conqRecruitByRow = recruits;
                conqById = byId;
                conqByRow = byRow;
                return true;
            }
            catch (Exception ex)
            {
                conqDataError = ex.GetType().Name + ": " + ex.Message;
                this.Logger.Warning("Conquerors troop data failed to load: " + ex.Message);
                return false;
            }
        }

        private string conqDataError;
        private string conqRosterFail;   // why ConqReadRoster left Roster null (diagnostics)
        private int conqRosterEmptySlots;
        // Troop ids read from game memory that conquerors.json does not know (stale json after a patch).
        private readonly HashSet<string> conqUnknownIds = new(StringComparer.Ordinal);

        private void ConqNoteUnknownId(string id, string where)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 96 || conqUnknownIds.Count >= 16)
                return;
            foreach (char ch in id)
                if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '/' || ch == '.'))
                    return;   // garbage from a mis-matched element, not a real id
            conqUnknownIds.Add(where + ":" + id);
        }

        private sealed class ConqFile
        {
            public int Version;
            public ConqTroop[] Troops = Array.Empty<ConqTroop>();
            public ConqRecruitRow[] Recruits = Array.Empty<ConqRecruitRow>();
        }

        private void ConqWarnOnce(string key, string message)
        {
            if (conqWarned.Add(key))
                this.Logger.Warning(message);
        }

        // True while the player stands in a Conquerors battle area.
        private static bool ConqInBattleArea()
        {
            var states = Core.States;
            if (states.GameCurrentState != GameStateTypes.InGameState)
                return false;
            var id = states.InGameStateObject.CurrentWorldInstance.AreaDetails.Id;
            return id != null && id.StartsWith("Conquerors_", StringComparison.Ordinal);
        }

        // Re-reads the battle at most every 100 ms; returns the last good state (null outside a battle).
        private ConqBattle ConqPoll()
        {
            if (!ConqInBattleArea())
            {
                conqBattle = null;
                return null;
            }
            long now = Stopwatch.GetTimestamp();
            if (now < conqNextReadTicks)
                return conqBattle;
            conqNextReadTicks = now + Stopwatch.Frequency / 10;
            conqBattle = ConqReadBattle();
            return conqBattle;
        }

        private ConqBattle ConqReadBattle()
        {
            if (!ConqEnsureData())
            {
                conqLastFail = "troop data missing";
                return null;
            }
            EnsureProcessHandle();
            var sd = Core.States.InGameStateObject.CurrentAreaInstance.ServerDataObject.Address;
            if (sd == IntPtr.Zero)
            {
                conqLastFail = "no ServerData";
                return null;
            }
            var battle = Read<IntPtr>(IntPtr.Add(sd, ConqBattleOffset));
            if (battle == IntPtr.Zero)
            {
                conqLastFail = "no battle struct";
                return null;
            }
            // The deployment window (GameUi[119]) is hidden once the battle starts; nothing to plan then.
            var gameUiAddr = Core.States.InGameStateObject.GameUi.Address;
            var window = gameUiAddr == IntPtr.Zero ? IntPtr.Zero : ConqFindWindow(gameUiAddr);
            if (window == IntPtr.Zero || !Read<UiElement>(window).IsVisible)
            {
                conqLastFail = "deployment window hidden";
                return null;
            }
            int rows = Read<int>(IntPtr.Add(battle, ConqRowsOffset));
            int cols = Read<int>(IntPtr.Add(battle, ConqColsOffset));
            if (rows != 2 || cols < 2 || cols > 4)
            {
                conqLastFail = $"bad grid {rows}x{cols}";
                return null;
            }
            var state = new ConqBattle { Rows = rows, Cols = cols };
            state.OwnPt = new Vector2(Read<int>(IntPtr.Add(battle, ConqOwnPtOffset)), Read<int>(IntPtr.Add(battle, ConqOwnPtOffset + 4)));
            state.EnemyPt = new Vector2(Read<int>(IntPtr.Add(battle, ConqEnemyPtOffset)), Read<int>(IntPtr.Add(battle, ConqEnemyPtOffset + 4)));
            state.CellLen = Read<int>(IntPtr.Add(battle, ConqCellOffset));
            state.CellWid = Read<int>(IntPtr.Add(battle, ConqCellOffset + 4));
            state.GapRow = Read<int>(IntPtr.Add(battle, ConqCellOffset + 8));
            state.GapCol = Read<int>(IntPtr.Add(battle, ConqCellOffset + 12));
            state.GeometryOk = (state.EnemyPt - state.OwnPt).LengthSquared() > 1f
                && state.CellLen is > 0 and < 2000 && state.CellWid is > 0 and < 2000
                && state.GapRow is >= 0 and < 2000 && state.GapCol is >= 0 and < 2000;
            if (!ConqReadEntries(battle, ConqEnemyVecOffset, cols, state.Enemy)
                || !ConqReadEntries(battle, ConqOwnVecOffset, cols, state.Own))
            {
                conqLastFail = "bad deployment vector";
                return null;
            }
            var siege = Read<uint>(IntPtr.Add(battle, ConqSiegeCellOffset));
            int sRow = (int)(siege & 0xFF), sCol = (int)((siege >> 8) & 0xFF);
            if (((siege >> 16) & 0xFF) != 0 && sRow < rows && sCol < cols)
                state.SiegeSlot = sRow * cols + sCol;
            ConqReadRoster(state, window);
            state.Sig = ConqSignature(state);
            conqLastFail = string.Empty;
            return state;
        }

        // Logical grid position of a cell centre, the game's own layout (battle grid fn 142b65820):
        // along = (row - (rows-1)) * (gapRow+cellLen) - cellLen/2, mirrored for the enemy;
        // across = col * (gapCol+cellWid) - (cols-1) * (gapCol+cellWid) / 2. Col 0 is the rightmost on screen.
        private static Vector2 ConqSlotGrid(ConqBattle s, bool own, int row, int col)
        {
            int along = (row - (s.Rows - 1)) * (s.GapRow + s.CellLen) - (s.CellLen >> 1);
            int across = col * (s.GapCol + s.CellWid) - (((s.Cols - 1) * (s.GapCol + s.CellWid)) >> 1);
            var pt = own ? s.OwnPt : s.EnemyPt;
            return new Vector2(pt.X + (own ? along : -along) + 0.5f, pt.Y + across + 0.5f);
        }

        // Reads the active (battle) camera once per frame; false = no usable camera, ground marks are skipped.
        private bool ConqUpdateCamera()
        {
            conqCamOk = false;
            var wd = Core.States.InGameStateObject.CurrentWorldInstance.Address;
            if (wd == IntPtr.Zero)
                return false;
            var cam = Read<IntPtr>(IntPtr.Add(wd, ConqActiveCameraOffset));
            if (cam == IntPtr.Zero)
                return false;
            var m = Read<Matrix4x4>(IntPtr.Add(cam, ConqCamMatrixOffset));
            int w = Read<int>(IntPtr.Add(cam, ConqCamViewportOffset));
            int h = Read<int>(IntPtr.Add(cam, ConqCamViewportOffset + 4));
            int x = Read<int>(IntPtr.Add(cam, ConqCamViewportOffset + 8));
            int y = Read<int>(IntPtr.Add(cam, ConqCamViewportOffset + 12));
            if (w is < 16 or > 16384 || h is < 16 or > 16384 || x is < 0 or > 16384 || y is < 0 or > 16384
                || float.IsNaN(m.M11) || float.IsNaN(m.M44) || m == default)
                return false;
            conqCamMatrix = m;
            conqCamViewport = new Vector4(x, y, w, h);
            conqCamOk = true;
            return true;
        }

        // Screen point of a logical grid position through the battle camera (terrain height bounds-checked).
        private Vector2 ConqGridToScreen(Vector2 grid)
        {
            var area = Core.States.InGameStateObject.CurrentAreaInstance;
            float height = 0f;
            int gx = (int)grid.X, gy = (int)grid.Y;
            var hd = area.GridHeightData;
            if (gy >= 0 && gy < hd.Length && gx >= 0 && hd[gy] != null && gx < hd[gy].Length)
                height = hd[gy][gx];
            var world = grid * area.WorldToGridConvertor;
            var v = Vector4.Transform(new Vector4(world.X, world.Y, height, 1f), conqCamMatrix);
            if (MathF.Abs(v.W) < 1e-6f)
                return new Vector2(float.NaN, float.NaN);
            return new Vector2(
                conqCamViewport.X + (v.X / v.W + 1f) * 0.5f * conqCamViewport.Z,
                conqCamViewport.Y + (1f - v.Y / v.W) * 0.5f * conqCamViewport.W);
        }

        private bool ConqReadEntries(IntPtr battle, int vecOffset, int cols, List<ConqPlaced> into)
        {
            var vec = Read<StdVector>(IntPtr.Add(battle, vecOffset));
            if (vec.First == IntPtr.Zero && vec.Last == IntPtr.Zero)
                return true;   // empty deployment
            if (!TryVectorCount<ConqEntry>(in vec, out int n) || n > 8)
                return false;
            for (int i = 0; i < n; i++)
            {
                var e = ReadVectorAt<ConqEntry>(in vec, i);
                if (e.Row > 1 || e.Col >= cols || e.Count < 1 || e.Count > 100000 || e.Record == IntPtr.Zero)
                    return false;
                int idx = Read<ushort>(e.Record);
                var idPtr = Read<IntPtr>(IntPtr.Add(e.Record, 0x58));
                var id = idPtr == IntPtr.Zero ? string.Empty : ReadWideString(idPtr, 128);
                var troop = ConqResolve(idx, id);
                if (troop == null)
                {
                    ConqNoteUnknownId(id, "battle");
                    ConqWarnOnce("e:" + id, $"Conquerors: unknown troop record {idx} '{id}', stack skipped");
                    continue;
                }
                into.Add(new ConqPlaced { Row = e.Row, Col = e.Col, Index = idx, Count = e.Count, Id = id, T = troop });
            }
            return true;
        }

        // By row index, confirmed by Id; on mismatch by Id.
        private ConqTroop ConqResolve(int row, string id)
        {
            if (conqByRow.TryGetValue(row, out var t) && t.Id == id)
                return t;
            return !string.IsNullOrEmpty(id) && conqById.TryGetValue(id, out var byId) ? byId : null;
        }

        private IntPtr ConqWalk(IntPtr from, params int[] path)
        {
            var addr = from;
            foreach (int idx in path)
            {
                if (addr == IntPtr.Zero)
                    return IntPtr.Zero;
                addr = Read<UiElement>(addr).GetChildAddress(idx);
            }
            return addr;
        }

        // The deployment window's GameUi index differs by context (endgame 119, campaign 118), so it is
        // found by shape: 9 children, [5][0][1] = 1..8 army cards whose first portrait names a known troop.
        private int conqWindowIndex = -1;

        private IntPtr ConqFindWindow(IntPtr gameUi)
        {
            var root = Read<UiElement>(gameUi);
            int n = root.Length;
            if (n < 1 || n > 1000)
                return IntPtr.Zero;
            if (conqWindowIndex >= 0 && conqWindowIndex < n)
            {
                var cached = root.GetChildAddress(conqWindowIndex);
                if (ConqLooksLikeWindow(cached))
                    return cached;
            }
            for (int i = 0; i < n; i++)
            {
                var a = root.GetChildAddress(i);
                if (ConqLooksLikeWindow(a))
                {
                    conqWindowIndex = i;
                    return a;
                }
            }
            conqWindowIndex = -1;
            return IntPtr.Zero;
        }

        private bool ConqLooksLikeWindow(IntPtr addr)
        {
            if (addr == IntPtr.Zero)
                return false;
            var el = Read<UiElement>(addr);
            if (el.Length != 9)
                return false;
            var cards = ConqWalk(el.GetChildAddress(ConqArmyPanelChild), 0, 1);
            if (cards == IntPtr.Zero)
                return false;
            var cardsEl = Read<UiElement>(cards);
            if (cardsEl.Length < 1 || cardsEl.Length > 8)
                return false;
            // Slots emptied by the player (stack moved back to reserve) hold no portrait, so any slot
            // with a known troop identifies the window, not just slot 0.
            for (int i = 0; i < cardsEl.Length; i++)
            {
                var portrait = ConqWalk(cardsEl.GetChildAddress(i), 0);
                if (portrait == IntPtr.Zero)
                    continue;
                var rowPtr = Read<IntPtr>(IntPtr.Add(portrait, ConqPortraitDataOffset));
                var idPtr = rowPtr == IntPtr.Zero ? IntPtr.Zero : Read<IntPtr>(rowPtr);
                if (idPtr == IntPtr.Zero)
                    continue;   // empty slot
                var id = ReadWideString(idPtr, 128);
                if (!string.IsNullOrEmpty(id) && conqById.ContainsKey(id))
                    return true;
                ConqNoteUnknownId(id, "deploy-window");
                return false;
            }
            return false;
        }

        // Army cards: window[5][0][1]; placed stacks stay in the panel, card child[1] visible = placed.
        private void ConqReadRoster(ConqBattle state, IntPtr window)
        {
            conqRosterFail = null;
            var panel = ConqWalk(window, ConqArmyPanelChild);
            if (panel == IntPtr.Zero)
            {
                conqRosterFail = $"window[{ConqArmyPanelChild}] missing";
                return;
            }
            state.PanelAddress = panel;
            var group = ConqWalk(panel, 0);
            if (group == IntPtr.Zero)
            {
                conqRosterFail = "panel[0] missing";
                return;
            }
            var siege = Read<UiElement>(group).GetChildAddress(0);
            state.SiegeVisible = siege != IntPtr.Zero && Read<UiElement>(siege).IsVisible;
            var cardsAddr = Read<UiElement>(group).GetChildAddress(1);
            if (cardsAddr == IntPtr.Zero)
            {
                conqRosterFail = "panel[0][1] (cards) missing";
                return;
            }
            var cardsEl = Read<UiElement>(cardsAddr);
            int n = cardsEl.Length;
            if (!cardsEl.IsVisible || n < 1 || n > 8)
            {
                conqRosterFail = $"cards list visible={cardsEl.IsVisible} flags=0x{cardsEl.Flags:X} count={n} (need visible, 1..8)";
                return;
            }
            // 8 slots; a filled slot = [portrait, placed-mark], an emptied one keeps only a hidden
            // element whose troop row (+0x2D8) is null (live 1.0, stack moved back to reserve).
            var cards = new List<ConqCard>(n);
            int empty = 0;
            for (int i = 0; i < n; i++)
            {
                var cardAddr = cardsEl.GetChildAddress(i);
                if (cardAddr == IntPtr.Zero)
                {
                    empty++;
                    continue;
                }
                var cardEl = Read<UiElement>(cardAddr);
                var portrait = cardEl.GetChildAddress(0);
                if (portrait == IntPtr.Zero)
                {
                    empty++;
                    continue;
                }
                var data = IntPtr.Add(portrait, ConqPortraitDataOffset);
                var rowPtr = Read<IntPtr>(data);
                int count = Read<int>(IntPtr.Add(data, 0x10));
                if (rowPtr == IntPtr.Zero)
                {
                    empty++;
                    continue;
                }
                if (count < 1 || count > 100000)
                {
                    conqRosterFail = $"card {i}/{n}: troop row set but count {count} (card has {cardEl.Length} children)";
                    return;
                }
                var idPtr = Read<IntPtr>(rowPtr);
                var id = idPtr == IntPtr.Zero ? string.Empty : ReadWideString(idPtr, 128);
                if (string.IsNullOrEmpty(id) || !conqById.TryGetValue(id, out var troop))
                {
                    conqRosterFail = $"card {i}/{n}: unknown troop id '{id}'";
                    ConqNoteUnknownId(id, "deploy-card");
                    ConqWarnOnce("c:" + id, $"Conquerors: unknown roster troop '{id}', army panel ignored");
                    return;
                }
                var mark = cardEl.GetChildAddress(1);
                bool placed = mark != IntPtr.Zero && Read<UiElement>(mark).IsVisible;
                cards.Add(new ConqCard { Address = cardAddr, Id = id, Count = count, Placed = placed, T = troop });
            }
            conqRosterEmptySlots = empty;
            if (cards.Count == 0)
            {
                conqRosterFail = $"all {n} army slots are empty";
                return;
            }
            state.Roster = cards;
        }

        private static string ConqSignature(ConqBattle s)
        {
            var enemy = string.Join(",", s.Enemy.OrderBy(e => e.Row).ThenBy(e => e.Col).Select(e => $"{e.Row}.{e.Col}:{e.Id}:{e.Count}"));
            var roster = s.Roster == null ? "-" : string.Join(",", s.Roster.Select(c => $"{c.Id}:{c.Count}").OrderBy(x => x, StringComparer.Ordinal));
            return $"{s.Cols}|{s.SiegeSlot}|{enemy}|{roster}";
        }

        // Screen rect of an element without the per-frame atlas caches (they are cleared here, atlas code
        // clears them again later in the frame).
        private static bool ConqElementRect(IntPtr addr, out Vector2 pos, out Vector2 size)
        {
            pos = size = default;
            if (addr == IntPtr.Zero)
                return false;
            var ub = Read<UiElementBaseOffset>(addr);
            var sc = ComputeScalePair(in ub);
            size = new Vector2(ub.UnscaledSize.X * sc.X, ub.UnscaledSize.Y * sc.Y);
            pos = GetFinalTopLeft(in ub);
            return size.X > 4f && size.Y > 4f && !float.IsNaN(pos.X) && !float.IsNaN(pos.Y);
        }
    }
}
