# Colour presentation elevation

Built-in recipe (AI Copilot). Turns a finished elevation into a colour presentation elevation from the model, with no hand colouring and no rendering: a second elevation of the same side (the line version stays), set_presentation_style on it (shaded with edges, shadows with the sun from the front-left, sky background, colours per category and per element), capture_view to check and export_view_png for a shareable PNG. Example: the south (road side) elevation of a house in the Warm colour scheme. The element ids are examples.

Saved 2026-12-04. These are tool calls that worked; adapt the points and sizes to the new model.

## Steps

```json
[
  {"tool":"list_views","arguments":{"kind":"elevation"},"note":"find the finished front (road side) elevation and its direction"},
  {"tool":"create_views","arguments":{"title":"Presentation elevation","items":[{"kind":"elevation","direction":"south","name":"FRONT ELEVATION - PRESENTATION","scale":"1/8\""}]},"note":"a second elevation of the road side for the colours; the line version stays as it is"},
  {"tool":"set_presentation_style","arguments":{"view":"FRONT ELEVATION - PRESENTATION","visual_style":"shaded","edges":true,"shadows":true,"sun":"afternoon","background":"sky","colors":[{"category":"Walls","color":"#F3E9D4"},{"category":"Floors","color":"#ECE8E0"},{"category":"Roofs","color":"#A0522D"},{"category":"Windows","color":"#70A2CA","transparency":40},{"category":"Doors","color":"#96623C"},{"category":"Railings","color":"#464E58"}]},"note":"Warm scheme; afternoon = sun from the west-south-west, the front-left of a south front"},
  {"tool":"list_elements","arguments":{"category":"walls","view":"FRONT ELEVATION - PRESENTATION","type_name":"Stone"},"note":"ids of the cladding or accent walls (by type name) for the next colours"},
  {"tool":"set_presentation_style","arguments":{"view":"FRONT ELEVATION - PRESENTATION","colors":[{"ids":[351240,351241],"color":"#C9B496"}]},"note":"stone cladding by element id; accent walls the same way (#C97A5C)"},
  {"tool":"capture_view","arguments":{"view":"FRONT ELEVATION - PRESENTATION"},"note":"check the colours, the shadows and that the windows read as glass"},
  {"tool":"export_view_png","arguments":{"view":"FRONT ELEVATION - PRESENTATION","width_px":2400,"file_name":"Front elevation presentation"},"note":"Documents\\RevitCopilot Exports\\<name>_<date-time>.png; tell the user the path"}
]
```

## Notes

- Workflow: get_model_info and list_views {kind: elevation}; the front is the road side (ask when unknown). Ask once with ask_user: the colour scheme (Warm cream + terracotta + sandstone, recommended / Modern white + grey + wood / Earthy brick + cream) and whether to keep the line elevation (default yes: a second elevation of the same side gets the colours). The elevation shows the model, so complete it first (chajjas, bands, parapet, railings).
- set_presentation_style: visual_style shaded with edges (or realistic), shadows on, sun from the front-left unless the user says otherwise ("morning" = from the east-south-east, "afternoon" = from the west-south-west, or {azimuth, altitude}), background sky (or gradient / white). Colours by category (Walls, Floors for the slab bands, Roofs, Windows, Doors, Railings, Planting) and by element ids for accent walls, cladding and features (list_elements with type_name or within gives the ids); up to 30 colours per call.
- Palettes (#RRGGBB): Warm (default): walls #F3E9D4, accent #C97A5C, stone #C9B496, bands #ECE8E0, wood #96623C, glass #70A2CA (transparency 40), metal #464E58. Modern white: walls #F8F6F0, accent grey #B0B2B4, wood cladding #96623C, glass #5A8CB4, metal #282C32. Earthy: brick cladding #B25E44, walls #ECDCBE, bands #F5F0E6, wood #784E30.
- Keep it calm: one colour per material, glass a little transparent, no more than 3-4 wall colours. What the Revit API cannot set (ambient shadows, exposure, rendering) is reported by the tool: say so, never fake it.
- Check with capture_view; change a colour by calling set_presentation_style again for that category or those ids.
- Share: export_view_png {view, file_name} writes Documents\RevitCopilot Exports\<name>_<date-time>.png and shows a preview. Width 2400 px by default, 3000-4000 px for printing. Tell the user the path.
- On a sheet (create_sheets) the view title shows its name and scale. The same steps work on a 3D view (create_views kind 3d, mode perspective). No photo-realistic rendering, materials or lights: a coloured model view only.
