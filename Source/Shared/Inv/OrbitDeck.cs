using System;

namespace Vostok.Inv {
    // The container deck that unfolds from one wedge of the radial ring. Stack from the ring
    // outwards: an optional tab rail, item cells (one or two rows) and a pager line of dots. The
    // fan holds exactly as many cells as the container shows, centred on the wedge, so a box with
    // three items is three cells and not an empty grid. Every band shares the ring centre and the ring's angular rhythm, and
    // every size is a fraction of the screen height, so the deck scales exactly like the ring.
    public readonly struct OrbitDeck {
        public const int MaxChips = 9;
        public const int MaxCells = 48;
        public const int MaxDots = 12;
        public const float TabOfHeight = 0.052f;
        public const float TabLabelOfHeight = 0.078f;
        public const float CellOfHeight = 0.07f;
        public const float DotBandOfHeight = 0.014f;
        public const float MaxSpan = 2.0f;

        public readonly float RingX, RingY, Angle;
        public readonly BandSlot[] Chips, Cells;
        public readonly BandSlot Previous, Next;
        public readonly float[] DotAngles, TabPixels;
        public readonly float DotRadius, DotSize, CellStep;
        public readonly float FanInner, FanOuter, FanHalf;
        public readonly int Columns, Rows, Capacity, Pages;

        public bool HasDots => DotAngles.Length > 1;

        public OrbitDeck(int screenWidth, int screenHeight, float ringX, float ringY, float ringOuter, float angle, int chipCount, int itemCount, float[] tabLabels = null, int maxBottom = 0, float avoidLeft = float.MaxValue, float avoidRight = float.MinValue) {
            int fitHeight = maxBottom > 0 ? Math.Min(maxBottom, screenHeight) : screenHeight;
            float h = screenHeight, gap = h * InvRing.GapOfHeight;
            float tabThick = h * TabOfHeight, cellThick = h * CellOfHeight, dotBand = h * DotBandOfHeight;
            RingX = ringX; RingY = ringY;

            int chips = Math.Clamp(chipCount, 0, MaxChips);
            float tabInner = ringOuter + gap, tabOuter = chips > 0 ? tabInner + tabThick : ringOuter;
            float tabMid = tabInner + tabThick * 0.5f;
            float row0Inner = tabOuter + gap, row0Outer = row0Inner + cellThick;
            float row1Inner = row0Outer + gap, row1Outer = row1Inner + cellThick;
            CellStep = (cellThick + gap) / (row0Inner + cellThick * 0.5f);
            int maxCols = Math.Clamp((int)MathF.Floor(MaxSpan / CellStep), 1, MaxCells);
            int wanted = Math.Max(1, itemCount);
            int desiredCols = Math.Min(wanted, maxCols);

            float bestAngle = angle;
            int bestCols = FitColumns(screenWidth, fitHeight, ringX, ringY, angle, CellStep, maxCols, row0Inner, row0Outer, gap, avoidLeft, avoidRight);
            if (bestCols < Math.Min(desiredCols, 3)) {
                int bestScore = bestCols;
                for (int step = 1; step <= 20; step++) {
                    float delta = step * (MathF.PI / 20f);
                    for (int sign = -1; sign <= 1; sign += 2) {
                        float cand = angle + sign * delta;
                        int cols = FitColumns(screenWidth, fitHeight, ringX, ringY, cand, CellStep, maxCols, row0Inner, row0Outer, gap, avoidLeft, avoidRight);
                        if (cols > bestScore) {
                            bestScore = cols;
                            bestAngle = cand;
                            if (cols >= desiredCols) break;
                        }
                    }
                    if (bestScore >= desiredCols) break;
                }
                bestCols = bestScore;
            }
            angle = bestAngle;
            Angle = angle;

            float fallback = h * TabLabelOfHeight;
            var natural = new float[chips];
            for (int i = 0; i < chips; i++) { natural[i] = tabLabels != null && i < tabLabels.Length && tabLabels[i] > 0 ? tabLabels[i] : fallback; }
            TabPixels = AllotTabs(natural, MaxSpan * tabMid);
            Chips = new BandSlot[chips];
            float span = 0;
            for (int i = 0; i < chips; i++) { span += TabPixels[i]; }
            float cursor = angle - span * 0.5f / tabMid;
            for (int i = 0; i < chips; i++) {
                float step = TabPixels[i] / tabMid;
                Chips[i] = new BandSlot(tabInner, tabOuter, cursor + step * 0.5f, step * 0.5f, gap);
                cursor += step;
            }

            int columns = Math.Max(1, bestCols);
            int rows = FitsFan(screenWidth, fitHeight, ringX, ringY, angle, CellStep, columns, row1Inner, row1Outer, gap, avoidLeft, avoidRight) ? 2 : 1;
            columns = Math.Min(columns, MaxCells / rows);

            if (wanted <= columns) { columns = wanted; rows = 1; }
            else if (rows == 2 && wanted <= columns * 2) { columns = (wanted + 1) / 2; }
            int pages = (wanted + columns * rows - 1) / (columns * rows);
            float dotInner = (rows == 2 ? row1Outer : row0Outer) + gap, dotOuter = dotInner + dotBand;
            float dotStep = MathF.Min(CellStep * 0.5f, MathF.Tau / 90f);
            bool dots = pages > 1 && pages <= MaxDots && DotsFit(screenWidth, fitHeight, ringX, ringY, angle, dotStep, pages, dotInner, dotOuter, gap, avoidLeft, avoidRight);
            if (pages > 1 && pages <= MaxDots && !dots && rows == 2) {
                rows = 1;
                pages = (wanted + columns - 1) / columns;
                dotInner = row0Outer + gap; dotOuter = dotInner + dotBand;
                dots = pages <= MaxDots && DotsFit(screenWidth, fitHeight, ringX, ringY, angle, dotStep, pages, dotInner, dotOuter, gap, avoidLeft, avoidRight);
            }
            Columns = columns; Rows = rows; Pages = pages;

            Cells = new BandSlot[columns * rows];
            for (int r = 0; r < rows; r++) {
                float inner = r == 0 ? row0Inner : row1Inner, outer = r == 0 ? row0Outer : row1Outer;
                for (int c = 0; c < columns; c++) {
                    float at = angle + (c - (columns - 1) * 0.5f) * CellStep;
                    Cells[r * columns + c] = new BandSlot(inner, outer, at, CellStep * 0.5f, gap);
                }
            }
            float edge = (columns - 1) * 0.5f + 1.0f;
            Previous = new BandSlot(row0Inner, row0Outer, angle - edge * CellStep, CellStep * 0.5f, gap);
            Next = new BandSlot(row0Inner, row0Outer, angle + edge * CellStep, CellStep * 0.5f, gap);
            Capacity = Cells.Length;

            DotRadius = 0.5f * (dotInner + dotOuter);
            DotSize = dotBand * 0.5f;
            DotAngles = dots ? new float[pages] : Array.Empty<float>();
            for (int i = 0; i < DotAngles.Length; i++) { DotAngles[i] = angle + (i - (DotAngles.Length - 1) * 0.5f) * dotStep; }

            FanInner = ringOuter;
            FanOuter = dots ? dotOuter : (rows == 2 ? row1Outer : row0Outer);
            float cellsHalf = (columns * 0.5f + (pages > 1 ? 1.0f : 0f)) * CellStep;
            float tabsHalf = chips > 0 ? span * 0.5f / tabMid : 0f;
            FanHalf = MathF.Max(MathF.Max(cellsHalf, tabsHalf), InvRing.SectorAngle * 0.65f);
        }

        public bool ContainsCorridor(float dx, float dy, float ringInner, float pad) {
            if (Capacity <= 0 || FanOuter <= ringInner) { return false; }
            float r = MathF.Sqrt(dx * dx + dy * dy);
            if (r < ringInner - pad || r > FanOuter + pad) { return false; }
            float a = MathF.Atan2(dy, dx);
            float diff = MathF.Abs(BandSlot.Wrap(a - Angle));
            float angPad = r > 1f ? pad / r : 0.25f;
            return diff <= FanHalf + angPad;
        }

        public int RowOf(int cell) => cell / Columns;

        public int ColumnOf(int cell) => cell % Columns;

        public static float[] AllotTabs(float[] natural, float budget) {
            float total = 0;
            for (int i = 0; i < natural.Length; i++) { total += natural[i]; }
            var allotted = new float[natural.Length];
            float ratio = total > budget && total > 0 ? budget / total : 1f;
            for (int i = 0; i < natural.Length; i++) { allotted[i] = natural[i] * ratio; }
            return allotted;
        }

        public static bool Fits(in BandSlot slot, float ringX, float ringY, float width, float height) =>
            Fits(in slot, ringX, ringY, width, height, float.MaxValue, float.MinValue);

        public static bool Fits(in BandSlot slot, float ringX, float ringY, float width, float height, float avoidLeft, float avoidRight) {
            const int Samples = 16;
            bool avoid = avoidLeft < avoidRight;
            float aL = avoidLeft - 6f, aR = avoidRight + 6f;
            for (int r = 0; r < 2; r++) {
                float radius = r == 0 ? slot.Inner : slot.Outer;
                for (int s = 0; s <= Samples; s++) {
                    float at = slot.Angle + (s * 2f / Samples - 1f) * slot.Half;
                    float x = ringX + MathF.Cos(at) * radius, y = ringY + MathF.Sin(at) * radius;
                    if (x < 0 || y < 0 || x > width || y > height) { return false; }
                    if (avoid && x > aL && x < aR) { return false; }
                }
            }
            return true;
        }

        private static int FitColumns(int width, int height, float ringX, float ringY, float angle, float step, int maxCols, float inner, float outer, float gap, float avoidLeft, float avoidRight) {
            int columns = maxCols;
            while (columns > 0 && !FitsFan(width, height, ringX, ringY, angle, step, columns, inner, outer, gap, avoidLeft, avoidRight)) { columns--; }
            return columns;
        }

        private static bool FitsFan(int width, int height, float ringX, float ringY, float angle, float step, int columns, float inner, float outer, float gap, float avoidLeft, float avoidRight) {
            for (int c = 0; c < columns; c++) {
                float at = angle + (c - (columns - 1) * 0.5f) * step;
                if (!Fits(new BandSlot(inner, outer, at, step * 0.5f, gap), ringX, ringY, width, height, avoidLeft, avoidRight)) { return false; }
            }
            float edge = (columns - 1) * 0.5f + 1.0f;
            return Fits(new BandSlot(inner, outer, angle - edge * step, step * 0.5f, gap), ringX, ringY, width, height, avoidLeft, avoidRight) &&
                   Fits(new BandSlot(inner, outer, angle + edge * step, step * 0.5f, gap), ringX, ringY, width, height, avoidLeft, avoidRight);
        }

        private static bool DotsFit(int width, int height, float ringX, float ringY, float angle, float step, int count, float inner, float outer, float gap, float avoidLeft, float avoidRight) {
            for (int i = 0; i < count; i++) {
                float at = angle + (i - (count - 1) * 0.5f) * step;
                if (!Fits(new BandSlot(inner, outer, at, step * 0.5f, gap), ringX, ringY, width, height, avoidLeft, avoidRight)) { return false; }
            }
            return true;
        }
    }
}
