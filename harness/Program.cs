// NO Lake Index offline harness (.NET 8): NOCustomMaps' real LakeAt vs the built plugin's index, on a map's real lake
// data and on synthetic stress maps, plus timing. Copyright (C) 2026 netmaster296. SPDX-License-Identifier: GPL-3.0-or-later.
//
// Usage: LakeHarness [--ncm <NOCustomMaps.dll>] [--sheets <sheets.bin>] [--out <dir>] [--quick]
// Each path can also come from the environment: NOLAKEINDEX_NCM, NOLAKEINDEX_SHEETS, NOLAKEINDEX_OUT (default: results).
// The plugin under test is ..\bin\NOLakeIndex.dll as built (referenced by LakeHarness.csproj), so the shipped binary is
// what is tested. The Harmony integration is tested separately on the game's own Mono runtime (glue\, run_mono_glue.py).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NOLakeIndex;
using NOLakeIndexHarness;

internal sealed class Tally
{
    public long Points, Answered, Aside, Mismatch, OrigThrew, Water;
    public readonly List<string> First = new List<string>();

    public void Add(Tally o)
    {
        lock (this)
        {
            Points += o.Points; Answered += o.Answered; Aside += o.Aside; Mismatch += o.Mismatch; OrigThrew += o.OrigThrew; Water += o.Water;
            foreach (string s in o.First) if (First.Count < 12) First.Add(s);
        }
    }

    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "{0,12:N0} points, {1,11:N0} on water, {2,12:N0} answered by the index, {3,6:N0} left to NCM (NaN), " +
                      "{4} original exceptions, MISMATCHES {5}", Points, Water, Answered, Aside, OrigThrew, Mismatch);
}

internal static class Program
{
    private static Type T => NcmData.T;
    private static NcmShape Shape => NcmData.Shape;
    private static Func<object, float, float, int> Orig;
    private static readonly StringBuilder Log = new StringBuilder();
    private static long TotalPoints, TotalMismatch;

    private static void Say(string s)
    {
        Console.WriteLine(s);
        lock (Log) Log.AppendLine(s);
    }

    private static string Arg(string[] args, string name, string env, string fallback)
    {
        int i = Array.IndexOf(args, name);
        if (i >= 0 && i + 1 < args.Length) return args[i + 1];
        string e = Environment.GetEnvironmentVariable(env);
        return string.IsNullOrEmpty(e) ? fallback : e;
    }

    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        string ncmPath = Arg(args, "--ncm", "NOLAKEINDEX_NCM", null);
        string sheetsPath = Arg(args, "--sheets", "NOLAKEINDEX_SHEETS", null);
        string outDir = Arg(args, "--out", "NOLAKEINDEX_OUT", "results");
        bool quick = args.Contains("--quick");
        if (ncmPath == null || sheetsPath == null)
        {
            Console.Error.WriteLine("usage: LakeHarness --ncm <NOCustomMaps.dll> --sheets <sheets.bin> [--out <dir>] [--quick]  (or NOLAKEINDEX_NCM, NOLAKEINDEX_SHEETS, NOLAKEINDEX_OUT)");
            return 64;
        }
        Directory.CreateDirectory(outDir);
        var total = Stopwatch.StartNew();
        Say("NOLakeIndex offline harness, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ", " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription +
            ", " + Environment.ProcessorCount + " threads");
        Say("plugin DLL: NOLakeIndex.dll sha256 " + NcmData.FileSha(typeof(LakeIndex).Assembly.Location) + ", " + new FileInfo(typeof(LakeIndex).Assembly.Location).Length + " bytes");

        // ---------------------------------------------------------------- NOCustomMaps, the real compiled code
        string problem = NcmData.Load(ncmPath);
        Say("NOCustomMaps DLL: sha256 " + NcmData.FileSha(ncmPath) + ", module version id " + NcmData.Ncm.ManifestModule.ModuleVersionId.ToString("D"));
        if (Shape == null) { Say("NcmShape.Find failed: " + problem); return 2; }
        string ilDir = Path.Combine(outDir, "il");
        Directory.CreateDirectory(ilDir);
        var hashes = new List<string>();
        foreach (MethodBase m in Shape.CheckedMethods())
        {
            string text = NcmShape.IlText(m);
            string h = NcmShape.Sha256(text);
            hashes.Add(h);
            File.WriteAllText(Path.Combine(ilDir, m.Name + (m.Name == "Contains" ? "_Lake" : "") + ".txt"), text);
            Say("  IL " + m.Name + ": " + h);
        }
        string codeProblem = Shape.CheckCode(out string how);
        Say("NcmShape.CheckCode: " + (codeProblem == null ? "OK (" + how + ")" : "REFUSED: " + codeProblem));
        bool ilSame = hashes.SequenceEqual(NcmShape.KnownIl, StringComparer.OrdinalIgnoreCase);
        Say("token-free IL fingerprints equal the plugin's KnownIl (the path a rebuilt NCM with unchanged code takes): " + (ilSame ? "yes" : "NO"));
        if (codeProblem != null || !ilSame) TotalMismatch++;
        Orig = NcmData.MakeOriginal();

        // ---------------------------------------------------------------- real map data through NCM's Build
        var sw = Stopwatch.StartNew();
        object surfaces = NcmData.BuildFromSheets(sheetsPath, out int sheetCount);
        int count = (int)T.GetProperty("Count").GetValue(surfaces);
        Say(string.Format("map: {0} sheets read, NCM LakeSurfaces.Build kept {1} lakes ({2:0} ms); map box {3} {4} {5} {6}",
            sheetCount, count, sw.Elapsed.TotalMilliseconds, NcmData.Get(surfaces, "MinX"), NcmData.Get(surfaces, "MinZ"), NcmData.Get(surfaces, "MaxX"), NcmData.Get(surfaces, "MaxZ")));

        long before = GC.GetAllocatedBytesForCurrentThread();
        LakeIndex idx = LakeIndex.Build(surfaces);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (idx.Problem != null) { Say("index refused: " + idx.Problem); return 3; }
        Say(string.Format("index: {0} lakes, {1} triangles, grid {2} x {3} cells of {4:0.###} m, {5:N0} entries, {6:N0} cells with water, max {7} sheets per cell, " +
                          "retained {8:N0} bytes ({9:0.00} MB), allocated during build {10:N0} bytes, build {11:0.0} ms",
            idx.LakeCount, idx.TriangleCount, idx.CellsX, idx.CellsZ, idx.CellSize, idx.Entries, idx.CellsWithLakes, idx.MaxPerCell,
            idx.RetainedBytes, idx.RetainedBytes / 1048576.0, allocated, idx.BuildMs));
        var lakes = NcmData.ReadLakes(surfaces);
        Say(string.Format("NCM's own data: {0} lakes, {1} triangles in NCM's Corners/Bounds", lakes.Count, lakes.Sum(l => l.Bounds.Length / 4)));

        var all = new Tally();
        RunReal(surfaces, idx, lakes, all, quick);
        Say("REAL DATA TOTAL: " + all);

        var syn = new Tally();
        RunSynthetic(syn, quick ? 40 : 400);
        Say("SYNTHETIC TOTAL: " + syn);

        RunRefusals();

        string csv = Timing(surfaces, idx, lakes, quick);
        File.WriteAllText(Path.Combine(outDir, "timings.csv"), csv);

        Say(string.Format("ALL CHECKS: {0:N0} points, {1} mismatches; {2:0} s", TotalPoints, TotalMismatch, total.Elapsed.TotalSeconds));
        File.WriteAllText(Path.Combine(outDir, quick ? "summary-quick.txt" : "summary.txt"), Log.ToString());
        return TotalMismatch == 0 ? 0 : 1;
    }

    // ==================================================================================== checking

    private static void Check(object s, LakeIndex idx, float x, float z, Tally t)
    {
        t.Points++;
        int exp;
        try { exp = Orig(s, x, z); }
        catch (Exception e)
        {
            t.OrigThrew++;
            exp = int.MinValue;
            if (t.First.Count < 12) t.First.Add("original threw " + e.GetType().Name + " at x=" + x.ToString("R") + " z=" + z.ToString("R"));
        }
        // The plugin's decision: the index answers, or (false) NCM's own LakeAt runs, i.e. exp.
        int got;
        if (idx.TryLakeAt(x, z, out got)) t.Answered++;
        else { t.Aside++; got = exp; }
        if (exp >= 0) t.Water++;
        if (got != exp)
        {
            t.Mismatch++;
            if (t.First.Count < 12)
                t.First.Add(string.Format(CultureInfo.InvariantCulture, "x={0:R} z={1:R} ({2:X8} {3:X8}) original={4} index={5}", x, z,
                    BitConverter.SingleToInt32Bits(x), BitConverter.SingleToInt32Bits(z), exp, got));
        }
    }

    /// <summary>v, v +- 1 ulp, v +- 1e-3 m (in float: at |v| above ~16 km 1e-3 m is below one ulp and rounds to v or v +- 1 ulp).</summary>
    private static void Variants(float v, float[] into)
    {
        into[0] = v;
        into[1] = NcmData.Up(v);
        into[2] = NcmData.Down(v);
        into[3] = v + 1e-3f;
        into[4] = v - 1e-3f;
    }

    private static void CheckVariants(object s, LakeIndex idx, float x, float z, Tally t, float[] vx, float[] vz)
    {
        Variants(x, vx);
        Variants(z, vz);
        for (int a = 0; a < 5; a++)
            for (int b = 0; b < 5; b++)
                Check(s, idx, vx[a], vz[b], t);
    }

    private static void Report(string name, Tally t, Tally into)
    {
        Say("  " + name.PadRight(34) + t);
        foreach (string f in t.First) Say("      " + f);
        into.Add(t);
        Interlocked.Add(ref TotalPoints, t.Points);
        Interlocked.Add(ref TotalMismatch, t.Mismatch + t.OrigThrew);
    }

    /// <summary>Runs body(i, tally, rng) for i in [0, n) on all cores and sums the tallies.</summary>
    private static Tally Par(int n, int seed, Action<int, Tally, Random, float[], float[]> body)
    {
        var sum = new Tally();
        Parallel.For(0, n, new ParallelOptions(), () => (new Tally(), new float[5], new float[5]),
            (i, _, st) => { body(i, st.Item1, new Random(seed * 7919 + i), st.Item2, st.Item3); return st; },
            st => sum.Add(st.Item1));
        return sum;
    }

    private static float Rnd(Random r, double lo, double hi) => NcmData.Rnd(r, lo, hi);

    // ==================================================================================== real data

    private static void RunReal(object s, LakeIndex idx, List<LakeData> lakes, Tally all, bool quick)
    {
        Say("Real map data (NCM's real LakeAt vs NOLakeIndex.dll):");
        float minX = NcmData.Get(s, "MinX"), minZ = NcmData.Get(s, "MinZ"), maxX = NcmData.Get(s, "MaxX"), maxZ = NcmData.Get(s, "MaxZ");
        var tris = new List<(int lake, int j)>();
        for (int l = 0; l < lakes.Count; l++)
            for (int j = 0; j + 3 < lakes[l].Bounds.Length; j += 4) tris.Add((l, j / 4));
        int stride = quick ? 50 : 1;

        // 1. every triangle (two per rectangle): corners and edges of its box and of the triangle, 25 variants each
        Report("rectangle corners and edges", Par((tris.Count + stride - 1) / stride, 1, (ii, t, r, vx, vz) =>
        {
            var (l, j) = tris[ii * stride];
            float[] b = lakes[l].Bounds, c = lakes[l].Corners;
            float x0 = b[4 * j], z0 = b[4 * j + 1], x1 = b[4 * j + 2], z1 = b[4 * j + 3];
            float xm = (float)(((double)x0 + x1) / 2), zm = (float)(((double)z0 + z1) / 2);
            CheckVariants(s, idx, x0, z0, t, vx, vz); CheckVariants(s, idx, x0, z1, t, vx, vz);
            CheckVariants(s, idx, x1, z0, t, vx, vz); CheckVariants(s, idx, x1, z1, t, vx, vz);
            CheckVariants(s, idx, xm, z0, t, vx, vz); CheckVariants(s, idx, xm, z1, t, vx, vz);
            CheckVariants(s, idx, x0, zm, t, vx, vz); CheckVariants(s, idx, x1, zm, t, vx, vz);
            CheckVariants(s, idx, xm, zm, t, vx, vz);
            CheckVariants(s, idx, x0, Rnd(r, z0, z1), t, vx, vz); CheckVariants(s, idx, x1, Rnd(r, z0, z1), t, vx, vz);
            CheckVariants(s, idx, Rnd(r, x0, x1), z0, t, vx, vz); CheckVariants(s, idx, Rnd(r, x0, x1), z1, t, vx, vz);
            for (int e = 0; e < 3; e++)   // the triangle's edges, including the rectangle's diagonal
            {
                double ax = c[6 * j + 2 * e], az = c[6 * j + 2 * e + 1], bx = c[6 * j + 2 * ((e + 1) % 3)], bz = c[6 * j + 2 * ((e + 1) % 3) + 1];
                CheckVariants(s, idx, (float)((ax + bx) / 2), (float)((az + bz) / 2), t, vx, vz);
                CheckVariants(s, idx, (float)(ax + (bx - ax) / 3), (float)(az + (bz - az) / 3), t, vx, vz);
            }
        }), all);

        // 2. overlaps between sheets: boxes of triangles of different lakes that touch or overlap (closed boxes)
        var pairs = OverlapPairs(lakes, tris);
        Say(string.Format("  {0:N0} triangle pairs from different sheets whose boxes touch or overlap ({1:N0} with positive overlap area)",
            pairs.Count, pairs.Count(p => p.area > 0)));
        Report("overlaps between sheets", Par((pairs.Count + stride - 1) / stride, 2, (ii, t, r, vx, vz) =>
        {
            var p = pairs[ii * stride];
            float x0 = p.x0, z0 = p.z0, x1 = p.x1, z1 = p.z1;
            float xm = (float)(((double)x0 + x1) / 2), zm = (float)(((double)z0 + z1) / 2);
            CheckVariants(s, idx, x0, z0, t, vx, vz); CheckVariants(s, idx, x1, z1, t, vx, vz);
            CheckVariants(s, idx, x0, z1, t, vx, vz); CheckVariants(s, idx, x1, z0, t, vx, vz);
            CheckVariants(s, idx, xm, zm, t, vx, vz);
            for (int k = 0; k < 4; k++) Check(s, idx, Rnd(r, x0, x1), Rnd(r, z0, z1), t);
        }), all);

        // 2b. overlaps of whole sheets' boxes (merged sheets reach far): random points in each pairwise box overlap
        var sheetPairs = new List<(float, float, float, float)>();
        for (int a = 0; a < lakes.Count; a++)
            for (int b2 = a + 1; b2 < lakes.Count; b2++)
            {
                float ix0 = Math.Max(lakes[a].MinX, lakes[b2].MinX), iz0 = Math.Max(lakes[a].MinZ, lakes[b2].MinZ);
                float ix1 = Math.Min(lakes[a].MaxX, lakes[b2].MaxX), iz1 = Math.Min(lakes[a].MaxZ, lakes[b2].MaxZ);
                if (ix0 <= ix1 && iz0 <= iz1) sheetPairs.Add((ix0, iz0, ix1, iz1));
            }
        Say(string.Format("  {0:N0} pairs of sheets whose boxes overlap", sheetPairs.Count));
        Report("sheet box overlaps (40 random each)", Par(sheetPairs.Count, 3, (ii, t, r, vx, vz) =>
        {
            var (x0, z0, x1, z1) = sheetPairs[ii];
            for (int k = 0; k < (quick ? 4 : 40); k++) Check(s, idx, Rnd(r, x0, x1), Rnd(r, z0, z1), t);
        }), all);

        // 3. random points: over the map and 10 % beyond every edge; in random sheets' boxes; near random triangles
        int chunks = 1000, per = quick ? 100 : 2000;   // 2,000,000 points per set
        double padX = (maxX - minX) * 0.1, padZ = (maxZ - minZ) * 0.1;
        Report("random over map +10% beyond edges", Par(chunks, 4, (ii, t, r, vx, vz) =>
        {
            for (int k = 0; k < per; k++) Check(s, idx, Rnd(r, minX - padX, maxX + padX), Rnd(r, minZ - padZ, maxZ + padZ), t);
        }), all);
        Report("random in random sheets' boxes", Par(chunks, 5, (ii, t, r, vx, vz) =>
        {
            for (int k = 0; k < per; k++)
            {
                LakeData l = lakes[r.Next(lakes.Count)];
                Check(s, idx, Rnd(r, l.MinX, l.MaxX), Rnd(r, l.MinZ, l.MaxZ), t);
            }
        }), all);
        Report("random within 20 m of random rects", Par(chunks, 6, (ii, t, r, vx, vz) =>
        {
            for (int k = 0; k < per; k++)
            {
                var (l, j) = tris[r.Next(tris.Count)];
                float[] b = lakes[l].Bounds;
                Check(s, idx, Rnd(r, b[4 * j] - 20, b[4 * j + 2] + 20), Rnd(r, b[4 * j + 1] - 20, b[4 * j + 3] + 20), t);
            }
        }), all);

        // 4. the index's own cell edges where they cross a triangle's box (cell boundary handling)
        float[] ex = idx.EdgesX, ez = idx.EdgesZ;
        Report("grid cell edges inside rectangles", Par((tris.Count + stride - 1) / stride, 7, (ii, t, r, vx, vz) =>
        {
            var (l, j) = tris[ii * stride];
            float[] b = lakes[l].Bounds;
            float x0 = b[4 * j], z0 = b[4 * j + 1], x1 = b[4 * j + 2], z1 = b[4 * j + 3];
            for (int k = 1; k < ex.Length; k++)
                if (ex[k] >= x0 && ex[k] <= x1)
                    foreach (float zz in new[] { z0, z1, Rnd(r, z0, z1) })
                    { Check(s, idx, ex[k], zz, t); Check(s, idx, NcmData.Up(ex[k]), zz, t); Check(s, idx, NcmData.Down(ex[k]), zz, t); }
            for (int k = 1; k < ez.Length; k++)
                if (ez[k] >= z0 && ez[k] <= z1)
                    foreach (float xx in new[] { x0, x1, Rnd(r, x0, x1) })
                    { Check(s, idx, xx, ez[k], t); Check(s, idx, xx, NcmData.Up(ez[k]), t); Check(s, idx, xx, NcmData.Down(ez[k]), t); }
        }), all);
        Report("grid cell edges x map", Par(ex.Length, 8, (k, t, r, vx, vz) =>
        {
            for (int q = 0; q < 50; q++)
            {
                float zz = Rnd(r, minZ, maxZ), xx = Rnd(r, minX, maxX);
                Check(s, idx, ex[k], zz, t); Check(s, idx, NcmData.Up(ex[k]), zz, t); Check(s, idx, NcmData.Down(ex[k]), zz, t);
                if (k < ez.Length) { Check(s, idx, xx, ez[k], t); Check(s, idx, xx, NcmData.Up(ez[k]), t); Check(s, idx, xx, NcmData.Down(ez[k]), t); }
            }
        }), all);

        // 5. special values: NaN, infinities, signed zeros, extremes, the map box edges +- 1 ulp, a water point
        var (wl, wj) = tris[tris.Count / 2];
        float wx = (lakes[wl].Bounds[4 * wj] + lakes[wl].Bounds[4 * wj + 2]) / 2, wz = (lakes[wl].Bounds[4 * wj + 1] + lakes[wl].Bounds[4 * wj + 3]) / 2;
        var sp = new List<float> { float.NaN, -float.NaN, BitConverter.Int32BitsToSingle(0x7FC00001), float.PositiveInfinity, float.NegativeInfinity, 0f, -0f,
            float.Epsilon, -float.Epsilon, float.MaxValue, float.MinValue, 1e30f, -1e30f, 1e7f, -1e7f, wx, wz };
        foreach (float v in new[] { minX, minZ, maxX, maxZ })
        { sp.Add(v); sp.Add(NcmData.Up(v)); sp.Add(NcmData.Down(v)); sp.Add(v + 1e-3f); sp.Add(v - 1e-3f); }
        var special = new Tally();
        foreach (float a in sp) foreach (float b in sp) Check(s, idx, a, b, special);
        Report("special values (all pairs)", special, all);
    }

    private sealed class Pair { public float x0, z0, x1, z1; public double area; }

    private static List<Pair> OverlapPairs(List<LakeData> lakes, List<(int lake, int j)> tris)
    {
        const double cell = 2000;
        var grid = new Dictionary<long, List<int>>();
        for (int i = 0; i < tris.Count; i++)
        {
            float[] b = lakes[tris[i].lake].Bounds;
            int j = tris[i].j;
            long cx0 = (long)Math.Floor(b[4 * j] / cell), cx1 = (long)Math.Floor(b[4 * j + 2] / cell);
            long cz0 = (long)Math.Floor(b[4 * j + 1] / cell), cz1 = (long)Math.Floor(b[4 * j + 3] / cell);
            for (long cz = cz0; cz <= cz1; cz++)
                for (long cx = cx0; cx <= cx1; cx++)
                {
                    long key = (cz + 100000) * 1000000 + (cx + 100000);
                    if (!grid.TryGetValue(key, out var lst)) grid[key] = lst = new List<int>();
                    lst.Add(i);
                }
        }
        var seen = new HashSet<long>();
        var pairs = new List<Pair>();
        foreach (var lst in grid.Values)
            for (int a = 0; a < lst.Count; a++)
                for (int c = a + 1; c < lst.Count; c++)
                {
                    int p = lst[a], q = lst[c];
                    if (tris[p].lake == tris[q].lake) continue;
                    long key = (long)Math.Min(p, q) * tris.Count + Math.Max(p, q);
                    if (!seen.Add(key)) continue;
                    float[] bp = lakes[tris[p].lake].Bounds, bq = lakes[tris[q].lake].Bounds;
                    int jp = tris[p].j, jq = tris[q].j;
                    float x0 = Math.Max(bp[4 * jp], bq[4 * jq]), z0 = Math.Max(bp[4 * jp + 1], bq[4 * jq + 1]);
                    float x1 = Math.Min(bp[4 * jp + 2], bq[4 * jq + 2]), z1 = Math.Min(bp[4 * jp + 3], bq[4 * jq + 3]);
                    if (x0 <= x1 && z0 <= z1) pairs.Add(new Pair { x0 = x0, z0 = z0, x1 = x1, z1 = z1, area = ((double)x1 - x0) * ((double)z1 - z0) });
                }
        return pairs;
    }

    // ==================================================================================== synthetic stress

    private static void RunSynthetic(Tally all, int seeds)
    {
        Say("Synthetic stress (" + seeds + " random maps, each indexed at 4 cell sizes):");
        var t = new Tally();
        long built = 0, refused = 0, lakesTotal = 0;
        Parallel.For(0, seeds, seed =>
        {
            var local = new Tally();
            IList src = NcmData.MakeSynthetic(seed, out double D);
            object s = NcmData.NcmBuild(src);
            var lakes = NcmData.ReadLakes(s);
            if (lakes.Count == 0) return;
            Interlocked.Add(ref lakesTotal, lakes.Count);
            var r = new Random(seed + 1000003);
            float minX = NcmData.Get(s, "MinX"), minZ = NcmData.Get(s, "MinZ"), maxX = NcmData.Get(s, "MaxX"), maxZ = NcmData.Get(s, "MaxZ");
            double span = Math.Max((double)maxX - minX, (double)maxZ - minZ);
            foreach (double cs in new[] { 0.0, span / 3000 + 1e-9, span / 7.3 + 1e-9, 1e12 })
            {
                LakeIndex idx = LakeIndex.Build(s, null, cs);
                if (idx.Problem != null) { Interlocked.Increment(ref refused); continue; }
                Interlocked.Increment(ref built);
                var vx = new float[5];
                var vz = new float[5];
                foreach (LakeData l in lakes)
                {
                    for (int j = 0; j + 3 < l.Bounds.Length; j += 4)
                    {
                        float x0 = l.Bounds[j], z0 = l.Bounds[j + 1], x1 = l.Bounds[j + 2], z1 = l.Bounds[j + 3];
                        CheckVariants(s, idx, x0, z0, local, vx, vz); CheckVariants(s, idx, x1, z1, local, vx, vz);
                        CheckVariants(s, idx, x0, z1, local, vx, vz); CheckVariants(s, idx, x1, z0, local, vx, vz);
                        int tj = j / 4 * 6;
                        for (int e = 0; e < 3; e++)
                        {
                            float ax = l.Corners[tj + 2 * e], az = l.Corners[tj + 2 * e + 1];
                            float bx = l.Corners[tj + 2 * ((e + 1) % 3)], bz = l.Corners[tj + 2 * ((e + 1) % 3) + 1];
                            CheckVariants(s, idx, ax, az, local, vx, vz);
                            CheckVariants(s, idx, (float)(((double)ax + bx) / 2), (float)(((double)az + bz) / 2), local, vx, vz);
                        }
                        for (int k = 0; k < 6; k++) Check(s, idx, Rnd(r, x0, x1), Rnd(r, z0, z1), local);
                    }
                }
                for (int a = 0; a < lakes.Count; a++)
                    for (int b = a + 1; b < lakes.Count; b++)
                    {
                        float ix0 = Math.Max(lakes[a].MinX, lakes[b].MinX), iz0 = Math.Max(lakes[a].MinZ, lakes[b].MinZ);
                        float ix1 = Math.Min(lakes[a].MaxX, lakes[b].MaxX), iz1 = Math.Min(lakes[a].MaxZ, lakes[b].MaxZ);
                        if (ix0 <= ix1 && iz0 <= iz1)
                            for (int k = 0; k < 10; k++) Check(s, idx, Rnd(r, ix0, ix1), Rnd(r, iz0, iz1), local);
                    }
                for (int k = 0; k < 3000; k++) Check(s, idx, Rnd(r, -1.3 * D * 3, 1.3 * D * 3), Rnd(r, -1.3 * D * 3, 1.3 * D * 3), local);
                float[] ex = idx.EdgesX, ez = idx.EdgesZ;
                for (int k = 1; k < Math.Min(ex.Length, 400); k++) { float zz = Rnd(r, minZ, maxZ); Check(s, idx, ex[k], zz, local); Check(s, idx, NcmData.Down(ex[k]), zz, local); }
                for (int k = 1; k < Math.Min(ez.Length, 400); k++) { float xx = Rnd(r, minX, maxX); Check(s, idx, xx, ez[k], local); Check(s, idx, xx, NcmData.Down(ez[k]), local); }
                foreach (float a in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, minX, maxX, 0f, -0f })
                    foreach (float b in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, minZ, maxZ, 0f, -0f })
                        Check(s, idx, a, b, local);
            }
            t.Add(local);
        });
        Say(string.Format("  {0} indexes built over {1:N0} lakes in total, {2} refused", built, lakesTotal, refused));
        Report("synthetic maps", t, all);
    }

    /// <summary>Data the index must refuse (NCM's own LakeAt then answers): NaN and infinite vertices.</summary>
    private static void RunRefusals()
    {
        foreach (var (name, bad) in new[] { ("NaN vertex", float.NaN), ("infinite vertex", float.PositiveInfinity) })
        {
            IList list = NcmData.NewSourceList();
            list.Add(NcmData.NewSource("ok", 5f, new[] { 0f, 0f, 10f, 10f }, new[] { 0f, 10f, 10f, 0f }, new[] { 0, 1, 2, 0, 2, 3 }));
            list.Add(NcmData.NewSource("bad", 6f, new[] { 0f, bad, 10f }, new[] { 0f, 5f, 0f }, new[] { 0, 1, 2 }));
            object s;
            try { s = NcmData.NcmBuild(list); }
            catch (TargetInvocationException e)
            {
                Say("  refusal test, " + name + ": NCM's own LakeSurfaces.Build throws " + e.InnerException?.GetType().Name +
                    " (LakeWater.Read catches it and the map has no lake water), so no LakeAt can run on such data");
                continue;
            }
            LakeIndex idx = LakeIndex.Build(s);
            var t = new Tally();
            foreach (float x in new[] { -1f, 0f, 5f, 10f, float.NaN }) foreach (float z in new[] { -1f, 0f, 5f, 10f, float.NaN }) Check(s, idx, x, z, t);
            Say("  refusal test, " + name + ": " + (idx.Problem != null ? "refused (" + idx.Problem + ")" : "NOT refused") + "; " + t);
            Interlocked.Add(ref TotalPoints, t.Points);
            Interlocked.Add(ref TotalMismatch, t.Mismatch + (idx.Problem == null ? 1 : 0));
        }
    }

    // ==================================================================================== timing

    private static string Timing(object s, LakeIndex idx, List<LakeData> lakes, bool quick)
    {
        float minX = NcmData.Get(s, "MinX"), minZ = NcmData.Get(s, "MinZ"), maxX = NcmData.Get(s, "MaxX"), maxZ = NcmData.Get(s, "MaxZ");
        int n = quick ? 200000 : 1000000;
        var r = new Random(12345);
        var sets = new List<(string name, float[] x, float[] z)>();
        float[] ux = new float[n], uz = new float[n], bx = new float[n], bz = new float[n], wx = new float[n], wz = new float[n];
        var triList = new List<(int, int)>();
        for (int l = 0; l < lakes.Count; l++) for (int j = 0; j + 3 < lakes[l].Bounds.Length; j += 4) triList.Add((l, j));
        for (int i = 0; i < n; i++)
        {
            ux[i] = Rnd(r, minX, maxX); uz[i] = Rnd(r, minZ, maxZ);
            LakeData l = lakes[r.Next(lakes.Count)];
            bx[i] = Rnd(r, l.MinX, l.MaxX); bz[i] = Rnd(r, l.MinZ, l.MaxZ);
            var (tl, tj) = triList[r.Next(triList.Count)];
            float[] b = lakes[tl].Bounds;
            wx[i] = Rnd(r, b[tj], b[tj + 2]); wz[i] = Rnd(r, b[tj + 1], b[tj + 3]);
        }
        sets.Add(("uniform over the map", ux, uz));
        sets.Add(("in a random sheet's box", bx, bz));
        sets.Add(("on water (random rectangle)", wx, wz));

        var csv = new StringBuilder("set,cell_m,entries,retained_bytes,build_ms,original_ns,index_ns,mean_candidates,water_fraction\n");
        Say("Timing on .NET 8 (single thread, " + n.ToString("N0") + " calls per set, median of 5 runs after warm-up; the Mono glue run times the real patched method):");
        var origNs = new Dictionary<string, double>();
        foreach (var (name, xs, zs) in sets)
        {
            double o = Median(5, () => TimeOrig(s, xs, zs));
            double ix = Median(5, () => TimeIndex(idx, xs, zs));
            origNs[name] = o;
            double cand = 0; int water = 0;
            for (int i = 0; i < xs.Length; i++) { cand += Math.Max(0, idx.CandidatesAt(xs[i], zs[i])); if (Orig(s, xs[i], zs[i]) >= 0) water++; }
            Say(string.Format("  {0,-30} original {1,8:0.0} ns/call, index {2,6:0.0} ns/call ({3,5:0}x), mean {4:0.00} sheets listed in the cell, {5:0.0}% on water",
                name, o, ix, o / ix, cand / xs.Length, 100.0 * water / xs.Length));
            csv.AppendLine(string.Format("{0},{1:0.###},{2},{3},{4:0.0},{5:0.0},{6:0.00},{7:0.000},{8:0.0000}", name, idx.CellSize, idx.Entries, idx.RetainedBytes, idx.BuildMs, o, ix, cand / xs.Length, (double)water / xs.Length));
        }

        Say("Cell size sweep (index ns/call per set):");
        double span = Math.Max((double)maxX - minX, (double)maxZ - minZ);
        foreach (int cellsPerAxis in new[] { 64, 128, 256, 512, 1024, 2048 })
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            LakeIndex k = LakeIndex.Build(s, null, span / cellsPerAxis);
            long alloc = GC.GetAllocatedBytesForCurrentThread() - before;
            var parts = new List<string>();
            foreach (var (name, xs, zs) in sets)
            {
                double ix = Median(3, () => TimeIndex(k, xs, zs));
                double cand = 0;
                for (int i = 0; i < xs.Length; i++) cand += Math.Max(0, k.CandidatesAt(xs[i], zs[i]));
                parts.Add(string.Format("{0:0.0} ns ({1:0.00} listed)", ix, cand / xs.Length));
                csv.AppendLine(string.Format("{0},{1:0.###},{2},{3},{4:0.0},{5:0.0},{6:0.00},{7:0.000},", name, k.CellSize, k.Entries, k.RetainedBytes, k.BuildMs, origNs[name], ix, cand / xs.Length));
            }
            Say(string.Format("  {0,4} cells/axis ({1,7:0.0} m): {2,9:N0} entries, {3,6:0.00} MB retained, {4,6:0.00} MB allocated, build {5,6:0.0} ms | {6}",
                cellsPerAxis, k.CellSize, k.Entries, k.RetainedBytes / 1048576.0, alloc / 1048576.0, k.BuildMs, string.Join(" | ", parts)));
        }
        return csv.ToString();
    }

    private static double Median(int runs, Func<double> f)
    {
        f();   // warm-up
        var v = new double[runs];
        for (int i = 0; i < runs; i++) v[i] = f();
        Array.Sort(v);
        return v[runs / 2];
    }

    private static int _sink;

    private static double TimeOrig(object s, float[] xs, float[] zs)
    {
        var f = Orig;
        int acc = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < xs.Length; i++) acc += f(s, xs[i], zs[i]);
        double ns = sw.Elapsed.TotalMilliseconds * 1e6 / xs.Length;
        _sink += acc;
        return ns;
    }

    private static double TimeIndex(LakeIndex idx, float[] xs, float[] zs)
    {
        int acc = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < xs.Length; i++) { idx.TryLakeAt(xs[i], zs[i], out int lake); acc += lake; }
        double ns = sw.Elapsed.TotalMilliseconds * 1e6 / xs.Length;
        _sink += acc;
        return ns;
    }
}
