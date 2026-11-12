// NO Lake Index - a spatial index for NOCustomMaps' lake lookup that returns exactly the same answers.
// Copyright (C) 2026 netmaster296
// SPDX-License-Identifier: GPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any
// later version. It is distributed WITHOUT ANY WARRANTY. See the LICENSE file.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;

namespace NOLakeIndex
{
    /// <summary>Calls NOCustomMaps' own private static LakeSurfaces.Contains(Lake, float, float).</summary>
    public delegate bool LakeContains(object lake, float x, float z);

    /// <summary>
    /// A uniform grid over one NOCustomMaps LakeSurfaces object. Each cell lists, in precedence order, the lakes (sheets)
    /// that have at least one triangle whose bounding box reaches the cell. A lookup walks that list and asks NOCustomMaps'
    /// own Contains for each lake whose box holds the point; the first "yes" is the answer.
    ///
    /// Why the answer is exactly LakeSurfaces.LakeAt's (NOCustomMaps 1.4.2, LakeSurfaces.cs LakeAt and Contains):
    /// 1. LakeAt returns -1 when x &lt; MinX || x &gt; MaxX || z &lt; MinZ || z &gt; MaxZ. <see cref="TryLakeAt"/> tests the same
    ///    expression on the same four floats and returns -1 too.
    /// 2. Otherwise LakeAt keeps the running lake num and replaces it by lake i only when Contains(i) and
    ///    !(SurfaceY[i] &lt;= SurfaceY[num]). With no NaN level (checked when the index is built) that is: among the lakes
    ///    that contain the point, the highest SurfaceY, and among equal ones the lowest index. The cell lists are sorted
    ///    by exactly that key (level descending, then index ascending), so the first lake in a list that contains the
    ///    point is LakeAt's answer.
    /// 3. A lake left out of a cell list cannot contain the point: Contains only returns true after a triangle j passes
    ///    !(x &lt; b[4j]) &amp;&amp; !(z &lt; b[4j+1]) &amp;&amp; !(x &gt; b[4j+2]) &amp;&amp; !(z &gt; b[4j+3]) on its Bounds array b. For finite x, z that
    ///    puts x in [b[4j], b[4j+2]] and z in [b[4j+1], b[4j+3]]. The cell of a value is the number of cell edges at or
    ///    below it (float comparisons only, so it is monotonic whatever the arithmetic precision), hence the point's
    ///    cell lies within the triangle's cell range, and the lake was entered there. Every j up to Bounds.Length / 4 is
    ///    entered, a superset of what Contains can look at.
    /// 4. A lake whose box (Lake.MinX..MaxZ) does not hold the point is skipped without asking: that is the first line of
    ///    Contains, which returns false then.
    /// 5. NaN coordinates that pass the box test of step 1 (all comparisons with NaN are false) are not answered here:
    ///    <see cref="TryLakeAt"/> returns false and NOCustomMaps' own LakeAt runs. Infinite coordinates fail the box test
    ///    and get -1 from step 1, as in LakeAt.
    /// Any NaN in a level, a box or a triangle bound, or a non-finite map box, refuses the whole index (NCM decides).
    /// The data is read once: in 1.4.2 a LakeSurfaces never changes after it is built (_lakes is readonly and only
    /// BuildLake writes a Lake), and a new map or a re-read makes a new LakeSurfaces, hence a new index.
    /// </summary>
    public sealed class LakeIndex
    {
        public const int MaxCellsPerAxis = 2048;
        /// <summary>At most this many (cell, sheet) entries (8 MB); a map that needs more gets coarser cells.</summary>
        public const long MaxEntries = 2000000;
        /// <summary>The automatic cell size is the map's longer side divided by this (about 780 m on a 400 km map).</summary>
        public const int AutoCellsPerAxis = 512;

        public readonly object Owner;
        /// <summary>Null when the index is usable; otherwise why NOCustomMaps' own LakeAt must answer.</summary>
        public readonly string Problem;
        public readonly int LakeCount, TriangleCount, CellsX, CellsZ, Entries, MaxPerCell, CellsWithLakes;
        public readonly double CellSize, BuildMs;
        public readonly long RetainedBytes;

        private readonly float _minX, _minZ, _maxX, _maxZ;
        private readonly double _ox, _oz, _inv;
        private readonly float[] _edgeX, _edgeZ;
        private readonly int[] _start, _items;
        private readonly float[] _box;
        private readonly object[] _lakes;
        private readonly LakeContains _contains;

        // Bookkeeping for the plugin's verification and audit; the lookup itself never reads these. Verified stops at the
        // configured count and SinceAudit wraps at the audit interval, so neither can overflow in a long session.
        public int Verified, SinceAudit, Mismatches;
        public long Audited;
        public volatile bool Disabled;

        private LakeIndex(object owner, string problem)
        {
            Owner = owner;
            Problem = problem;
            Disabled = true;
            // NaN box: TryLakeAt then returns false for every input (NOCustomMaps answers) and never touches the arrays.
            _minX = _minZ = _maxX = _maxZ = float.NaN;
        }

        private LakeIndex(object owner, float minX, float minZ, float maxX, float maxZ, double ox, double oz, double inv, double cell,
                          float[] edgeX, float[] edgeZ, int[] start, int[] items, float[] box, object[] lakes, LakeContains contains,
                          int triangles, int maxPerCell, int cellsWithLakes, long bytes, double ms)
        {
            Owner = owner;
            _minX = minX; _minZ = minZ; _maxX = maxX; _maxZ = maxZ;
            _ox = ox; _oz = oz; _inv = inv; CellSize = cell;
            _edgeX = edgeX; _edgeZ = edgeZ; _start = start; _items = items; _box = box; _lakes = lakes; _contains = contains;
            LakeCount = lakes.Length; TriangleCount = triangles; CellsX = edgeX.Length; CellsZ = edgeZ.Length; Entries = items.Length;
            MaxPerCell = maxPerCell; CellsWithLakes = cellsWithLakes; RetainedBytes = bytes; BuildMs = ms;
        }

        public static LakeIndex Refuse(object owner, string problem) => new LakeIndex(owner, problem);

        /// <summary>
        /// Answers LakeAt(x, z) from the index. Returns false only for a NaN coordinate that passes LakeAt's map-box test;
        /// then the caller must let NOCustomMaps' own LakeAt answer.
        /// </summary>
        public bool TryLakeAt(float x, float z, out int lake)
        {
            if (x >= _minX && x <= _maxX && z >= _minZ && z <= _maxZ)
            {
                int c = Cell(z, _edgeZ, _oz, _inv) * _edgeX.Length + Cell(x, _edgeX, _ox, _inv);
                int[] items = _items;
                float[] box = _box;
                for (int k = _start[c], end = _start[c + 1]; k < end; k++)
                {
                    int i = items[k];
                    int b = i << 2;
                    if (x < box[b] || x > box[b + 2] || z < box[b + 1] || z > box[b + 3])
                        continue;
                    if (_contains(_lakes[i], x, z))
                    {
                        lake = i;
                        return true;
                    }
                }
                lake = -1;
                return true;
            }
            if (x < _minX || x > _maxX || z < _minZ || z > _maxZ)
            {
                lake = -1;
                return true;
            }
            lake = -1;
            return false;
        }

        /// <summary>
        /// The cell of v: the number of edges e[1..n-1] with e[k] &lt;= v (e is non-decreasing). The double estimate only
        /// picks the starting guess; the float comparisons decide, so the result is monotonic in v on any runtime.
        /// </summary>
        private static int Cell(float v, float[] e, double origin, double inv)
        {
            int n = e.Length;
            double t = ((double)v - origin) * inv;
            int c = t >= 0.0 ? (t < n ? (int)t : n - 1) : 0;
            while (c > 0 && !(e[c] <= v)) c--;
            while (c + 1 < n && e[c + 1] <= v) c++;
            return c;
        }

        /// <summary>Cell edges (for tests): edge k is the lower edge of cell k; edge 0 is -infinity.</summary>
        public float[] EdgesX => (float[])_edgeX.Clone();
        public float[] EdgesZ => (float[])_edgeZ.Clone();

        /// <summary>The candidates of the cell holding (x, z), for tests and statistics; -1 outside the map box.</summary>
        public int CandidatesAt(float x, float z)
        {
            if (!(x >= _minX && x <= _maxX && z >= _minZ && z <= _maxZ)) return -1;
            int c = Cell(z, _edgeZ, _oz, _inv) * _edgeX.Length + Cell(x, _edgeX, _ox, _inv);
            return _start[c + 1] - _start[c];
        }

        /// <summary>
        /// Builds the index over a CustomMaps.LakeSurfaces object. Never throws: a refused index carries the reason in
        /// <see cref="Problem"/>. cellSize &lt;= 0 picks the size automatically.
        /// </summary>
        public static LakeIndex Build(object surfaces, NcmShape shape = null, double cellSize = 0)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (surfaces == null) return Refuse(null, "no LakeSurfaces object");
                if (shape == null)
                {
                    shape = NcmShape.Find(surfaces.GetType(), out string why);
                    if (shape == null) return Refuse(surfaces, why);
                }
                if (surfaces.GetType() != shape.Surfaces) return Refuse(surfaces, "not a " + NcmShape.SurfacesTypeName);

                var lakes = (Array)shape.Lakes.GetValue(surfaces);
                if (lakes == null || lakes.Length == 0) return Refuse(surfaces, "no lakes in this LakeSurfaces");
                float minX = (float)shape.MinX.GetValue(surfaces, null);
                float minZ = (float)shape.MinZ.GetValue(surfaces, null);
                float maxX = (float)shape.MaxX.GetValue(surfaces, null);
                float maxZ = (float)shape.MaxZ.GetValue(surfaces, null);
                if (!Finite(minX) || !Finite(minZ) || !Finite(maxX) || !Finite(maxZ) || !(minX <= maxX) || !(minZ <= maxZ))
                    return Refuse(surfaces, "the map's lake box is not finite (" + minX + ", " + minZ + ", " + maxX + ", " + maxZ + ")");

                int n = lakes.Length;
                var obj = new object[n];
                var level = new float[n];
                var box = new float[4 * n];
                var bounds = new float[n][];
                int triangles = 0;
                for (int i = 0; i < n; i++)
                {
                    object lake = lakes.GetValue(i);
                    if (lake == null) return Refuse(surfaces, "lake " + i + " is null");
                    obj[i] = lake;
                    level[i] = (float)shape.SurfaceY.GetValue(lake);
                    box[4 * i] = (float)shape.LakeMinX.GetValue(lake);
                    box[4 * i + 1] = (float)shape.LakeMinZ.GetValue(lake);
                    box[4 * i + 2] = (float)shape.LakeMaxX.GetValue(lake);
                    box[4 * i + 3] = (float)shape.LakeMaxZ.GetValue(lake);
                    bounds[i] = (float[])shape.Bounds.GetValue(lake);
                    if (float.IsNaN(level[i])) return Refuse(surfaces, "lake " + i + " has a NaN level");
                    for (int k = 0; k < 4; k++)
                        if (float.IsNaN(box[4 * i + k])) return Refuse(surfaces, "lake " + i + " has a NaN box");
                    if (bounds[i] == null) return Refuse(surfaces, "lake " + i + " has no triangle bounds");
                    foreach (float v in bounds[i])
                        if (float.IsNaN(v)) return Refuse(surfaces, "lake " + i + " has a NaN triangle bound");
                    triangles += bounds[i].Length / 4;
                }

                // Precedence: level descending, then index ascending (LakeAt's strict "higher replaces" rule).
                var order = new int[n];
                for (int i = 0; i < n; i++) order[i] = i;
                Array.Sort(order, (a, b) => level[a] > level[b] ? -1 : level[a] < level[b] ? 1 : a.CompareTo(b));

                double ox = minX, oz = minZ;
                double span = Math.Max((double)maxX - minX, (double)maxZ - minZ);
                double cell = cellSize > 0 ? cellSize : Math.Max(span / AutoCellsPerAxis, 1.0);
                if (cell * MaxCellsPerAxis < span) cell = span / MaxCellsPerAxis * 1.0000001;
                while (true)
                {
                    float[] ex = Edges(ox, (double)maxX - minX, cell);
                    float[] ez = Edges(oz, (double)maxZ - minZ, cell);
                    if (ex == null || ez == null) return Refuse(surfaces, "could not lay out the grid");
                    double inv = 1.0 / cell;
                    int nx = ex.Length, cells = nx * ez.Length;
                    var start = new int[cells + 1];
                    var stamp = new int[cells];
                    long total = 0;
                    for (int pass = 0; pass < 2 && total <= MaxEntries; pass++)
                    {
                        int[] items = pass == 1 ? new int[total] : null;
                        int[] fill = pass == 1 ? (int[])start.Clone() : null;
                        Array.Clear(stamp, 0, cells);
                        for (int r = 0; r < n; r++)
                        {
                            int lake = order[r];
                            float[] b = bounds[lake];
                            for (int j = 0; j + 3 < b.Length; j += 4)
                            {
                                int x0 = Cell(b[j], ex, ox, inv), x1 = Cell(b[j + 2], ex, ox, inv);
                                int z0 = Cell(b[j + 1], ez, oz, inv), z1 = Cell(b[j + 3], ez, oz, inv);
                                for (int cz = z0; cz <= z1; cz++)
                                    for (int cx = x0; cx <= x1; cx++)
                                    {
                                        int c = cz * nx + cx;
                                        if (stamp[c] == r + 1) continue;
                                        stamp[c] = r + 1;
                                        if (pass == 0) { start[c + 1]++; total++; }
                                        else items[fill[c]++] = lake;
                                    }
                                if (total > MaxEntries) break;
                            }
                            if (total > MaxEntries) break;
                        }
                        if (pass == 0 && total <= MaxEntries)
                            for (int c = 0; c < cells; c++) start[c + 1] += start[c];
                        if (pass == 1)
                        {
                            int maxPer = 0, used = 0;
                            for (int c = 0; c < cells; c++)
                            {
                                int k = start[c + 1] - start[c];
                                if (k > 0) used++;
                                if (k > maxPer) maxPer = k;
                            }
                            LakeContains contains = MakeContains(shape);
                            long bytes = 4L * (start.Length + items.Length + box.Length + ex.Length + ez.Length) + 8L * obj.Length + 6 * 32;
                            return new LakeIndex(surfaces, minX, minZ, maxX, maxZ, ox, oz, inv, cell, ex, ez, start, items, box, obj, contains,
                                                 triangles, maxPer, used, bytes, sw.Elapsed.TotalMilliseconds);
                        }
                    }
                    cell *= 2.0;   // too many entries for this cell size: coarser grid
                }
            }
            catch (Exception ex)
            {
                return Refuse(surfaces, "could not build the index (" + ex.GetType().Name + ": " + ex.Message + ")");
            }
        }

        /// <summary>Edge k = (float)(origin + k * cell), k = 1..n-1, edge 0 = -infinity; null if not non-decreasing.</summary>
        private static float[] Edges(double origin, double extent, double cell)
        {
            int n = (int)Math.Min(Math.Floor(extent / cell) + 1.0, MaxCellsPerAxis);
            if (n < 1) n = 1;
            var e = new float[n];
            e[0] = float.NegativeInfinity;
            for (int k = 1; k < n; k++)
            {
                e[k] = (float)(origin + k * cell);
                if (!(e[k] >= e[k - 1])) return null;
            }
            return e;
        }

        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        /// <summary>A delegate onto NOCustomMaps' private static Contains(Lake, float, float): the very method LakeAt calls.</summary>
        private static LakeContains MakeContains(NcmShape shape)
        {
            var dm = new DynamicMethod("NOLakeIndex_Contains", typeof(bool), new[] { typeof(object), typeof(float), typeof(float) }, shape.Surfaces, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, shape.Lake);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, shape.Contains);
            il.Emit(OpCodes.Ret);
            return (LakeContains)dm.CreateDelegate(typeof(LakeContains));
        }
    }
}
