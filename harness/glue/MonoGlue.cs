// NO Lake Index offline harness: the Harmony integration test, run on the game's own Mono runtime with BepInEx's
// HarmonyX (run_mono_glue.py hosts it; the game itself is not started). Copyright (C) 2026 netmaster296.
// SPDX-License-Identifier: GPL-3.0-or-later
//
// 1. Records NOCustomMaps' unpatched LakeAt answers for ~1M points on the real map and 100k on a synthetic map, and
//    times the unpatched method.
// 2. Installs the plugin through its real Plugin.Install (code check, Harmony patch) and replays every point through
//    the patched LakeAt: every answer must equal the recorded one.
// 3. Adds observer patches shaped like NOTelemetry's probe (void prefix with out __state at Priority.First and a
//    finalizer at Priority.Last, also on the plugin's own Prefix/Postfix), a late void prefix and a reading postfix:
//    the plugin must keep answering, the observers must see every call, the answers must stay identical.
// 4. Adds, one at a time, patches that can change the answer (bool prefix, ref __result postfix, pass-through
//    postfix, transpiler, IL manipulator, ref-argument prefix, __args prefix, ref __result finalizer, bool prefix on
//    Contains): the plugin must stand aside (0 answers from the index) with identical answers, and come back after unpatch.
// 5. Times the patched method on Mono.
// Paths come from NOLAKEINDEX_NCM, NOLAKEINDEX_SHEETS and NOLAKEINDEX_OUT (set by run_mono_glue.py).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using MonoMod.Cil;
using NOLakeIndex;

namespace NOLakeIndexHarness
{
    public struct ObsState { public long Start; }

    public static class Observers
    {
        public static long Pre, Fin, OwnPre, OwnFin, Late, Post;
        public static void Prefix(out ObsState __state) { __state = default; __state.Start = 1; Pre++; }
        public static Exception Finalizer(ObsState __state, Exception __exception) { if (__state.Start == 1) Fin++; return __exception; }
        public static void OwnPrefix(out ObsState __state) { __state = default; __state.Start = 1; OwnPre++; }
        public static Exception OwnFinalizer(ObsState __state, Exception __exception) { if (__state.Start == 1) OwnFin++; return __exception; }
        public static void LatePrefix(float x) { Late++; }
        public static void ReadingPostfix(int __result) { Post++; }
    }

    public static class Foreign
    {
        public static bool BoolPrefix() => true;
        public static void RefResultPostfix(ref int __result) { }
        public static int PassThroughPostfix(int __result) => __result;
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code) => code;
        public static void Manipulator(ILContext il) { }
        public static void RefArgPrefix(ref float x) { }
        public static void ArgsPrefix(object[] __args) { }
        public static void RefResultFinalizer(ref int __result) { }
        public static bool BoolPrefixOnContains() => true;
    }

    public static class MonoGlue
    {
        private sealed class Capture : ILogListener
        {
            public readonly List<string> Lines = new List<string>();
            public void LogEvent(object sender, LogEventArgs e) { lock (Lines) Lines.Add(e.Level + ": " + e.Data); }
            public void Dispose() { }
        }

        private static readonly StringBuilder Out = new StringBuilder();
        private static int _failures;
        private const BindingFlags S = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        private static void Say(string s) { Console.WriteLine(s); Out.AppendLine(s); }
        private static void Expect(bool ok, string what) { if (!ok) { _failures++; Say("  FAILED: " + what); } }

        private static long Stat(string name) => (long)typeof(Plugin).GetField(name, S).GetValue(null);
        private static bool ForeignFlag => (bool)typeof(Plugin).GetField("_foreign", S).GetValue(null);
        private static void Recheck() => typeof(Plugin).GetMethod("RecheckPatches", S).Invoke(null, null);

        public static int Run()
        {
            string outDir = Environment.GetEnvironmentVariable("NOLAKEINDEX_OUT") ?? "results";
            try
            {
                Directory.CreateDirectory(outDir);
                Body();
            }
            catch (Exception e)
            {
                _failures++;
                Say("GLUE TEST CRASHED: " + e);
            }
            Say(_failures == 0 ? "GLUE RESULT: all checks passed" : "GLUE RESULT: " + _failures + " check(s) FAILED");
            try { File.WriteAllText(Path.Combine(outDir, "glue-mono.txt"), Out.ToString()); } catch (Exception) { }
            return _failures == 0 ? 0 : 1;
        }

        private static void Body()
        {
            Type monoRuntime = Type.GetType("Mono.Runtime");
            string monoVersion = monoRuntime == null ? "not Mono" : (string)monoRuntime.GetMethod("GetDisplayName", S).Invoke(null, null);
            Say("NOLakeIndex Mono glue test, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ", runtime: Mono " + monoVersion +
                ", HarmonyX " + typeof(Harmony).Assembly.GetName().Version + ", BepInEx " + typeof(ManualLogSource).Assembly.GetName().Version);
            Say("plugin DLL: " + NcmData.FileSha(typeof(Plugin).Assembly.Location) + ", " + new FileInfo(typeof(Plugin).Assembly.Location).Length + " bytes");

            string ncmPath = Environment.GetEnvironmentVariable("NOLAKEINDEX_NCM");
            string sheets = Environment.GetEnvironmentVariable("NOLAKEINDEX_SHEETS");
            string problem = NcmData.Load(ncmPath);
            Expect(problem == null, "NcmShape.Find: " + problem);
            Say("NOCustomMaps DLL: " + NcmData.FileSha(ncmPath) + ", module " + NcmData.Ncm.ManifestModule.ModuleVersionId.ToString("D"));
            int same = 0;
            MethodBase[] checkedMethods = NcmData.Shape.CheckedMethods();
            for (int i = 0; i < checkedMethods.Length; i++)
                if (NcmShape.Sha256(NcmShape.IlText(checkedMethods[i])) == NcmShape.KnownIl[i]) same++;
            Say("token-free IL fingerprints computed on Mono equal KnownIl: " + same + " of " + checkedMethods.Length);
            Expect(same == checkedMethods.Length, "IL fingerprints on Mono");

            var cap = new Capture();
            var src = new ManualLogSource("NO Lake Index");
            Logger.Sources.Add(src);
            Logger.Listeners.Add(cap);
            typeof(Plugin).GetField("Log", S).SetValue(null, src);

            Func<object, float, float, int> lakeAt = NcmData.MakeOriginal();
            object map = NcmData.BuildFromSheets(sheets, out int sheetCount);
            object syn = NcmData.NcmBuild(NcmData.MakeSynthetic(7, out double synD));
            var points = MakePoints(map, syn, synD);
            Say("points: " + points.Count.ToString("N0", CultureInfo.InvariantCulture) + " (" + sheetCount + "-sheet map and a synthetic map, with NaN, infinities and edges)");

            // 1. NCM's own answers, before any patch
            var expected = new int[points.Count];
            for (int i = 0; i < points.Count; i++) expected[i] = lakeAt(points[i].Map, points[i].X, points[i].Z);
            var timing = TimingSets(map);
            var before = new Dictionary<string, double>();
            foreach (var t in timing) before[t.Key] = Median(3, () => TimeCalls(lakeAt, map, t.Value.Item1, t.Value.Item2));

            // 2. the real install path and Harmony patch
            string install = (string)typeof(Plugin).GetMethod("Install", S).Invoke(null, new object[] { NcmData.Ncm, "1.4.2" });
            Expect(install == null, "Plugin.Install: " + install);
            Pass("plugin alone", lakeAt, points, expected, true);

            // 3. observers, NOTelemetry-shaped, also on the plugin's own patch methods, plus a late prefix and a reading postfix
            var tele = new Harmony("com.jack.notelemetry");
            tele.Patch(NcmData.Shape.LakeAt, prefix: new HarmonyMethod(typeof(Observers), nameof(Observers.Prefix)) { priority = Priority.First },
                       finalizer: new HarmonyMethod(typeof(Observers), nameof(Observers.Finalizer)) { priority = Priority.Last });
            foreach (string own in new[] { "Prefix", "Postfix" })
                tele.Patch(typeof(Plugin).GetMethod(own, S), prefix: new HarmonyMethod(typeof(Observers), nameof(Observers.OwnPrefix)) { priority = Priority.First },
                           finalizer: new HarmonyMethod(typeof(Observers), nameof(Observers.OwnFinalizer)) { priority = Priority.Last });
            var late = new Harmony("test.lateobserver");
            late.Patch(NcmData.Shape.LakeAt, prefix: new HarmonyMethod(typeof(Observers), nameof(Observers.LatePrefix)) { priority = Priority.Last },
                       postfix: new HarmonyMethod(typeof(Observers), nameof(Observers.ReadingPostfix)));
            Recheck();
            Expect(!ForeignFlag, "observers made the plugin stand aside");
            long pre0 = Observers.Pre, fin0 = Observers.Fin, own0 = Observers.OwnPre, ownFin0 = Observers.OwnFin, late0 = Observers.Late, post0 = Observers.Post;
            Pass("with observers (NOTelemetry shape)", lakeAt, points, expected, true);
            long n = points.Count;
            Say(string.Format(CultureInfo.InvariantCulture, "  observer prefix ran {0:N0}, finalizer {1:N0}, on the plugin's Prefix+Postfix {2:N0}/{3:N0}, late prefix {4:N0}, reading postfix {5:N0} times for {6:N0} calls",
                Observers.Pre - pre0, Observers.Fin - fin0, Observers.OwnPre - own0, Observers.OwnFin - ownFin0, Observers.Late - late0, Observers.Post - post0, n));
            Expect(Observers.Pre - pre0 == n && Observers.Fin - fin0 == n, "the NOTelemetry-shaped pair did not see every call");
            Expect(Observers.OwnPre - own0 == 2 * n && Observers.OwnFin - ownFin0 == 2 * n, "the observers on the plugin's own methods did not see every call");
            Expect(Observers.Post - post0 == n, "the reading postfix did not see every call");

            var withObservers = new Dictionary<string, double>();
            foreach (var t in timing) withObservers[t.Key] = Median(3, () => TimeCalls(lakeAt, map, t.Value.Item1, t.Value.Item2));
            late.UnpatchSelf();
            tele.UnpatchSelf();
            Recheck();
            var alone = new Dictionary<string, double>();
            foreach (var t in timing) alone[t.Key] = Median(3, () => TimeCalls(lakeAt, map, t.Value.Item1, t.Value.Item2));

            // 4. patches that can change the answer, one at a time
            var sub = points.GetRange(0, Math.Min(points.Count, 200000));
            var subExpected = new int[sub.Count];
            Array.Copy(expected, subExpected, sub.Count);
            Foreign1("bool prefix", h => h.Patch(NcmData.Shape.LakeAt, prefix: M(nameof(Foreign.BoolPrefix))), lakeAt, sub, subExpected);
            Foreign1("postfix with ref __result", h => h.Patch(NcmData.Shape.LakeAt, postfix: M(nameof(Foreign.RefResultPostfix))), lakeAt, sub, subExpected);
            Foreign1("pass-through postfix", h => h.Patch(NcmData.Shape.LakeAt, postfix: M(nameof(Foreign.PassThroughPostfix))), lakeAt, sub, subExpected);
            Foreign1("transpiler", h => h.Patch(NcmData.Shape.LakeAt, transpiler: M(nameof(Foreign.Transpiler))), lakeAt, sub, subExpected);
            Foreign1("IL manipulator", h => h.Patch(NcmData.Shape.LakeAt, ilmanipulator: M(nameof(Foreign.Manipulator))), lakeAt, sub, subExpected);
            Foreign1("void prefix with ref x", h => h.Patch(NcmData.Shape.LakeAt, prefix: M(nameof(Foreign.RefArgPrefix))), lakeAt, sub, subExpected);
            Foreign1("void prefix with __args", h => h.Patch(NcmData.Shape.LakeAt, prefix: M(nameof(Foreign.ArgsPrefix))), lakeAt, sub, subExpected);
            Foreign1("finalizer with ref __result", h => h.Patch(NcmData.Shape.LakeAt, finalizer: M(nameof(Foreign.RefResultFinalizer))), lakeAt, sub, subExpected);
            Foreign1("bool prefix on Contains", h => h.Patch(NcmData.Shape.Contains, prefix: M(nameof(Foreign.BoolPrefixOnContains))), lakeAt, sub, subExpected);

            // 5. timing on Mono
            Say("Timing on Mono (median of 3 runs of 200,000 calls, after the index has verified):");
            foreach (var t in timing)
                Say(string.Format(CultureInfo.InvariantCulture, "  {0,-30} unpatched LakeAt {1,7:0.0} ns/call; patched, index answering {2,6:0.0} ns/call ({3:0}x); with the observers {4,6:0.0} ns/call",
                    t.Key, before[t.Key], alone[t.Key], before[t.Key] / alone[t.Key], withObservers[t.Key]));
            foreach (var t in timing)
                Say(string.Format(CultureInfo.InvariantCulture, "  at 2,519 calls/frame, {0,-30}: {1:0.000} ms/frame unpatched, {2:0.000} ms/frame patched",
                    t.Key, before[t.Key] * 2519 / 1e6, alone[t.Key] * 2519 / 1e6));

            Say("log lines written by the plugin:");
            lock (cap.Lines) foreach (string line in cap.Lines) Say("  " + line);
        }

        private static HarmonyMethod M(string name) => new HarmonyMethod(typeof(Foreign).GetMethod(name));

        private struct Pt { public object Map; public float X, Z; }

        private static void Pass(string name, Func<object, float, float, int> lakeAt, List<Pt> pts, int[] expected, bool expectServed)
        {
            long served0 = Stat("_served"), audited0 = Stat("_audited"), aside0 = Stat("_aside");
            long wrong = 0;
            string first = null;
            for (int i = 0; i < pts.Count; i++)
            {
                int got = lakeAt(pts[i].Map, pts[i].X, pts[i].Z);
                if (got != expected[i])
                {
                    wrong++;
                    if (first == null) first = string.Format(CultureInfo.InvariantCulture, "x={0:R} z={1:R} expected {2} got {3}", pts[i].X, pts[i].Z, expected[i], got);
                }
            }
            long served = Stat("_served") - served0;
            Say(string.Format(CultureInfo.InvariantCulture, "{0,-36} {1,9:N0} calls: {2,9:N0} answered by the index, {3,7:N0} checked against NCM, {4,7:N0} left to NCM; {5} different from NCM{6}",
                name + ":", pts.Count, served, Stat("_audited") - audited0, Stat("_aside") - aside0, wrong, first == null ? "" : " (first: " + first + ")"));
            Expect(wrong == 0, name + ": answers differ");
            Expect(expectServed ? served > 0 : served == 0, name + (expectServed ? ": the index never answered" : ": the index answered while it should stand aside"));
        }

        private static void Foreign1(string what, Action<Harmony> patch, Func<object, float, float, int> lakeAt, List<Pt> pts, int[] expected)
        {
            var h = new Harmony("test.foreign");
            patch(h);
            Recheck();
            Expect(ForeignFlag, what + ": not counted as foreign");
            Pass("foreign " + what, lakeAt, pts, expected, false);
            h.UnpatchSelf();
            Recheck();
            Expect(!ForeignFlag, what + ": still foreign after unpatch");
            Pass("  after unpatch", lakeAt, pts.GetRange(0, 20000), expected, true);
        }

        private static List<Pt> MakePoints(object map, object syn, double synD)
        {
            var r = new Random(4242);
            var pts = new List<Pt>();
            var lakes = NcmData.ReadLakes(map);
            float minX = NcmData.Get(map, "MinX"), minZ = NcmData.Get(map, "MinZ"), maxX = NcmData.Get(map, "MaxX"), maxZ = NcmData.Get(map, "MaxZ");
            double padX = (maxX - minX) * 0.1, padZ = (maxZ - minZ) * 0.1;
            void Add(object m, float x, float z) => pts.Add(new Pt { Map = m, X = x, Z = z });
            // rectangle corners, edge midpoints and centre, each at v, v +- 1 ulp, v +- 1e-3 (every 100th triangle)
            int tri = 0;
            foreach (LakeData l in lakes)
                for (int j = 0; j + 3 < l.Bounds.Length; j += 4, tri++)
                {
                    if (tri % 100 != 0) continue;
                    float x0 = l.Bounds[j], z0 = l.Bounds[j + 1], x1 = l.Bounds[j + 2], z1 = l.Bounds[j + 3];
                    float xm = (float)(((double)x0 + x1) / 2), zm = (float)(((double)z0 + z1) / 2);
                    foreach (var c in new[] { (x0, z0), (x0, z1), (x1, z0), (x1, z1), (xm, z0), (xm, z1), (x0, zm), (x1, zm), (xm, zm) })
                        foreach (float vx in new[] { c.Item1, NcmData.Up(c.Item1), NcmData.Down(c.Item1), c.Item1 + 1e-3f, c.Item1 - 1e-3f })
                            foreach (float vz in new[] { c.Item2, NcmData.Up(c.Item2), NcmData.Down(c.Item2), c.Item2 + 1e-3f, c.Item2 - 1e-3f })
                                Add(map, vx, vz);
                }
            for (int k = 0; k < 300000; k++) Add(map, NcmData.Rnd(r, minX - padX, maxX + padX), NcmData.Rnd(r, minZ - padZ, maxZ + padZ));
            for (int k = 0; k < 300000; k++) { LakeData l = lakes[r.Next(lakes.Count)]; Add(map, NcmData.Rnd(r, l.MinX, l.MaxX), NcmData.Rnd(r, l.MinZ, l.MaxZ)); }
            for (int k = 0; k < 200000; k++)
            {
                LakeData l = lakes[r.Next(lakes.Count)];
                int j = r.Next(l.Bounds.Length / 4) * 4;
                Add(map, NcmData.Rnd(r, l.Bounds[j] - 20, l.Bounds[j + 2] + 20), NcmData.Rnd(r, l.Bounds[j + 1] - 20, l.Bounds[j + 3] + 20));
            }
            var sp = new List<float> { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0f, -0f, float.MaxValue, float.MinValue, minX, maxX, minZ, maxZ,
                NcmData.Up(maxX), NcmData.Down(minX), lakes[0].MinX, lakes[0].MaxZ };
            foreach (float a in sp) foreach (float b in sp) Add(map, a, b);
            for (int k = 0; k < 100000; k++)
                Add(syn, k % 97 == 0 ? float.NaN : NcmData.Rnd(r, -1.3 * synD * 3, 1.3 * synD * 3), NcmData.Rnd(r, -1.3 * synD * 3, 1.3 * synD * 3));
            // shuffle so the first 10,000 (verified) calls are a mix of everything
            for (int i = pts.Count - 1; i > 0; i--) { int j = r.Next(i + 1); var t = pts[i]; pts[i] = pts[j]; pts[j] = t; }
            return pts;
        }

        private static Dictionary<string, Tuple<float[], float[]>> TimingSets(object map)
        {
            var r = new Random(12345);
            var lakes = NcmData.ReadLakes(map);
            float minX = NcmData.Get(map, "MinX"), minZ = NcmData.Get(map, "MinZ"), maxX = NcmData.Get(map, "MaxX"), maxZ = NcmData.Get(map, "MaxZ");
            const int n = 200000;
            float[] ux = new float[n], uz = new float[n], bx = new float[n], bz = new float[n], wx = new float[n], wz = new float[n];
            for (int i = 0; i < n; i++)
            {
                ux[i] = NcmData.Rnd(r, minX, maxX); uz[i] = NcmData.Rnd(r, minZ, maxZ);
                LakeData l = lakes[r.Next(lakes.Count)];
                bx[i] = NcmData.Rnd(r, l.MinX, l.MaxX); bz[i] = NcmData.Rnd(r, l.MinZ, l.MaxZ);
                LakeData w = lakes[r.Next(lakes.Count)];
                int j = r.Next(w.Bounds.Length / 4) * 4;
                wx[i] = NcmData.Rnd(r, w.Bounds[j], w.Bounds[j + 2]); wz[i] = NcmData.Rnd(r, w.Bounds[j + 1], w.Bounds[j + 3]);
            }
            return new Dictionary<string, Tuple<float[], float[]>>
            {
                { "uniform over the map", Tuple.Create(ux, uz) },
                { "in a random sheet's box", Tuple.Create(bx, bz) },
                { "on water (random rectangle)", Tuple.Create(wx, wz) },
            };
        }

        private static double Median(int runs, Func<double> f)
        {
            f();
            var v = new double[runs];
            for (int i = 0; i < runs; i++) v[i] = f();
            Array.Sort(v);
            return v[runs / 2];
        }

        private static int _sink;

        private static double TimeCalls(Func<object, float, float, int> f, object map, float[] xs, float[] zs)
        {
            int acc = 0;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < xs.Length; i++) acc += f(map, xs[i], zs[i]);
            double ns = sw.Elapsed.TotalMilliseconds * 1e6 / xs.Length;
            _sink += acc;
            return ns;
        }
    }
}
