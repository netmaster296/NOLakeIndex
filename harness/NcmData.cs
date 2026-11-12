// NO Lake Index offline harness: shared access to NOCustomMaps' real compiled LakeSurfaces.
// Copyright (C) 2026 netmaster296
// SPDX-License-Identifier: GPL-3.0-or-later
//
// Compiled into both harness programs (.NET 8 equivalence harness and the Mono glue library), so it targets
// netstandard2.1 APIs only. Nothing of NOCustomMaps is transcribed: LakeSurfaces.Build and LakeAt are called in the
// loaded NOCustomMaps.dll. The one NOCustomMaps step re-done here is the Unity part of LakeWater.ReadSheets (1.4.2) that
// turns a mesh into a LakeSurfaces.Source: X = identity.MultiplyPoint3x4(v).x, Z likewise, SurfaceY = (min + max) / 2 of
// the used vertices' y, the sheet skipped if max - min > 0.05, the name without "Lake_".

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using NOLakeIndex;

namespace NOLakeIndexHarness
{
    public sealed class LakeData
    {
        public float Level, MinX, MinZ, MaxX, MaxZ;
        public float[] Corners, Bounds;
    }

    public static class NcmData
    {
        public static Assembly Ncm;
        public static Type T;
        public static NcmShape Shape;

        /// <summary>Loads NOCustomMaps.dll (read only) and finds LakeSurfaces; returns null or the problem.</summary>
        public static string Load(string ncmPath)
        {
            Ncm = Assembly.LoadFrom(ncmPath);
            T = Ncm.GetType(NcmShape.SurfacesTypeName, true);
            Shape = NcmShape.Find(T, out string problem);
            return problem;
        }

        public static string FileSha(string path)
        {
            using (var sha = SHA256.Create())
            using (var f = File.OpenRead(path))
            {
                var sb = new StringBuilder();
                foreach (byte b in sha.ComputeHash(f)) sb.Append(b.ToString("X2"));
                return sb.ToString();
            }
        }

        public static float Get(object o, string prop) => (float)T.GetProperty(prop).GetValue(o);

        /// <summary>A delegate onto NCM's LakeSurfaces.LakeAt (whatever Harmony has done to it at call time).</summary>
        public static Func<object, float, float, int> MakeOriginal()
        {
            var dm = new DynamicMethod("HarnessLakeAt", typeof(int), new[] { typeof(object), typeof(float), typeof(float) }, T, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, T);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, Shape.LakeAt);
            il.Emit(OpCodes.Ret);
            return (Func<object, float, float, int>)dm.CreateDelegate(typeof(Func<object, float, float, int>));
        }

        public static object NewSource(string name, float y, float[] x, float[] z, int[] tris)
        {
            Type st = T.GetNestedType("Source");
            object s = Activator.CreateInstance(st);
            st.GetField("Name").SetValue(s, name);
            st.GetField("SurfaceY").SetValue(s, y);
            st.GetField("X").SetValue(s, x);
            st.GetField("Z").SetValue(s, z);
            st.GetField("Triangles").SetValue(s, tris);
            return s;
        }

        public static IList NewSourceList() => (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(T.GetNestedType("Source")));

        /// <summary>NCM's own LakeSurfaces.Build(sources, seaLevel 0), as LakeWater.ReadSheets calls it.</summary>
        public static object NcmBuild(IList sources)
        {
            MethodInfo build = T.GetMethod("Build", BindingFlags.Public | BindingFlags.Static);
            return build.Invoke(null, new object[] { sources, 0f });
        }

        /// <summary>
        /// sheets.bin (written by export_sheets.py from the map bundle) -> Sources exactly as LakeWater.ReadSheets makes
        /// them. Format: int32 count; per sheet: int32 name byte length, UTF-8 name, int32 nv, float32 x[nv], y[nv], z[nv],
        /// int32 nt, int32 tris[nt], little endian. export_sheets.py checks that every transform is identity.
        /// </summary>
        public static object BuildFromSheets(string path, out int sheets)
        {
            IList list = NewSourceList();
            using (var br = new BinaryReader(File.OpenRead(path)))
            {
                sheets = br.ReadInt32();
                for (int i = 0; i < sheets; i++)
                {
                    string name = Encoding.UTF8.GetString(br.ReadBytes(br.ReadInt32()));
                    int nv = br.ReadInt32();
                    float[] vx = Floats(br, nv), vy = Floats(br, nv), vz = Floats(br, nv);
                    int nt = br.ReadInt32();
                    var tris = new int[nt];
                    for (int k = 0; k < nt; k++) tris[k] = br.ReadInt32();
                    if (nv == 0 || nt < 3) continue;
                    var used = new bool[nv];
                    bool ok = true;
                    foreach (int t in tris) { if (t < 0 || t >= nv) { ok = false; break; } used[t] = true; }
                    if (!ok) continue;
                    var x = new float[nv];
                    var z = new float[nv];
                    float lo = float.MaxValue, hi = float.MinValue;
                    for (int k = 0; k < nv; k++)
                    {
                        // Matrix4x4.MultiplyPoint3x4 with the identity matrix, in float.
                        float px = vx[k], py = vy[k], pz = vz[k];
                        x[k] = 1f * px + 0f * py + 0f * pz + 0f;
                        float y = 0f * px + 1f * py + 0f * pz + 0f;
                        z[k] = 0f * px + 0f * py + 1f * pz + 0f;
                        if (used[k]) { lo = Math.Min(lo, y); hi = Math.Max(hi, y); }
                    }
                    if (hi - lo > 0.05f) continue;
                    list.Add(NewSource(name.StartsWith("Lake_", StringComparison.Ordinal) ? name.Substring(5) : name, (lo + hi) * 0.5f, x, z, tris));
                }
            }
            return NcmBuild(list);
        }

        private static float[] Floats(BinaryReader br, int n)
        {
            var a = new float[n];
            for (int i = 0; i < n; i++) a[i] = br.ReadSingle();
            return a;
        }

        /// <summary>NCM's own per-lake data (what Contains uses), for generating test points.</summary>
        public static List<LakeData> ReadLakes(object surfaces)
        {
            var arr = (Array)Shape.Lakes.GetValue(surfaces);
            FieldInfo corners = Shape.Lake.GetField("Corners", BindingFlags.Public | BindingFlags.Instance);
            var list = new List<LakeData>();
            foreach (object l in arr)
                list.Add(new LakeData
                {
                    Level = (float)Shape.SurfaceY.GetValue(l),
                    MinX = (float)Shape.LakeMinX.GetValue(l), MinZ = (float)Shape.LakeMinZ.GetValue(l),
                    MaxX = (float)Shape.LakeMaxX.GetValue(l), MaxZ = (float)Shape.LakeMaxZ.GetValue(l),
                    Corners = (float[])corners.GetValue(l), Bounds = (float[])Shape.Bounds.GetValue(l)
                });
            return list;
        }

        /// <summary>The next float up / down (as MathF.BitIncrement / BitDecrement).</summary>
        public static float Up(float v)
        {
            if (float.IsNaN(v) || float.IsPositiveInfinity(v)) return v;
            if (v == 0f) return float.Epsilon;
            int b = BitConverter.SingleToInt32Bits(v);
            return BitConverter.Int32BitsToSingle(v > 0f ? b + 1 : b - 1);
        }

        public static float Down(float v)
        {
            if (float.IsNaN(v) || float.IsNegativeInfinity(v)) return v;
            if (v == 0f) return -float.Epsilon;
            int b = BitConverter.SingleToInt32Bits(v);
            return BitConverter.Int32BitsToSingle(v > 0f ? b - 1 : b + 1);
        }

        public static float Rnd(Random r, double lo, double hi) => (float)(lo + r.NextDouble() * (hi - lo));

        private static readonly float[] LevelPool = { 1f, 2f, 2f, 2f, 3f, 0.001f, 10.5f, 100f, 0f, -5f, 2190f, 2190f, float.Epsilon, 1e-30f };

        /// <summary>Random sheets: axis-aligned rectangles (either diagonal), arbitrary triangles of either winding,
        /// degenerate and duplicate triangles, huge covering triangles and slivers; coordinates snapped to a step so edges
        /// coincide exactly; levels from a small pool so ties are common; rectangles reused across sheets.</summary>
        public static IList MakeSynthetic(int seed, out double domain)
        {
            var r = new Random(seed);
            double D = new[] { 1.0, 10.0, 100.0, 1000.0, 50000.0, 250000.0 }[r.Next(6)];
            double g = new[] { 1.0, 0.5, 0.25, 0.1, 10.0, 0.001, 0.0 }[r.Next(7)];
            domain = D;
            float Snap(double v) => g > 0 ? (float)(Math.Round(v / g) * g) : (float)v;
            double U(double lo, double hi) => lo + r.NextDouble() * (hi - lo);
            var pool = new List<float[]>();
            IList list = NewSourceList();
            int nSheets = 1 + r.Next(r.Next(3) == 0 ? 100 : 12);
            for (int s = 0; s < nSheets; s++)
            {
                float level = LevelPool[r.Next(LevelPool.Length)];
                var X = new List<float>();
                var Z = new List<float>();
                var tri = new List<int>();
                int nT = 1 + r.Next(30);
                for (int k = 0; k < nT; k++)
                {
                    int kind = r.Next(12);
                    int b = X.Count;
                    if (kind <= 5)
                    {
                        float[] rect;
                        if (pool.Count > 0 && r.Next(3) == 0) rect = pool[r.Next(pool.Count)];
                        else
                        {
                            double w = D * Math.Pow(10, -U(0, 3)), h = D * Math.Pow(10, -U(0, 3));
                            double cx = U(-D, D), cz = U(-D, D);
                            rect = new[] { Snap(cx - w / 2), Snap(cz - h / 2), Snap(cx + w / 2), Snap(cz + h / 2) };
                            if (r.Next(4) == 0 && pool.Count > 0)   // share an edge with an earlier rectangle
                                rect[0] = pool[r.Next(pool.Count)][2];
                            pool.Add(rect);
                        }
                        X.Add(rect[0]); Z.Add(rect[1]); X.Add(rect[0]); Z.Add(rect[3]); X.Add(rect[2]); Z.Add(rect[3]); X.Add(rect[2]); Z.Add(rect[1]);
                        if (r.Next(2) == 0) tri.AddRange(new[] { b, b + 1, b + 2, b, b + 2, b + 3 });
                        else tri.AddRange(new[] { b, b + 1, b + 3, b + 1, b + 2, b + 3 });
                    }
                    else if (kind <= 8)
                    {
                        for (int v = 0; v < 3; v++) { X.Add(Snap(U(-D, D))); Z.Add(Snap(U(-D, D))); }
                        if (r.Next(2) == 0) tri.AddRange(new[] { b, b + 1, b + 2 }); else tri.AddRange(new[] { b, b + 2, b + 1 });
                    }
                    else if (kind == 9)
                    {
                        double ax = U(-D, D), az = U(-D, D), dx = U(-D, D) / 4, dz = U(-D, D) / 4;
                        X.Add(Snap(ax)); Z.Add(Snap(az)); X.Add(Snap(ax + dx)); Z.Add(Snap(az + dz)); X.Add(Snap(ax + 2 * dx)); Z.Add(Snap(az + 2 * dz));
                        tri.AddRange(new[] { b, b + 1, b + 2 });
                        if (r.Next(2) == 0) tri.AddRange(new[] { b, b, b + 1 });
                    }
                    else if (kind == 10)
                    {
                        X.Add(Snap(-3 * D)); Z.Add(Snap(-3 * D)); X.Add(Snap(3 * D)); Z.Add(Snap(-3 * D)); X.Add(Snap(0)); Z.Add(Snap(3 * D));
                        tri.AddRange(new[] { b, b + 1, b + 2 });
                    }
                    else
                    {
                        double ax = U(-D, D), az = U(-D, D), L = U(0, D);
                        X.Add(Snap(ax)); Z.Add(Snap(az)); X.Add(Snap(ax + L)); Z.Add((float)(az + Math.Max(g, 1e-4))); X.Add(Snap(ax + 2 * L)); Z.Add(Snap(az));
                        tri.AddRange(new[] { b, b + 1, b + 2 });
                    }
                }
                if (r.Next(60) == 0) tri.AddRange(new[] { 0, 1, X.Count });   // an index past the vertices: NCM drops the sheet
                list.Add(NewSource("s" + s, level, X.ToArray(), Z.ToArray(), tri.ToArray()));
            }
            return list;
        }
    }
}
