"""Run the NO Lake Index Harmony integration test (harness/glue) on the game's own Mono runtime.

The game is not started: this loads Nuclear Option's embedded Mono (MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll)
into this Python process, points it at the game's Managed folder (mscorlib, netstandard, UnityEngine), BepInEx/core
(BepInEx, HarmonyX, MonoMod) and the built plugin, and calls NOLakeIndexHarness.MonoGlue.Run() in
harness/glue/bin/NOLakeIndexGlue.dll. Nothing is written to the game folder.

Usage:
  python -I run_mono_glue.py --game "<Nuclear Option folder>" --sheets <sheets.bin> [--ncm <NOCustomMaps.dll>] [--out <dir>]
--ncm defaults to <game>/BepInEx/plugins/NOCustomMaps/NOCustomMaps.dll; --out defaults to harness/results.
Exit code: 0 when every check passed.

Copyright (C) 2026 netmaster296. SPDX-License-Identifier: GPL-3.0-or-later
"""
import argparse
import ctypes
import os
import sys

here = os.path.dirname(os.path.abspath(__file__))
ap = argparse.ArgumentParser()
ap.add_argument("--game", required=True)
ap.add_argument("--sheets", required=True)
ap.add_argument("--ncm")
ap.add_argument("--out", default=os.path.join(here, "results"))
a = ap.parse_args()

game = os.path.abspath(a.game)
ncm = os.path.abspath(a.ncm or os.path.join(game, "BepInEx", "plugins", "NOCustomMaps", "NOCustomMaps.dll"))
managed = os.path.join(game, "NuclearOption_Data", "Managed")
core = os.path.join(game, "BepInEx", "core")
plugin_bin = os.path.join(here, "..", "bin")
glue_bin = os.path.join(here, "glue", "bin")
glue_dll = os.path.join(glue_bin, "NOLakeIndexGlue.dll")
for p in (ncm, managed, core, os.path.join(plugin_bin, "NOLakeIndex.dll"), glue_dll, a.sheets):
    if not os.path.exists(p):
        sys.exit("missing: " + p)

k32 = ctypes.WinDLL("kernel32", use_last_error=True)
for name, value in (("NOLAKEINDEX_NCM", ncm), ("NOLAKEINDEX_SHEETS", os.path.abspath(a.sheets)), ("NOLAKEINDEX_OUT", os.path.abspath(a.out))):
    os.environ[name] = value
    k32.SetEnvironmentVariableW(name, value)

mono = ctypes.CDLL(os.path.join(game, "MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll"))
vp = ctypes.c_void_p
mono.mono_set_dirs.argtypes = [ctypes.c_char_p, ctypes.c_char_p]
mono.mono_set_assemblies_path.argtypes = [ctypes.c_char_p]
mono.mono_config_parse.argtypes = [ctypes.c_char_p]
mono.mono_jit_init_version.restype = vp
mono.mono_jit_init_version.argtypes = [ctypes.c_char_p, ctypes.c_char_p]
mono.mono_domain_assembly_open.restype = vp
mono.mono_domain_assembly_open.argtypes = [vp, ctypes.c_char_p]
mono.mono_assembly_get_image.restype = vp
mono.mono_assembly_get_image.argtypes = [vp]
mono.mono_class_from_name.restype = vp
mono.mono_class_from_name.argtypes = [vp, ctypes.c_char_p, ctypes.c_char_p]
mono.mono_class_get_method_from_name.restype = vp
mono.mono_class_get_method_from_name.argtypes = [vp, ctypes.c_char_p, ctypes.c_int]
mono.mono_runtime_invoke.restype = vp
mono.mono_runtime_invoke.argtypes = [vp, vp, vp, ctypes.POINTER(vp)]
mono.mono_object_unbox.restype = vp
mono.mono_object_unbox.argtypes = [vp]
mono.mono_object_to_string.restype = vp
mono.mono_object_to_string.argtypes = [vp, ctypes.POINTER(vp)]
mono.mono_string_to_utf8.restype = ctypes.c_char_p
mono.mono_string_to_utf8.argtypes = [vp]

enc = lambda s: s.encode("utf-8")
mono.mono_set_dirs(enc(managed), enc(os.path.join(game, "MonoBleedingEdge", "etc")))
mono.mono_set_assemblies_path(enc(";".join(os.path.abspath(p) for p in (managed, core, plugin_bin, glue_bin))))
mono.mono_config_parse(None)
domain = mono.mono_jit_init_version(b"NOLakeIndexGlue", b"v4.0.30319")
if not domain:
    sys.exit("mono_jit_init_version failed")
asm = mono.mono_domain_assembly_open(domain, enc(glue_dll))
if not asm:
    sys.exit("could not open " + glue_dll)
klass = mono.mono_class_from_name(mono.mono_assembly_get_image(asm), b"NOLakeIndexHarness", b"MonoGlue")
method = mono.mono_class_get_method_from_name(klass, b"Run", 0) if klass else None
if not method:
    sys.exit("NOLakeIndexHarness.MonoGlue.Run not found")
exc = vp(0)
res = mono.mono_runtime_invoke(method, None, None, ctypes.byref(exc))
if exc.value:
    inner = vp(0)
    s = mono.mono_object_to_string(exc, ctypes.byref(inner))
    print("unhandled managed exception:", mono.mono_string_to_utf8(s).decode("utf-8", "replace") if s else "?")
    os._exit(3)
code = ctypes.cast(mono.mono_object_unbox(res), ctypes.POINTER(ctypes.c_int)).contents.value
sys.stdout.flush()
os._exit(code)   # skip mono_jit_cleanup: the embedded runtime is torn down with the process
