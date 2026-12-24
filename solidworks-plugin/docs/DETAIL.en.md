# SolidWorks modeling

Describe a part in a DeepSeek Harness conversation, by text or image. The model turns dimensions, assumptions and steps into a plan for your approval. Once approved, the plugin creates a new part in the local SolidWorks 2021–2023 desktop installation, builds it step by step, checks it, saves a `.SLDPRT`, exports STEP, STL and a three-view PDF preview, and posts a screenshot back into the conversation.

## Use

1. Have SolidWorks 2021–2023 desktop running locally with a working license, or let the plugin start it. Keep its window usable.
2. Describe the part or attach a dimensioned drawing, a sketch or a screenshot. The model lists dimensions and missing data first. Estimated dimensions are marked as assumptions and must be confirmed.
3. The model presents a plan and an approval card with the part name, units, every step, assumptions, checks and output files. Nothing is created in SolidWorks before you approve.
4. Only **Approve** starts the new part. Any change to dimensions or features needs a new plan and a new approval.
5. Inspect the feature tree, bounding box and volume result. After the checks pass, export the files; the screenshot appears in the chat.

Unless you specify a name, the part name, output file names, and SolidWorks feature-tree names default to Chinese, for example 健身车脚踏曲柄, 左端凸台, 中心通孔, and 套管主体. A name you specify explicitly takes priority. The recipe still uses ASCII ids internally for references; those ids are not shown in the feature tree.

## What version 2 does

- Creates new parts only; never opens or edits existing documents.
- Sketches on the front, top and right planes and their offsets, with lines, circles, arcs, rectangles and polygons.
- Defines custom datum planes by absolute `origin`, `u`, and `v`; the plane normal is `u×v`. Sketches can be drawn on these planes and used for extruded bosses and cuts, holes, and revolves whose axis still lies in the sketch plane. This covers angled branches and flanges/holes on inclined faces.
- Extruded bosses and cuts, revolved bosses and cuts, simple round through or blind holes, constant-radius fillets, linear patterns and circular patterns about a principal axis through the origin.
- Checks feature errors, body count, bounding box and volume after building. Failed checks block final export.
- Saves `.SLDPRT` under `models/<part>/` in the session workspace and exports STEP, STL and a PDF preview on request. The PDF is a first-angle three-view drawing preview, not a dimensioned production drawing.

## What version 2 still does not do

- No assemblies, drawing annotations, hole wizard, shell, chamfer, loft, sweep, surfaces, sheet metal, weldments, simulation or CAM.
- No sketches on existing model faces; a custom datum plane is defined by absolute coordinates in the recipe, not picked from a model face.
- No arbitrary-direction revolve axes. An angled branch is expressed by a custom plane plus an extrusion normal to it.
- Does not modify existing models or reuse their features.
- No point-cloud import or automatic measurement from images. The current DeepSeek conversation reads the image; uncertain dimensions become assumptions that you confirm before modeling.
- SolidWorks must run on an interactive desktop. A blocking dialog can stall automation; the tool reports a timeout and asks you to clear the dialog first.

## Safety and files

- Uses the official SolidWorks COM API. No mouse or keyboard automation and no changes to SolidWorks preferences.
- Touches only documents it creates. A single build runs at a time.
- The plan must be approved by the live user in the current session. A subagent cannot approve it.
- Writes only inside the current workspace and does not overwrite existing outputs unless the approved plan allows it.
- Saves a checkpoint after each successful feature. A failed feature stops the build and names the step; the plan is never changed silently.
- Screenshots are stored as session attachments; file links point to real workspace outputs.

## Limits

A model that satisfies the stated geometry and checks is not necessarily functionally or manufacturably correct. Misread drawings, missing dimensions or a sketch interpreted as a measured shape can produce a wrong model. Review the plan and the screenshot.
