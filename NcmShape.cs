// NO Lake Index - a spatial index for NOCustomMaps' lake lookup that returns exactly the same answers.
// Copyright (C) 2026 netmaster296
// SPDX-License-Identifier: GPL-3.0-or-later
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any
// later version. It is distributed WITHOUT ANY WARRANTY. See the LICENSE file.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;

namespace NOLakeIndex
{
    /// <summary>
    /// The members of NOCustomMaps' internal class CustomMaps.LakeSurfaces this plugin relies on, found by reflection,
    /// plus a check that the code of LakeAt and Contains is the code the equivalence argument was made for.
    /// No Unity, BepInEx or Harmony types are used here, so the offline harness loads this class as it is.
    /// </summary>
    public sealed class NcmShape
    {
        public const string SurfacesTypeName = "CustomMaps.LakeSurfaces";

        /// <summary>Module version id of NOCustomMaps.dll 1.4.2 (sha256 C13F992C...47404), whose code was reviewed.</summary>
        public static readonly Guid[] KnownModules = { new Guid("d5f38e03-8f41-49d1-81e3-05f5a7e1c326") };

        /// <summary>SHA-256 of the token-free IL text (see <see cref="IlText"/>) of the reviewed methods, in the order of
        /// <see cref="CheckedMethods"/>. A later NOCustomMaps whose LakeAt, Contains and box getters are unchanged passes too.</summary>
        public static readonly string[] KnownIl =
        {
            "d107b2b899a0ab16e29ed0a6924ee35623fee32975da49458200c6235759863f",   // LakeAt(float, float)
            "8273316d47995183f31c38868f706b61a3ca52aa24d72cf0a8c7f4ed85be1920",   // Contains(Lake, float, float)
            "29d12f43a9155cced3bc13d573325c77e46ef47f301e17685d9b0ae9b3cd881e",   // get_MinX
            "556c5f883ec45af37c4aaaf55f31b981df4465b28b0795dde8174e1234cd4bfc",   // get_MinZ
            "f6a8d1d9cc161ade2224e8a7d55dbbc6f1041e88040f27cca48bdd15ddf3573f",   // get_MaxX
            "557f4774ebcd407db80d30dd686f6ff0cbe900a0087a77d9f8da703cced2e5ed"    // get_MaxZ
        };

        public Type Surfaces, Lake;
        public MethodInfo LakeAt, Contains;
        public FieldInfo Lakes, SurfaceY, LakeMinX, LakeMinZ, LakeMaxX, LakeMaxZ, Bounds;
        public PropertyInfo MinX, MinZ, MaxX, MaxZ;

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        /// <summary>Finds every member by name and exact type; returns null and a reason when anything is missing or different.</summary>
        public static NcmShape Find(Type surfaces, out string problem)
        {
            problem = null;
            if (surfaces == null) { problem = SurfacesTypeName + " not found"; return null; }
            var s = new NcmShape { Surfaces = surfaces };
            s.Lake = surfaces.GetNestedType("Lake", BindingFlags.Public | BindingFlags.NonPublic);
            if (s.Lake == null) { problem = "LakeSurfaces.Lake not found"; return null; }
            s.Lakes = surfaces.GetField("_lakes", Any);
            if (s.Lakes == null || s.Lakes.IsStatic || s.Lakes.FieldType != s.Lake.MakeArrayType() || !s.Lakes.IsInitOnly)
            { problem = "LakeSurfaces._lakes is missing or no longer a readonly Lake[]"; return null; }
            s.SurfaceY = FloatField(s.Lake, "SurfaceY", ref problem);
            s.LakeMinX = FloatField(s.Lake, "MinX", ref problem);
            s.LakeMinZ = FloatField(s.Lake, "MinZ", ref problem);
            s.LakeMaxX = FloatField(s.Lake, "MaxX", ref problem);
            s.LakeMaxZ = FloatField(s.Lake, "MaxZ", ref problem);
            s.Bounds = s.Lake.GetField("Bounds", Any);
            if (s.Bounds == null || s.Bounds.IsStatic || s.Bounds.FieldType != typeof(float[])) problem = problem ?? "Lake.Bounds is missing or not float[]";
            s.MinX = FloatProperty(surfaces, "MinX", ref problem);
            s.MinZ = FloatProperty(surfaces, "MinZ", ref problem);
            s.MaxX = FloatProperty(surfaces, "MaxX", ref problem);
            s.MaxZ = FloatProperty(surfaces, "MaxZ", ref problem);
            s.LakeAt = surfaces.GetMethod("LakeAt", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(float), typeof(float) }, null);
            if (s.LakeAt == null || s.LakeAt.ReturnType != typeof(int)) problem = problem ?? "LakeSurfaces.LakeAt(float, float) : int not found";
            else
            {
                ParameterInfo[] p = s.LakeAt.GetParameters();
                if (p[0].Name != "x" || p[1].Name != "z") problem = problem ?? "LakeAt's parameters are no longer named x, z";
            }
            s.Contains = surfaces.GetMethod("Contains", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { s.Lake, typeof(float), typeof(float) }, null);
            if (s.Contains == null || s.Contains.ReturnType != typeof(bool)) problem = problem ?? "LakeSurfaces.Contains(Lake, float, float) : bool not found";
            return problem == null ? s : null;
        }

        private static FieldInfo FloatField(Type t, string name, ref string problem)
        {
            FieldInfo f = t.GetField(name, Any);
            if (f == null || f.IsStatic || f.FieldType != typeof(float)) { problem = problem ?? t.Name + "." + name + " is missing or not a float"; return null; }
            return f;
        }

        private static PropertyInfo FloatProperty(Type t, string name, ref string problem)
        {
            PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (p == null || p.PropertyType != typeof(float) || p.GetGetMethod(true) == null) { problem = problem ?? t.Name + "." + name + " is missing or not a float"; return null; }
            return p;
        }

        /// <summary>The methods whose code the equivalence rests on: LakeAt (its loop and box test), Contains (its box
        /// early-out and the triangle-bounds test before any "true"), and the four getters of the global box.</summary>
        public MethodBase[] CheckedMethods()
        {
            return new MethodBase[] { LakeAt, Contains, MinX.GetGetMethod(true), MinZ.GetGetMethod(true), MaxX.GetGetMethod(true), MaxZ.GetGetMethod(true) };
        }

        /// <summary>Null when the loaded code is the reviewed code (same module, or the same token-free IL for every
        /// checked method); otherwise the reason. <paramref name="how"/> says which test passed.</summary>
        public string CheckCode(out string how)
        {
            how = null;
            Guid mvid = Surfaces.Module.ModuleVersionId;
            if (Array.IndexOf(KnownModules, mvid) >= 0) { how = "module " + mvid.ToString("D") + " is the reviewed 1.4.2 build"; return null; }
            MethodBase[] ms = CheckedMethods();
            for (int i = 0; i < ms.Length; i++)
            {
                string hash;
                try { hash = Sha256(IlText(ms[i])); }
                catch (Exception ex) { return "could not read the IL of " + ms[i].Name + " (" + ex.GetType().Name + ": " + ex.Message + ")"; }
                if (i >= KnownIl.Length || !string.Equals(hash, KnownIl[i], StringComparison.OrdinalIgnoreCase))
                    return "the code of LakeSurfaces." + ms[i].Name + " differs from the reviewed NOCustomMaps 1.4.2 code (module " + mvid.ToString("D") + ")";
            }
            how = "same IL as the reviewed 1.4.2 code";
            return null;
        }

        public static string Sha256(string text)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                var sb = new StringBuilder(64);
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static OpCode[] _one, _two;

        /// <summary>
        /// The method's IL as text with every metadata token replaced by the name and signature of what it refers to,
        /// so the text depends on the code, not on how a build numbered its tokens. Also lists the signature, the local
        /// types and the exception clauses.
        /// </summary>
        public static string IlText(MethodBase m)
        {
            if (_one == null)
            {
                var one = new OpCode[256];
                var two = new OpCode[256];
                foreach (FieldInfo f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
                {
                    if (!(f.GetValue(null) is OpCode op)) continue;
                    ushort v = unchecked((ushort)op.Value);
                    if (op.Size == 1) one[v & 0xFF] = op;
                    else two[v & 0xFF] = op;
                }
                _one = one;
                _two = two;
            }
            MethodBody body = m.GetMethodBody();
            if (body == null) throw new InvalidOperationException("no method body");
            byte[] il = body.GetILAsByteArray();
            Module mod = m.Module;
            var sb = new StringBuilder();
            sb.Append(m.IsStatic ? "static " : "instance ").Append(Describe(m)).Append('\n');
            foreach (LocalVariableInfo l in body.LocalVariables) sb.Append("local ").Append(l.LocalIndex).Append(' ').Append(TypeName(l.LocalType)).Append('\n');
            foreach (ExceptionHandlingClause c in body.ExceptionHandlingClauses)
                sb.Append("clause ").Append(c.Flags).Append(' ').Append(c.TryOffset).Append(' ').Append(c.TryLength).Append(' ')
                  .Append(c.HandlerOffset).Append(' ').Append(c.HandlerLength).Append(' ')
                  .Append(c.Flags == ExceptionHandlingClauseOptions.Clause ? TypeName(c.CatchType) : "-").Append('\n');
            int pos = 0;
            while (pos < il.Length)
            {
                sb.Append(pos).Append(": ");
                OpCode op;
                byte b = il[pos++];
                if (b == 0xFE) op = _two[il[pos++]];
                else op = _one[b];
                if (op.Name == null) throw new InvalidOperationException("unknown opcode at IL " + (pos - 1));
                sb.Append(op.Name);
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                        sb.Append(' ').Append((sbyte)il[pos]);
                        pos += 1;
                        break;
                    case OperandType.ShortInlineVar:
                        sb.Append(' ').Append(il[pos]);
                        pos += 1;
                        break;
                    case OperandType.InlineVar:
                        sb.Append(' ').Append(BitConverter.ToUInt16(il, pos));
                        pos += 2;
                        break;
                    case OperandType.InlineI:
                    case OperandType.InlineBrTarget:
                    case OperandType.ShortInlineR:
                        sb.Append(' ').Append(BitConverter.ToInt32(il, pos));
                        pos += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        sb.Append(' ').Append(BitConverter.ToInt64(il, pos));
                        pos += 8;
                        break;
                    case OperandType.InlineSwitch:
                    {
                        int n = BitConverter.ToInt32(il, pos);
                        pos += 4;
                        sb.Append(' ').Append(n);
                        for (int k = 0; k < n; k++, pos += 4) sb.Append(' ').Append(BitConverter.ToInt32(il, pos));
                        break;
                    }
                    case OperandType.InlineString:
                        sb.Append(" \"").Append(mod.ResolveString(BitConverter.ToInt32(il, pos))).Append('"');
                        pos += 4;
                        break;
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineType:
                    case OperandType.InlineTok:
                        sb.Append(' ').Append(Describe(mod.ResolveMember(BitConverter.ToInt32(il, pos))));
                        pos += 4;
                        break;
                    default:
                        throw new InvalidOperationException("operand type " + op.OperandType + " at IL " + pos);
                }
                sb.Append('\n');
            }
            return sb.ToString();
        }

        private static string Describe(MemberInfo m)
        {
            switch (m)
            {
                case FieldInfo f:
                    return TypeName(f.DeclaringType) + "::" + f.Name + ":" + TypeName(f.FieldType);
                case MethodBase mb:
                {
                    var sb = new StringBuilder();
                    sb.Append(TypeName(mb.DeclaringType)).Append("::").Append(mb.Name).Append('(');
                    ParameterInfo[] ps = mb.GetParameters();
                    for (int i = 0; i < ps.Length; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append(TypeName(ps[i].ParameterType));
                    }
                    sb.Append(')');
                    if (mb is MethodInfo mi) sb.Append(':').Append(TypeName(mi.ReturnType));
                    return sb.ToString();
                }
                case Type t:
                    return TypeName(t);
                default:
                    return m == null ? "null" : m.GetType().Name + " " + m.Name;
            }
        }

        private static string TypeName(Type t)
        {
            if (t == null) return "null";
            if (t.IsArray) return TypeName(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
            if (t.IsByRef) return TypeName(t.GetElementType()) + "&";
            if (t.IsPointer) return TypeName(t.GetElementType()) + "*";
            if (t.IsGenericParameter) return "!" + t.Name;
            string name = t.IsNested ? TypeName(t.DeclaringType) + "+" + t.Name : (string.IsNullOrEmpty(t.Namespace) ? t.Name : t.Namespace + "." + t.Name);
            if (!t.IsGenericType || t.IsGenericTypeDefinition) return name;
            Type[] args = t.GetGenericArguments();
            var parts = new List<string>(args.Length);
            foreach (Type a in args) parts.Add(TypeName(a));
            return name + "<" + string.Join(",", parts.ToArray()) + ">";
        }
    }
}
