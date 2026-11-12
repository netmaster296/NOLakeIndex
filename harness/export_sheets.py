"""Turn the lake sheets extracted by extract_water.py into sheets.bin for the harness (optionally checking them
against a pipeline's lakes.json).

The bundle sheets are what NOCustomMaps 1.4.2 reads in game: LakeWater.ReadSheets takes every MeshFilter under the map
root's "Water" child, transforms its vertices by root.worldToLocal * child.localToWorld and keeps X, Z and the triangle
list. This script refuses to export unless every transform in that chain is identity, so the harness can apply the
transform exactly (x * 1 + 0).

--lakes-json (optional, Cascadia's tools/build_terrain.py output): rebuilds each sheet's mesh the way
CascadiaBuilder.SheetMesh does (per rectangle (x0, z0, x1, z1) the vertices (x0,y,z0) (x0,y,z1) (x1,y,z1) (x1,y,z0) as
float32, triangles (b, b+1, b+2) (b, b+2, b+3)) and reports any sheet whose name, vertex bits or triangles differ.

sheets.bin: int32 count; per sheet: int32 name byte length, UTF-8 name, int32 nv, float32 x[nv], y[nv], z[nv],
int32 nt, int32 tris[nt] (little endian), in the bundle's hierarchy order (= GetComponentsInChildren order).

Usage: python -I export_sheets.py <water_sheets.npz> <sheets.bin> [--lakes-json <lakes.json>]

Copyright (C) 2026 netmaster296. SPDX-License-Identifier: GPL-3.0-or-later
"""
import argparse
import json
import struct

import numpy as np

ap = argparse.ArgumentParser()
ap.add_argument("npz")
ap.add_argument("out")
ap.add_argument("--lakes-json")
a = ap.parse_args()

d = np.load(a.npz, allow_pickle=False)
names = [str(n) for n in d["names"]]
trs = d["trs"]
off_v, off_t = d["off_v"], d["off_t"]
verts, tris = d["verts"], d["tris"]
ident = np.array([0, 0, 0, 0, 0, 0, 1, 1, 1, 1], np.float64)
parents = json.loads(str(d["parents"]))
bad = [names[i] for i in range(len(names)) if not np.array_equal(trs[i, :10], ident)]
bad += ["Water"] if not np.array_equal(d["water_trs"], ident) else []
bad += [p[0] for p in parents if not np.array_equal(np.array(p[1], np.float64), ident)]
print("sheets", len(names), "water transform", d["water_trs"].tolist(), "parents", parents)
if bad:
    raise SystemExit("non-identity transforms (the harness would not reproduce NOCustomMaps' X/Z exactly): " + ", ".join(bad[:10]))
print("triangles", int(off_t[-1] // 3), "max in a sheet", int((off_t[1:] - off_t[:-1]).max() // 3))

if a.lakes_json:
    sheets = json.load(open(a.lakes_json, encoding="utf-8"))
    mismatch, first = 0, []
    for i, s in enumerate(sheets):
        r = np.asarray(s["rects"], np.float64).reshape(-1, 4)
        x0, z0, x1, z1 = (r[:, k].astype(np.float32) for k in range(4))
        y = np.float32(s["y"])
        vx = np.stack([x0, x0, x1, x1], 1).ravel()
        vz = np.stack([z0, z1, z1, z0], 1).ravel()
        t = ((np.arange(len(r)) * 4)[:, None] + np.array([0, 1, 2, 0, 2, 3])[None, :]).ravel()
        name = s["name"] if s["name"].startswith("Lake_") else "Lake_" + s["name"]
        if i >= len(names):
            mismatch += 1
            continue
        v = verts[off_v[i]:off_v[i + 1]]
        tt = tris[off_t[i]:off_t[i + 1]]
        ok = (names[i] == name and len(v) == len(vx) and np.array_equal(v[:, 0].view(np.uint32), vx.view(np.uint32))
              and np.array_equal(v[:, 2].view(np.uint32), vz.view(np.uint32)) and np.all(v[:, 1] == y) and np.array_equal(tt, t))
        if not ok:
            mismatch += 1
            if len(first) < 5:
                first.append((i, names[i], name))
    print("lakes.json sheets", len(sheets), "differing from the bundle:", mismatch + abs(len(sheets) - len(names)), first)

with open(a.out, "wb") as f:
    f.write(struct.pack("<i", len(names)))
    for i, n in enumerate(names):
        nb = n.encode("utf-8")
        v = verts[off_v[i]:off_v[i + 1]].astype("<f4")
        tt = tris[off_t[i]:off_t[i + 1]].astype("<i4")
        f.write(struct.pack("<i", len(nb)))
        f.write(nb)
        f.write(struct.pack("<i", len(v)))
        for k in range(3):
            f.write(np.ascontiguousarray(v[:, k]).tobytes())
        f.write(struct.pack("<i", len(tt)))
        f.write(tt.tobytes())
print("wrote", a.out)
