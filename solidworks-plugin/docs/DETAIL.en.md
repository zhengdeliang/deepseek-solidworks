# SolidWorks modeling, assembly and drawings

Describe a part in a DeepSeek Harness conversation, by text or image, ask it to assemble existing parts, or ask for a production drawing of an existing assembly. The model turns dimensions, assumptions, steps, assembly relationships or drawing content into a plan for your approval. Once approved, the plugin creates a new part and builds it step by step, creates an assembly and inserts existing `.SLDPRT` components with basic mates, or creates a drawing with views, sections, dimensions, notes, BOM, balloons and a title block. It checks the result, saves the files, exports, and posts a screenshot back into the conversation.

## Use

1. Have SolidWorks 2021–2023 desktop running locally with a working license, or let the plugin start it. Keep its window usable.
2. Describe the part or attach a dimensioned drawing, a sketch or a screenshot. The model lists dimensions and missing data first. Estimated dimensions are marked as assumptions and must be confirmed.
3. The model presents a plan and an approval card with the part name, units, every step, assumptions, checks and output files. Nothing is created in SolidWorks before you approve.
4. Only **Approve** starts the new part or assembly. Any change to dimensions, features or mates needs a new plan and a new approval.
5. Inspect the feature tree, bounding box and volume for a part, the components, mates and bounding box for an assembly, or the view, section, BOM, balloon, dimension and note counts for a drawing. After the checks pass, export the files; the screenshot appears in the chat.

Unless you specify a name, the part name, output file names, and SolidWorks feature-tree names default to Chinese, for example 健身车脚踏曲柄, 左端凸台, 中心通孔, and 套管主体. A name you specify explicitly takes priority. The recipe still uses ASCII ids internally for references; those ids are not shown in the feature tree.

## What version 4 does

- Creates new parts; or creates assemblies from existing `.SLDPRT` files inside the workspace without opening or editing the source parts.
- Sketches on the front, top and right planes and their offsets, with lines, circles, arcs, rectangles and polygons.
- Defines custom datum planes by absolute `origin`, `u`, and `v`; the plane normal is `u×v`. Sketches can be drawn on these planes and used for extruded bosses and cuts, holes, and revolves whose axis still lies in the sketch plane. This covers angled branches and flanges/holes on inclined faces.
- Extruded bosses and cuts, revolved bosses and cuts, simple round through or blind holes, constant-radius fillets, linear patterns and circular patterns about a principal axis through the origin.
- Checks feature errors, body count, bounding box and volume after building. Failed checks block final export.
- Saves `.SLDPRT` under `models/<part>/` in the session workspace and exports STEP, STL and a PDF preview on request. The PDF is a first-angle three-view preview generated from a temporary drawing, not a dimensioned production drawing; production drawings come from a `type: "drawing"` recipe.
- **Version 3 assemblies**: an `assembly` recipe lists existing parts, inserts them from `components`, adds `coincident`, `concentric` and `distance` mates from `mates`, checks component count, mate count and bounding box, and exports `.SLDASM`, STEP and PNG. Top-level components only; no subassemblies.
- **New `sw_inspect_part`**: opens a copy of an existing workspace `.SLDPRT` read-only and returns reference planes, circular edges, cylindrical faces and planar faces as candidates for mate references. The original part is not modified.
- Assembly components are copied into the output folder's `components/` directory and inserted from those copies, so the output is self-contained and source parts stay unchanged.
- **Version 4 drawings**: a `type: "drawing"` recipe creates an A3 drawing from a `.drwdot` for an existing `.SLDASM`, adds base/section views, dimensions, notes, BOM and balloons at sheet coordinates, fills the title block, checks the view/section/BOM/balloon/dimension/note counts, and exports `.SLDDRW`, PDF, DWG and PNG.
- Drawing and BOM templates live in `solidworks-plugin/templates/`; the default drawing output root is `drawings/`. See [RECIPE.md](RECIPE.md) and [templates/README.md](../templates/README.md).

## What version 4 still does not do

- Parts: no drawing annotations, hole wizard, shell, chamfer, loft, sweep, surfaces, sheet metal, weldments, simulation or CAM.
- No sketches on existing model faces; a custom datum plane is defined by absolute coordinates in the recipe, not picked from a model face.
- No arbitrary-direction revolve axes. An angled branch is expressed by a custom plane plus an extrusion normal to it.
- Does not modify existing models or reuse their features.
- Assemblies: only top-level existing `.SLDPRT` files and coincident/concentric/distance mates; no subassemblies, flexible components, BOM, exploded views, interference or motion/contact. Assemblies do not automatically produce drawings; use a separate drawing recipe. Assembly PDF/STL export is deferred.
- Drawings: one sheet and one assembly; no multi-sheet, subassembly, automatic view arrangement, automatic model dimensions, or persisted manual layout. Dimensions and notes are placed at recipe sheet coordinates. Fit callouts are plain notes without leaders at present; BOM names/materials/empty cells are table overrides.
- Centerlines and symmetry lines are drawn from recipe sheet coordinates; the native BOM header is one row, so the J-5 two-row 单件/总计/质量 header is an overlaid header table.
- No point-cloud import or automatic measurement from images. The current DeepSeek conversation reads the image; uncertain dimensions, mates and part mappings become assumptions that you confirm before modeling or assembly.
- SolidWorks must run on an interactive desktop. A blocking dialog can stall automation; the tool reports a timeout and asks you to clear the dialog first.

## Safety and files

- Uses the official SolidWorks COM API. No mouse or keyboard automation and no changes to SolidWorks preferences.
- Touches only documents it creates and component copies in the output directory. A single build runs at a time.
- The plan must be approved by the live user in the current session. A subagent cannot approve it.
- Writes only inside the current workspace and does not overwrite existing outputs unless the approved plan allows it.
- Saves a checkpoint after each successful feature for a part; assemblies do not keep intermediate checkpoints. A failed feature or mate stops the build and names the step or mate; the plan is never changed silently.
- Screenshots are stored as session attachments; file links point to real workspace outputs.

## Limits

A model that satisfies the stated geometry and checks is not necessarily functionally or manufacturably correct. Misread drawings, missing dimensions or a sketch interpreted as a measured shape can produce a wrong model. Review the plan and the screenshot.
