// NO Lake Index - a spatial index for NOCustomMaps' lake lookup that returns exactly the same answers.
// Copyright (C) 2026 netmaster296
// SPDX-License-Identifier: GPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any
// later version. It is distributed WITHOUT ANY WARRANTY. See the LICENSE file.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace NOLakeIndex
{
    /// <summary>
    /// NOCustomMaps 1.4.2 answers "which lake is at (x, z)" (LakeSurfaces.LakeAt) by testing every lake sheet of the map
    /// on every call. This plugin puts a Harmony prefix on LakeAt that answers from a grid index built from the same
    /// LakeSurfaces object, calling NOCustomMaps' own Contains for the few sheets near the point, so every answer is the
    /// one LakeAt would give (see LakeIndex for the argument). The first lookups on every new index, and one lookup in
    /// AuditEveryNthLookup after that, are answered by NOCustomMaps itself and compared; any difference turns the index off.
    /// </summary>
    [BepInPlugin(Id, "NO Lake Index", Version)]
    [BepInDependency(CustomMapsId, BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Id = "com.jack.nolakeindex";
        public const string Version = "1.0.0";
        private const string CustomMapsId = "com.javoski.custommaps";
        private const float PatchCheckSeconds = 30f;

        internal static ManualLogSource Log;
        private static ConfigEntry<bool> Enabled;
        private static ConfigEntry<int> VerifyFirst, AuditEvery;
        private static int _verifyFirst = 10000, _auditEvery = 4096;

        private static NcmShape _shape;
        private static MethodBase _lakeAt;
        private static volatile LakeIndex _last;
        private static volatile bool _foreign;
        private static string _patchPicture;
        private static readonly ConditionalWeakTable<object, LakeIndex> _indexes = new ConditionalWeakTable<object, LakeIndex>();
        private static readonly object _gate = new object();
        private static readonly HashSet<string> _said = new HashSet<string>();

        private static long _served, _audited, _aside, _reportedServed;
        private static float _nextReport, _nextPatchCheck;

        /// <summary>What the prefix hands the postfix: the index and its own answer when this call is checked.</summary>
        public struct Check
        {
            public LakeIndex Index;
            public int Ours;
        }

        private void Awake()
        {
            Log = Logger;
            Enabled = Config.Bind("General", "Enabled", true,
                "Answer NOCustomMaps' lake lookups (LakeSurfaces.LakeAt) from a grid index. The answers are the same; only faster.");
            VerifyFirst = Config.Bind("General", "VerifyFirstLookups", 10000,
                "For every new lake index, this many lookups are answered by NOCustomMaps itself and compared with the index " +
                "before the index answers. Any difference turns the index off for that map.");
            AuditEvery = Config.Bind("General", "AuditEveryNthLookup", 4096,
                "After that, one lookup in this many is still answered by NOCustomMaps and compared (0 = never).");
            _verifyFirst = Math.Max(0, VerifyFirst.Value);
            _auditEvery = Math.Max(0, AuditEvery.Value);

            if (!Enabled.Value) { Log.LogInfo("disabled in the config; NOCustomMaps answers its own lake lookups"); return; }
            if (!Chainloader.PluginInfos.TryGetValue(CustomMapsId, out PluginInfo ncm) || ncm?.Instance == null)
            {
                Log.LogInfo("NOCustomMaps is not loaded; nothing to do");
                return;
            }
            Install(ncm.Instance.GetType().Assembly, ncm.Metadata.Version.ToString());
        }

        /// <summary>
        /// Checks NOCustomMaps' LakeSurfaces (members and code) and patches LakeAt. Returns null when patched, otherwise
        /// the reason it stands aside (already logged). Separate from Awake so the offline harness runs this same path.
        /// </summary>
        internal static string Install(Assembly customMaps, string version)
        {
            try
            {
                Type surfaces = customMaps.GetType(NcmShape.SurfacesTypeName, false);
                NcmShape shape = NcmShape.Find(surfaces, out string problem);
                if (shape == null)
                {
                    Log.LogWarning("standing aside, NOCustomMaps " + version + " is not shaped as expected: " + problem);
                    return problem;
                }
                problem = shape.CheckCode(out string how);
                if (problem != null)
                {
                    Log.LogWarning("standing aside: " + problem + ". NOCustomMaps " + version + " answers its own lake lookups.");
                    return problem;
                }
                _shape = shape;
                var harmony = new Harmony(Id);
                harmony.Patch(shape.LakeAt, prefix: new HarmonyMethod(typeof(Plugin), nameof(Prefix)), postfix: new HarmonyMethod(typeof(Plugin), nameof(Postfix)));
                _lakeAt = shape.LakeAt;
                Log.LogInfo("NO Lake Index " + Version + " patched CustomMaps.LakeSurfaces.LakeAt (NOCustomMaps " + version + ", " + how +
                            "); verify first " + _verifyFirst + ", audit 1 in " + (_auditEvery > 0 ? _auditEvery.ToString(CultureInfo.InvariantCulture) : "never"));
                RecheckPatches();
                return null;
            }
            catch (Exception ex)
            {
                _lakeAt = null;
                Log.LogWarning("standing aside, could not patch LakeAt: " + ex.GetType().Name + ": " + ex.Message);
                return ex.Message;
            }
        }

        /// <summary>Returns false (skip NOCustomMaps' loop) with the index's answer, or true to let LakeAt run.</summary>
        private static bool Prefix(object __instance, float x, float z, ref int __result, out Check __state)
        {
            __state = default;
            try
            {
                if (_foreign) { _aside++; return true; }
                LakeIndex idx = _last;
                if (idx == null || !ReferenceEquals(idx.Owner, __instance))
                    idx = IndexFor(__instance);
                if (idx == null || idx.Disabled) { _aside++; return true; }
                if (!idx.TryLakeAt(x, z, out int lake)) { _aside++; return true; }
                bool check;
                if (idx.Verified < _verifyFirst) { idx.Verified++; check = true; }
                else if (_auditEvery > 0 && ++idx.SinceAudit >= _auditEvery) { idx.SinceAudit = 0; check = true; }
                else check = false;
                if (check)
                {
                    __state.Index = idx;
                    __state.Ours = lake;
                    return true;
                }
                _served++;
                __result = lake;
                return false;
            }
            catch (Exception ex)
            {
                LakeIndex idx = _last;
                if (idx != null && ReferenceEquals(idx.Owner, __instance)) idx.Disabled = true;
                SayOnce("prefix", "the index failed (" + ex.GetType().Name + ": " + ex.Message + "); NOCustomMaps answers for this map from now on");
                __state = default;
                return true;
            }
        }

        /// <summary>Compares NOCustomMaps' own answer with the index's on verified and audited calls.</summary>
        private static void Postfix(float x, float z, int __result, Check __state)
        {
            LakeIndex idx = __state.Index;
            if (idx == null) return;
            _audited++;
            long done = ++idx.Audited;
            if (__state.Ours != __result)
            {
                idx.Mismatches++;
                idx.Disabled = true;
                Log.LogWarning(string.Format(CultureInfo.InvariantCulture,
                    "MISMATCH at x={0:R} z={1:R} (bits {2:X8} {3:X8}): NOCustomMaps says {4}, the index said {5}. The index is off for this map; " +
                    "NOCustomMaps answers every lookup. Please report this.", x, z, Bits(x), Bits(z), __result, __state.Ours));
                return;
            }
            if (done == _verifyFirst && idx.Mismatches == 0)
                Log.LogInfo("verified " + done + " lookups against NOCustomMaps' own LakeAt, 0 mismatches: the index answers from now on " +
                            "(" + idx.LakeCount + " sheets)");
        }

        private static int Bits(float v) => BitConverter.ToInt32(BitConverter.GetBytes(v), 0);

        private static LakeIndex IndexFor(object instance)
        {
            if (instance == null || _shape == null) return null;
            LakeIndex idx;
            lock (_gate)
            {
                if (!_indexes.TryGetValue(instance, out idx))
                {
                    RecheckPatches();
                    idx = LakeIndex.Build(instance, _shape);
                    _indexes.Add(instance, idx);
                    if (idx.Problem != null)
                        SayOnce(idx.Problem, "standing aside for this map: " + idx.Problem + ". NOCustomMaps answers its own lake lookups.");
                    else
                        Log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                            "lake index built: {0} sheets, {1} triangles, grid {2} x {3} cells of {4:0} m, {5} entries ({6} cells with water, at most {7} sheets in a cell), " +
                            "{8:0.00} MB, {9:0.0} ms", idx.LakeCount, idx.TriangleCount, idx.CellsX, idx.CellsZ, idx.CellSize, idx.Entries, idx.CellsWithLakes,
                            idx.MaxPerCell, idx.RetainedBytes / 1048576.0, idx.BuildMs));
                }
            }
            _last = idx;
            return idx;
        }

        /// <summary>
        /// Looks at every Harmony patch on LakeAt and Contains from other owners and decides whether any of them can change
        /// an answer. Counted (the plugin stands aside while one is present): a transpiler or IL manipulator; a prefix
        /// that returns bool (it can skip the original) or that takes any parameter by ref other than its own __state
        /// (ref __result, ref arguments, ref __runOriginal) or takes __args; a postfix or finalizer that takes __result by
        /// ref; a postfix that returns a value (a pass-through postfix replaces the result); a patch whose method cannot be
        /// read. Ignored (observers): void prefixes, postfixes and finalizers that only read, such as NOTelemetry's timing
        /// pair (a void prefix with out __state and a finalizer). Run at install, before each new index, and every 30 s,
        /// because other mods may patch later. The picture is logged once, and again whenever it changes.
        /// </summary>
        internal static void RecheckPatches()
        {
            if (_shape == null) return;
            var counted = new SortedSet<string>(StringComparer.Ordinal);
            var ignored = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (MethodBase m in new MethodBase[] { _shape.LakeAt, _shape.Contains })
                {
                    Patches info = Harmony.GetPatchInfo(m);
                    if (info == null) continue;
                    string where = m.Name;
                    foreach (Patch p in info.Prefixes) Classify(p, where, "prefix", counted, ignored);
                    foreach (Patch p in info.Postfixes) Classify(p, where, "postfix", counted, ignored);
                    foreach (Patch p in info.Finalizers) Classify(p, where, "finalizer", counted, ignored);
                    foreach (Patch p in info.Transpilers) Classify(p, where, "transpiler", counted, ignored);
                    foreach (Patch p in info.ILManipulators) Classify(p, where, "ilmanipulator", counted, ignored);
                }
            }
            catch (Exception ex)
            {
                counted.Add("(patch info unreadable: " + ex.GetType().Name + ")");
            }
            bool was = _foreign;
            _foreign = counted.Count > 0;
            string picture = "counted: " + (counted.Count == 0 ? "none" : string.Join("; ", counted)) +
                             " | ignored: " + (ignored.Count == 0 ? "none" : string.Join("; ", ignored));
            lock (_said)
            {
                if (picture == _patchPicture) return;
                _patchPicture = picture;
            }
            string again = was && counted.Count == 0 ? "; the index answers again" : "";
            if (counted.Count > 0)
                Log.LogWarning("standing aside while another mod patches LakeAt or Contains in a way that can change the answer (" + picture +
                               "). NOCustomMaps answers its own lake lookups.");
            else if (ignored.Count > 0)
                Log.LogInfo("other patches on LakeAt/Contains only observe, so the index stays on (" + picture + ")" + again);
            else if (again.Length > 0)
                Log.LogInfo("no other patches on LakeAt/Contains" + again);
        }

        private static void Classify(Patch p, string where, string kind, SortedSet<string> counted, SortedSet<string> ignored)
        {
            if (p.owner == Id) return;
            string who = (string.IsNullOrEmpty(p.owner) ? "(no owner)" : p.owner) + " " + kind + " on " + where;
            string why = CanChange(p.PatchMethod, kind);
            if (why != null) counted.Add(who + " (" + why + ")");
            else ignored.Add(who);
        }

        /// <summary>Null when the patch method can only observe; otherwise what lets it change the answer.</summary>
        private static string CanChange(MethodInfo pm, string kind)
        {
            if (kind == "transpiler" || kind == "ilmanipulator") return "rewrites the code";
            if (pm == null) return "patch method unknown";
            if (kind == "prefix" && pm.ReturnType == typeof(bool)) return "returns bool";
            if (kind == "postfix" && pm.ReturnType != typeof(void)) return "pass-through result";
            foreach (ParameterInfo a in pm.GetParameters())
            {
                bool byRef = a.ParameterType.IsByRef;
                if (a.Name == "__result" && byRef) return "ref __result";
                if (kind != "prefix") continue;
                if (a.Name == "__args") return "takes __args";
                if (byRef && a.Name != "__state") return "ref " + a.Name;
            }
            return null;
        }

        private static void SayOnce(string key, string text)
        {
            lock (_said)
                if (!_said.Add(key)) return;
            Log.LogWarning(text);
        }

        private void Update()
        {
            if (_lakeAt == null) return;
            float now = Time.realtimeSinceStartup;
            if (now >= _nextPatchCheck)
            {
                _nextPatchCheck = now + PatchCheckSeconds;
                RecheckPatches();
            }
            // One line every 5 minutes while the index is answering, so a log shows it is active.
            if (now < _nextReport) return;
            _nextReport = now + 300f;
            if (_served == _reportedServed) return;
            _reportedServed = _served;
            Log.LogInfo(string.Format(CultureInfo.InvariantCulture, "{0} lake lookups answered by the index, {1} checked against NOCustomMaps, {2} left to NOCustomMaps",
                _served, _audited, _aside));
        }
    }
}
