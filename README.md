# NO Lake Index

A small BepInEx 5 plugin for Nuclear Option (built against 0.34.6) that makes NOCustomMaps' lake lookup fast
without changing any answer.

Version 1.0.0. GUID `com.jack.nolakeindex`. Licensed under `PR-SCL v1.0` (Project Redemption Strong-Copyleft License, Anti-Capture Edition), copyright netmaster296 (see `LICENSE`).

## What it fixes, and why

NOCustomMaps (1.4.2) turns the raised lakes and rivers of a custom map into water. Every question "is this point in a
lake, and which one" goes through `CustomMaps.LakeSurfaces.LakeAt(x, z)`. That covers every aero part of every aircraft
below the highest lake each physics step, missiles, bullets, radar altitude, effects and more. `LakeAt` tests **every**
lake sheet of the map on every call, wherever the point is.

Measured on the Cascadia Falling map (400 x 400 km, 615 lake sheets, 84,002 triangles) in a 34-minute session:
`LakeAt` cost **5.1 ms per frame**, about 2,519 calls per frame at 2.0 us each.

This plugin answers `LakeAt` from a grid index over the same lake data. Each grid cell (about 780 m on a 400 km map)
lists the few sheets that have a triangle reaching it. Only those are asked, and they are asked through NOCustomMaps'
own `Contains` method.

Measured on the game's own Mono runtime with HarmonyX (the game not running), on the Cascadia data:

| Point looked up | Unpatched `LakeAt` | Patched (index answering) |
|---|---|---|
| random point on the map | 2,634 ns | 33 ns (80x) |
| inside some sheet's bounding box | 3,105 ns | 74 ns (42x) |
| on water | 3,069 ns | 150 ns (20x) |

Patched times include Harmony's prefix and postfix. At Cascadia's 2,519 calls per frame, that is 0.08 to 0.38 ms per
frame instead of 6.6 to 7.8 ms on that machine; the game measured 5.1 ms. The index takes about 1.1 MB per map (3.2 MB
briefly while building) and builds in a few milliseconds the first time a map's lakes are looked up.

## Same answers

The index returns exactly what `LakeAt` returns, for every input:

- Off the map (outside `LakeAt`'s own box test): `-1`, from the same float comparisons on the same four values.
- Several sheets at one point: `LakeAt` keeps the highest `SurfaceY`, and on a tie the lowest index. Each cell's list is
  sorted by exactly that rule, and the first sheet whose `Contains` says yes is returned.
- Edges and corners (`<` vs `<=`), triangle boundaries, diagonals: decided by NOCustomMaps' own `Contains`, the very
  method `LakeAt` calls. A sheet is skipped only when the point lies outside every one of its triangles' bounding boxes.
  `Contains` can never say yes there, and cells are found with float comparisons only, so no rounding can drop a sheet.
- NaN coordinates that pass the box test: not answered by the index. NOCustomMaps' own `LakeAt` runs. Infinite
  coordinates fail the box test and get `-1`, as in `LakeAt`.

This was checked offline against NOCustomMaps' real compiled `LakeAt`, with **0 mismatches** (see "Offline proof"):

- 49.7 million points on the Cascadia data;
- 155.8 million points on 400 random stress maps;
- 4.2 million calls through the real Harmony patch on the game's Mono runtime, alone, with observer patches, and
  with each kind of answer-changing patch.

In the game, the first 10,000 lookups on every new index are also answered by NOCustomMaps itself and compared, and so
is one lookup in 4,096 after that. Any difference switches the index off for that map and logs the point.

Because the answers are identical and purely local, nothing changes for multiplayer: it is **safe on clients and
hosts**, with or without the other side having it, and it works on **any NOCustomMaps map**.

## Install

Copy `bin/NOLakeIndex.dll` into `BepInEx/plugins/`. Remove the file to uninstall.

## Compatibility

- NOCustomMaps 1.4.2 (`NOCustomMaps.dll` sha256 `C13F992C...47404`, module id `d5f38e03-8f41-49d1-81e3-05f5a7e1c326`).
  A later NOCustomMaps is used only if the code of `LakeAt`, `Contains` and the four map-box getters is unchanged
  (compared as token-free IL). Otherwise the plugin stands aside.
- Nuclear Option 0.34.6, BepInEx 5.4.23, HarmonyX 2.9.
- No reference to the game's own code (`Assembly-CSharp`) and no job or Burst types.
- Other mods' patches on `LakeAt` and `Contains` that only observe are fine (see below). The NOTelemetry recorder's
  timing probes are one example.

## When it stands aside

In each case NOCustomMaps answers its own lookups, as without this plugin, and the reason is logged:

- NOCustomMaps is not loaded, or `CustomMaps.LakeSurfaces` and its members are missing or of other types.
- The code of `LakeAt`, `Contains` or the box getters differs from the reviewed 1.4.2 code.
- Another mod has a Harmony patch on `LakeAt` or `Contains` that can change the answer (details below). The plugin
  stands aside while that patch is present and answers again once it is gone.
- A map's lake data holds a NaN level, box or triangle bound, or its lake box is not finite.
- The index fails or disagrees with NOCustomMaps on a checked lookup. It is then off for that map.
- `Enabled = false` in the config.

### Which patches count

Patches that **can change the answer** make the plugin stand aside:

- a transpiler or IL manipulator;
- a prefix that returns `bool`, because it can skip the original;
- a prefix that takes any parameter by `ref` other than its own `__state` (`ref __result`, `ref x`, `ref __runOriginal`
  and so on), or that takes `__args`;
- a postfix or finalizer that takes `__result` by `ref`;
- a postfix that returns a value, because a pass-through postfix replaces the result;
- a patch whose method cannot be read.

Patches that **only observe** are ignored: void prefixes, postfixes and finalizers that just read. NOTelemetry's
timing pair is one: a void prefix with `out __state` at `Priority.First` plus a finalizer at `Priority.Last`.

Harmony runs every prefix, postfix and finalizer even when this plugin's prefix answers and skips the original, so
observers keep seeing every call. The patches are checked:

- at start-up;
- before each new index is built;
- every 30 seconds, because other mods may patch late.

The owners counted and ignored are logged once, and again whenever the picture changes.

A new map, or NOCustomMaps re-reading a map's water, makes a new `LakeSurfaces` object, and the plugin builds a new
index for it on its first lookup. Indexes of unloaded maps are released with them.

## Threading

In NOCustomMaps 1.4.2 every caller runs on the main thread. The game calls `AeroPart.UpdateJobFields` on the main
thread before it schedules the aero job, and Burst jobs cannot call managed code. The plugin is safe anyway: an index
is immutable once built, the per-map table is locked, and the counters are only statistics.

## Settings (`BepInEx/config/com.jack.nolakeindex.cfg`)

- `Enabled` (default true).
- `VerifyFirstLookups` (default 10000): lookups per new index answered by NOCustomMaps and compared before the index
  answers. That is about 4 frames at Cascadia's call rate.
- `AuditEveryNthLookup` (default 4096, 0 = never): after that, one lookup in this many is still compared.

## How to see it is working (BepInEx/LogOutput.log)

```
[Info   :NO Lake Index] NO Lake Index 1.0.0 patched CustomMaps.LakeSurfaces.LakeAt (NOCustomMaps 1.4.2, module d5f38e03-... is the reviewed 1.4.2 build); verify first 10000, audit 1 in 4096
[Info   :NO Lake Index] other patches on LakeAt/Contains only observe, so the index stays on (counted: none | ignored: com.jack.notelemetry finalizer on LakeAt; com.jack.notelemetry prefix on LakeAt)
[Info   :NO Lake Index] lake index built: 615 sheets, 84002 triangles, grid 513 x 513 cells of 780 m, 11819 entries (10555 cells with water, at most 6 sheets in a cell), 1.07 MB, 6.9 ms
[Info   :NO Lake Index] verified 10000 lookups against NOCustomMaps' own LakeAt, 0 mismatches: the index answers from now on (615 sheets)
[Info   :NO Lake Index] 1234567 lake lookups answered by the index, 2311 checked against NOCustomMaps, 0 left to NOCustomMaps
```

The second line appears only when other mods patch those methods. The last line repeats every 5 minutes while the
index is answering.

- A `standing aside while another mod patches ...` warning names the patch that keeps the index off.
- A `MISMATCH` warning means the index switched itself off. Please report it with the logged coordinates.

## Build

`dotnet build -c Release` (override the game folder with `-p:GameDir=...`). The output is `bin/NOLakeIndex.dll`.
The `harness/` folder is not part of the plugin build.

## Offline proof

`harness/` holds the tests behind the claims above. They need a local copy of the game with BepInEx and
NOCustomMaps. They only read the game folder and never start the game. Neither the data nor NOCustomMaps is in this
repository: you regenerate the data from a map you have.

1. **Lake data.** Extract the lake meshes NOCustomMaps reads (every mesh under the map root's `Water` object) from a
   `.nomap` bundle, then write `sheets.bin`. This needs Python with UnityPy and numpy:

   ```
   python -I harness/extract_water.py "<game>/BepInEx/plugins/NOCustomMaps/maps/<map>.nomap" harness/data/water_sheets.npz
   python -I harness/export_sheets.py harness/data/water_sheets.npz harness/data/sheets.bin
   ```

   `export_sheets.py` refuses to export if any transform in the `Water` hierarchy is not identity. For Cascadia,
   `--lakes-json <Cascadia>/build/lakes.json` also checks the bundle against the pipeline output. All 615 sheets matched
   bit for bit.
2. **Equivalence and timing on .NET 8.** Build the plugin first, then:

   ```
   cd harness
   dotnet run -c Release -- --ncm "<game>/BepInEx/plugins/NOCustomMaps/NOCustomMaps.dll" --sheets data/sheets.bin [--out results] [--quick]
   ```

   The paths can also come from `NOLAKEINDEX_NCM`, `NOLAKEINDEX_SHEETS` and `NOLAKEINDEX_OUT`. It loads the real
   `NOCustomMaps.dll`, builds `LakeSurfaces` with NOCustomMaps' own `Build`, and compares its real `LakeAt` with the
   built `bin/NOLakeIndex.dll` on:
   - every rectangle's corners and edges at +-0, +-1 ulp and +-1e-3 m;
   - the edges where sheets meet;
   - overlapping sheet boxes;
   - 6 million random points over the map and 10% beyond it;
   - the index's own cell edges;
   - NaN, infinities, signed zeros and extremes;
   - 400 random stress maps (overlapping rectangles and triangles at tied levels, shared edges, degenerate and huge
     triangles), each at four cell sizes;
   - data the index must refuse.

   It writes `results/summary.txt`, `results/timings.csv` and the token-free IL of the checked NOCustomMaps methods
   (`results/il/`).
3. **Harmony integration on the game's Mono runtime.** The BepInEx HarmonyX build does not run on .NET Core, so this
   step loads the game's own Mono (`MonoBleedingEdge/EmbedRuntime`) into a Python process:

   ```
   dotnet build -c Release harness/glue
   python -I harness/run_mono_glue.py --game "<game>" --sheets harness/data/sheets.bin [--out harness/results]
   ```

   It installs the plugin through its real `Plugin.Install` and replays about 1.1 million points through the patched
   `LakeAt`. Each answer is compared with NOCustomMaps' unpatched answer recorded first on the same runtime. It runs:
   - with the plugin alone;
   - with NOTelemetry-shaped observers, also on the plugin's own `Prefix`/`Postfix`, plus a late void prefix and a
     reading postfix. All must keep seeing every call while the index answers;
   - with each kind of answer-changing patch in turn. Each must make the plugin stand aside, and it must come back
     after unpatch;
   - a timing run of the unpatched and patched method.

   It writes `results/glue-mono.txt`.

Results on the Cascadia map (NOCustomMaps 1.4.2): **0 mismatches** in all three steps.

## Verified in game

One unattended run of the *Cascadia Falling* mission on 2026-11-12 (game 0.34.6, BepInEx 5.4.23.4, NOCustomMaps 1.4.2,
about six minutes of play), with NOCustomMaps, NO AI Flight Fix, NO Cloud Deck and other mods loaded. The log read:

```
NO Lake Index 1.0.0 patched CustomMaps.LakeSurfaces.LakeAt (NOCustomMaps 1.4.2, module d5f38e03-... is the reviewed 1.4.2 build); verify first 10000, audit 1 in 4096
lake index built: 615 sheets, 84002 triangles, grid 513 x 513 cells of 780 m, 11819 entries (10555 cells with water, at most 6 sheets in a cell), 1.07 MB, 8.7 ms
verified 10000 lookups against NOCustomMaps' own LakeAt, 0 mismatches: the index answers from now on (615 sheets)
12712171 lake lookups answered by the index, 13104 checked against NOCustomMaps, 0 left to NOCustomMaps
```

No errors or warnings from the plugin. So in the game it read the same lake data as the offline copy and gave the
same answers on every checked lookup.

## Not verified yet

- The per-frame saving in a real session. That run had no frame-time recorder; the timings above come from the
  offline harness and the Mono glue test.

## Credits

- NOCustomMaps by BatongMaster (MIT licence) does all the lake work. This plugin only decides which of its sheets to
  ask. It calls NOCustomMaps' compiled `Contains` and repeats `LakeAt`'s bounding-box comparisons. No NOCustomMaps
  source is included. Upstream suggestion: https://github.com/BatongMaster/NOCustomMaps/issues/2 . This plugin is a
  stopgap until NOCustomMaps indexes its lakes itself; it then stands aside on its own, because `LakeAt`'s code
  changes.
- Written with AI assistance (Claude, by Anthropic) and tested as described above.
