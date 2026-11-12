"""Extract the lake sheets NOCustomMaps reads from a .nomap (UnityFS) bundle.

NOCustomMaps 1.4.2 LakeWater.ReadSheets: under the map root's child "Water", every MeshFilter (GetComponentsInChildren,
include inactive, i.e. depth-first pre-order in sibling order) gives one Source with X/Z from the mesh vertices after
the transform (root.worldToLocal * child.localToWorld) and Triangles = mesh.triangles. This script reads the same
hierarchy from the bundle with UnityPy and writes, per sheet, the name, the transform chain, the raw vertices and the
triangle list, so the harness can rebuild the exact Source arrays.

Requires UnityPy (tested with 1.25.4) and numpy. The bundle is only read.

Usage: python -I extract_water.py <bundle (.nomap)> <out.npz>

Copyright (C) 2026 netmaster296. SPDX-License-Identifier: GPL-3.0-or-later
"""
import json
import sys
import time

import numpy as np
import UnityPy
from UnityPy.helpers.MeshHelper import MeshHandler

bundle, out = sys.argv[1], sys.argv[2]
t0 = time.time()
env = UnityPy.load(bundle)
print(f"loaded in {time.time() - t0:.1f}s", flush=True)

gos = {}
transforms = {}
for obj in env.objects:
    tn = obj.type.name
    if tn == "GameObject":
        gos[(obj.assets_file.name, obj.path_id)] = obj
    elif tn == "Transform":
        transforms[(obj.assets_file.name, obj.path_id)] = obj
print(f"{len(gos)} GameObjects, {len(transforms)} Transforms, {time.time() - t0:.1f}s", flush=True)


def deref(pptr):
    for name in ("deref", "get_obj"):
        f = getattr(pptr, name, None)
        if f is not None:
            try:
                o = f()
                if o is not None:
                    return o
            except Exception:
                pass
    return None


def read(o):
    if o is None:
        return None
    if hasattr(o, "parse_as_object"):
        return o.parse_as_object()
    return o.read()


# GameObjects named Water and their parents
water_gos = []
for key, obj in gos.items():
    d = obj.read()
    if d.m_Name == "Water":
        water_gos.append((key, obj, d))
print("Water GameObjects:", len(water_gos), flush=True)


def go_transform(god):
    for comp in god.m_Component:
        c = getattr(comp, "component", comp)
        r = deref(c)
        if r is not None and r.type.name in ("Transform", "RectTransform"):
            return r
    return None


def components(god):
    out = []
    for comp in god.m_Component:
        c = getattr(comp, "component", comp)
        r = deref(c)
        if r is not None:
            out.append(r)
    return out


def trs(td):
    p, q, s = td.m_LocalPosition, td.m_LocalRotation, td.m_LocalScale
    return [p.x, p.y, p.z, q.x, q.y, q.z, q.w, s.x, s.y, s.z]


chosen = None
for key, obj, d in water_gos:
    tr = go_transform(d)
    td = read(tr)
    father = deref(td.m_Father)
    chain = []
    f = father
    while f is not None:
        fd = read(f)
        fgo = read(deref(fd.m_GameObject))
        chain.append((fgo.m_Name, trs(fd)))
        f = deref(fd.m_Father)
    print("Water", key, "children", len(td.m_Children), "trs", trs(td), "parents", chain, flush=True)
    if chosen is None or len(td.m_Children) > len(read(go_transform(chosen[2])).m_Children):
        chosen = (key, obj, d, tr, td, chain)

key, obj, d, tr, td, chain = chosen
names, trss, verts, tris, nverts, ntris = [], [], [], [], [], []


def visit(tr_reader, depth):
    t = read(tr_reader)
    g = read(deref(t.m_GameObject))
    mf = None
    for c in components(g):
        if c.type.name == "MeshFilter":
            mf = read(c)
    if mf is not None:
        mesh_r = deref(mf.m_Mesh)
        if mesh_r is None:
            print("  no mesh:", g.m_Name)
        else:
            mesh = read(mesh_r)
            h = MeshHandler(mesh)
            h.process()
            v = np.asarray(h.m_Vertices, np.float32).reshape(-1, 3)
            tri_lists = h.get_triangles()
            flat = []
            for sub in tri_lists:
                for t3 in sub:
                    flat.extend(t3)
            names.append(g.m_Name)
            trss.append(trs(t) + [depth])
            verts.append(v)
            tris.append(np.asarray(flat, np.int64))
    for ch in t.m_Children:
        visit(deref(ch), depth + 1)


visit(tr, 0)
print(f"sheets with meshes: {len(names)}, {time.time() - t0:.1f}s", flush=True)
off_v = np.cumsum([0] + [len(v) for v in verts])
off_t = np.cumsum([0] + [len(t) for t in tris])
np.savez_compressed(out, names=np.array(names), trs=np.array(trss, np.float64), off_v=off_v, off_t=off_t,
                    verts=np.concatenate(verts) if verts else np.zeros((0, 3), np.float32),
                    tris=np.concatenate(tris) if tris else np.zeros(0, np.int64),
                    water_trs=np.array(trs(td), np.float64), parents=json.dumps(chain))
print("wrote", out)
