using System.Text.Json.Nodes;
using RevitCopilot.Core.Agents;
using RevitCopilot.Core.Drafting;
using RevitCopilot.Core.Interaction;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Core.Tests.Drafting;

public sealed class DrawEntitiesTests
{
    // Architectural feet-inch drawing: 1 unit = 1 inch.
    private static readonly DrawingUnits Arch = new() { LUnits = 4, InsUnits = 1, LuPrec = 4 };

    // Millimetre drawing.
    private static readonly DrawingUnits Mm = new() { LUnits = 2, InsUnits = 4, LuPrec = 0 };

    // Decimal drawing without a unit size: feet-inches cannot be converted.
    private static readonly DrawingUnits Unitless = new() { LUnits = 2, InsUnits = 0 };

    private static JsonObject Args(string json) => JsonNode.Parse(json)!.AsObject();

    private static DrawEntitiesRequest Parse(string json, DrawingUnits? units = null)
    {
        var ok = DrawEntitiesRequest.TryParse(Args(json), units ?? Arch, out var request, out var errors);
        Assert.True(ok, string.Join(" | ", errors));
        Assert.Empty(errors);
        return request!;
    }

    private static IReadOnlyList<string> Errors(string json, DrawingUnits? units = null)
    {
        var ok = DrawEntitiesRequest.TryParse(Args(json), units ?? Arch, out var request, out var errors);
        Assert.False(ok);
        Assert.Null(request);
        Assert.NotEmpty(errors);
        return errors;
    }

    private static void Near(double expected, double actual) => Assert.Equal(expected, actual, 6);

    private static void Near(DrawPoint expected, DrawPoint actual)
    {
        Near(expected.X, actual.X);
        Near(expected.Y, actual.Y);
    }

    // ---------------------------------------------------------------- definition and schema

    [Fact]
    public void Definition_is_lint_clean_write_risk_and_not_reserved()
    {
        var definition = DrawEntitiesTool.Definition();
        Assert.Equal("draw_entities", definition.Name);
        Assert.Empty(definition.Lint());
        Assert.Equal(ToolRisk.Write, definition.Risk);
        Assert.DoesNotContain(definition.Name, BridgeTools.ReservedNames);
        Assert.Equal(["title", "items"], definition.InputSchema["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("run_commands", definition.Description, StringComparison.Ordinal);
        Assert.True(DrawEntitiesTool.IsDrawingCall("draw_entities"));
        Assert.True(DrawEntitiesTool.IsDrawingCall("run_commands"));
        Assert.False(DrawEntitiesTool.IsDrawingCall("capture_view"));
    }

    [Fact]
    public void Schema_accepts_every_item_type_and_the_description_example()
    {
        var schema = DrawEntitiesTool.Definition().InputSchema;
        var all = Args("""
            {"title":"All types","origin":"10',0","layer":"A-WALL","autoCheckpoint":false,"items":[
              {"type":"line","from":"0,0","to":"@10',0"},
              {"type":"polyline","points":["0,0",[120,0],"@0,8'"],"closed":true,"width":0},
              {"type":"rectangle","corner1":"0,0","corner2":"@4',3'","layer":"A-FURN","color":6},
              {"type":"circle","center":[24,24],"radius":"1'"},
              {"type":"arc","center":"0,0","radius":36,"startAngle":0,"endAngle":"90"},
              {"type":"arc","start":"0,0","mid":"1',1'","end":"2',0"},
              {"type":"text","at":"5',5'","text":"BED ROOM","height":9,"justify":"mc","rotation":0,"style":"Standard"},
              {"type":"mtext","at":"0,0","text":"LINE 1\\PLINE 2","height":"6","width":"4'","justify":"tl"},
              {"type":"dimension","from":"0,0","to":"12',0","dimLine":"0,-3'6","rotation":0,"text":"<>"},
              {"type":"aligned_dimension","from":"0,0","to":"3',4'","dimLine":"@1',0"},
              {"type":"hatch","points":["0,0","@4',0","@0,4'","@-4',0"],"pattern":"ANSI31","scale":24,"angle":45},
              {"type":"insert","name":"E-FAN","at":"8'3,9'9","scale":1,"rotation":90,"attributes":[{"tag":"ID","value":"F1"}],"linetype":"bylayer","color":"bylayer"}
            ]}
            """);
        Assert.Empty(JsonSchemaValidator.Validate(schema, all));

        var example = DrawEntitiesTool.Description[(DrawEntitiesTool.Description.IndexOf("{\"title\"", StringComparison.Ordinal))..];
        var exampleArgs = Args(example);
        Assert.Empty(JsonSchemaValidator.Validate(schema, exampleArgs));
        Assert.True(DrawEntitiesRequest.TryParse(exampleArgs, Arch, out var parsed, out var errors), string.Join(" | ", errors));
        Assert.Equal(3, parsed!.Items.Count);
    }

    [Theory]
    [InlineData("""{"items":[{"type":"line","from":"0,0","to":"1,1"}]}""")]
    [InlineData("""{"title":"x","items":[]}""")]
    [InlineData("""{"title":"x","items":[{"type":"spline","from":"0,0"}]}""")]
    [InlineData("""{"title":"x","items":[{"from":"0,0","to":"1,1"}]}""")]
    [InlineData("""{"title":"x","items":[{"type":"line","from":"0,0","to":"1,1","colour":3}]}""")]
    [InlineData("""{"title":"x","extra":1,"items":[{"type":"line","from":"0,0","to":"1,1"}]}""")]
    [InlineData("""{"title":"x","items":[{"type":"line","from":true,"to":"1,1"}]}""")]
    [InlineData("""{"title":"x","items":[{"type":"line","from":[1,2,3],"to":"1,1"}]}""")]
    [InlineData("""{"title":"x","items":[{"type":"circle","center":"0,0","radius":{"du":3}}]}""")]
    public void Schema_rejects_bad_shapes(string json) =>
        Assert.NotEmpty(JsonSchemaValidator.Validate(DrawEntitiesTool.Definition().InputSchema, Args(json)));

    [Fact]
    public void Schema_caps_the_number_of_items()
    {
        var items = new JsonArray();
        for (var i = 0; i <= DrawEntitiesTool.MaxItems; i++)
        {
            items.Add(new JsonObject { ["type"] = "line", ["from"] = "0,0", ["to"] = $"{i + 1},0" });
        }

        var args = new JsonObject { ["title"] = "Too many", ["items"] = items };
        Assert.NotEmpty(JsonSchemaValidator.Validate(DrawEntitiesTool.Definition().InputSchema, args));
        Assert.False(DrawEntitiesRequest.TryParse(args, Arch, out _, out var errors));
        Assert.Contains(errors, e => e.Contains("needs 1-500 items, got 501", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- every item type

    [Fact]
    public void Lines_polylines_and_rectangles_read_feet_inches_and_relative_points()
    {
        var request = Parse("""
            {"title":" Outer walls ","layer":"A-WALL","items":[
              {"type":"line","from":"7'1.5,0","to":"@10'-6\",0"},
              {"type":"polyline","points":["2',3'","@26',0","@0,34'","@-26',0"],"closed":true,"width":"1/2"},
              {"type":"rectangle","corner1":"0,0","corner2":"@4',-3'"}
            ]}
            """);
        Assert.Equal("Outer walls", request.Title);
        Assert.False(request.WantsCheckpoint);
        var line = request.Items[0];
        Assert.Equal(DrawKind.Line, line.Kind);
        Near(new DrawPoint(85.5, 0), line.Points[0]);
        Near(new DrawPoint(85.5 + 126, 0), line.Points[1]);
        Assert.Equal("A-WALL", line.Layer);

        var polyline = request.Items[1];
        Assert.True(polyline.Closed);
        Near(0.5, polyline.Width);
        Assert.Equal([new DrawPoint(24, 36), new DrawPoint(336, 36), new DrawPoint(336, 444), new DrawPoint(24, 444)], polyline.Points);

        var rectangle = request.Items[2];
        Assert.Equal(DrawKind.Rectangle, rectangle.Kind);
        Assert.True(rectangle.Closed);
        Assert.Equal([new DrawPoint(0, 0), new DrawPoint(48, 0), new DrawPoint(48, -36), new DrawPoint(0, -36)], rectangle.Points);
        Assert.Equal(["A-WALL"], request.Layers);
    }

    [Fact]
    public void Circles_and_both_arc_forms()
    {
        var request = Parse("""
            {"title":"Curves","items":[
              {"type":"circle","center":"1',1'","radius":"6\""},
              {"type":"arc","center":"3'1.5,10'4.5","radius":"3'","startAngle":0,"endAngle":"90d"},
              {"type":"arc","center":"0,0","radius":10,"startAngle":-90,"endAngle":450},
              {"type":"arc","start":"10,0","mid":"0,10","end":"-10,0"},
              {"type":"arc","start":"-10,0","mid":"0,10","end":"10,0"}
            ]}
            """);
        var circle = request.Items[0];
        Near(new DrawPoint(12, 12), circle.Center);
        Near(6, circle.Radius);

        var door = request.Items[1];
        Near(new DrawPoint(37.5, 124.5), door.Center);
        Near(36, door.Radius);
        Near(0, door.StartAngle);
        Near(90, door.EndAngle);

        Near(270, request.Items[2].StartAngle);
        Near(90, request.Items[2].EndAngle);

        // Counter-clockwise through the top: 0 -> 180.
        var ccw = request.Items[3];
        Near(new DrawPoint(0, 0), ccw.Center);
        Near(10, ccw.Radius);
        Near(0, ccw.StartAngle);
        Near(180, ccw.EndAngle);

        // Clockwise through the top is stored counter-clockwise: the same arc.
        var cw = request.Items[4];
        Near(0, cw.StartAngle);
        Near(180, cw.EndAngle);
    }

    [Fact]
    public void Text_and_mtext_read_justification_heights_and_paragraphs()
    {
        var request = Parse("""
            {"title":"Labels","items":[
              {"type":"text","at":"15',20'","text":"  BED  ROOM ","height":"9","justify":"MC"},
              {"type":"text","at":"0,0","text":"%%uGROUND FLOOR PLAN","height":12},
              {"type":"text","at":"0,0","text":"X","justify":"middle center","rotation":"90°"},
              {"type":"text","at":"0,0","text":"R","justify":"right"},
              {"type":"mtext","at":"0,0","text":"NOTES:\n1. ALL SIZES IN FEET\\P2. CHECK ON SITE","height":6,"width":"8'","justify":"bc"},
              {"type":"mtext","at":"0,0","text":"A"}
            ]}
            """);
        var name = request.Items[0];
        Assert.Equal("BED  ROOM", name.Text);
        Near(9, name.Height!.Value);
        Assert.Equal((1, 2), (name.HorizontalMode, name.VerticalMode));

        var title = request.Items[1];
        Assert.Equal((0, 0), (title.HorizontalMode, title.VerticalMode));
        Assert.Equal("%%uGROUND FLOOR PLAN", title.Text);

        Assert.Equal((1, 2), (request.Items[2].HorizontalMode, request.Items[2].VerticalMode));
        Near(90, request.Items[2].Rotation);
        Assert.Equal((2, 0), (request.Items[3].HorizontalMode, request.Items[3].VerticalMode));

        var notes = request.Items[4];
        Assert.Equal(DrawKind.MText, notes.Kind);
        Assert.Equal("NOTES:\\P1. ALL SIZES IN FEET\\P2. CHECK ON SITE", notes.Text);
        Assert.Equal(8, notes.Attachment);
        Near(96, notes.Width);
        Assert.Equal(1, request.Items[5].Attachment);
        Assert.Null(request.Items[5].Height);
    }

    [Fact]
    public void Dimensions_get_their_rotation_dim_line_and_override()
    {
        var request = Parse("""
            {"title":"Dimensions","items":[
              {"type":"dimension","from":"2',3'","to":"@9,0","dimLine":"@0,-6'6"},
              {"type":"dimension","from":"0,0","to":"0,10'","dimLine":"-3',0"},
              {"type":"dimension","from":"0,0","to":"3',4'","dimLine":"0,-2'","rotation":0,"text":"3'-0\" CLEAR"},
              {"type":"aligned_dimension","from":"0,0","to":"3',4'","dimLine":"@-1',1'","text":""}
            ]}
            """);
        var first = request.Items[0];
        Assert.Equal([new DrawPoint(24, 36), new DrawPoint(33, 36)], first.Points);
        Near(new DrawPoint(33, -42), first.DimLine);
        Near(0, first.Rotation);
        Assert.Null(first.Text);

        Near(90, request.Items[1].Rotation);
        Near(0, request.Items[2].Rotation);
        Assert.Equal("3'-0\" CLEAR", request.Items[2].Text);

        var aligned = request.Items[3];
        Assert.Equal(DrawKind.AlignedDimension, aligned.Kind);
        Near(new DrawPoint(24, 60), aligned.DimLine);
        Assert.Null(aligned.Text);
    }

    [Fact]
    public void Hatches_close_their_boundary_and_inserts_read_attributes()
    {
        var request = Parse("""
            {"title":"Fill and blocks","items":[
              {"type":"hatch","points":["0,0","10',0","10',8'","0,8'","0,0"],"pattern":"ar-conc","scale":"1","angle":45,"layer":"A-HATCH"},
              {"type":"hatch","points":["0,0","@4',0","@0,4'"]},
              {"type":"insert","name":"E-SWITCHBOARD","at":"7'1.5,4'0","rotation":90,"scale":-1,"attributes":[{"tag":"id","value":"SB1"}]},
              {"type":"insert","name":"E-FAN","at":"8'3,9'9"}
            ]}
            """);
        var concrete = request.Items[0];
        Assert.Equal(4, concrete.Points.Count); // the repeated first point is dropped
        Assert.Equal("AR-CONC", concrete.Pattern);
        Near(45, concrete.Angle);
        Assert.Equal("A-HATCH", concrete.Layer);

        var solid = request.Items[1];
        Assert.Equal("SOLID", solid.Pattern);
        Near(1, solid.Scale);

        var board = request.Items[2];
        Assert.Equal("E-SWITCHBOARD", board.BlockName);
        Near(new DrawPoint(85.5, 48), board.At);
        Near(-1, board.Scale);
        Near(90, board.Rotation);
        Assert.Equal([new DrawAttribute("ID", "SB1")], board.Attributes);
        Assert.Empty(request.Items[3].Attributes);
        Near(1, request.Items[3].Scale);
    }

    [Fact]
    public void Common_properties_layers_colours_and_linetypes()
    {
        var request = Parse("""
            {"title":"Props","layer":"A-WALL","items":[
              {"type":"line","from":"0,0","to":"1,0"},
              {"type":"line","from":"0,0","to":"1,0","layer":" A-GRID ","linetype":"CENTER","color":"1"},
              {"type":"line","from":"0,0","to":"1,0","color":"bylayer","linetype":"BYLAYER"},
              {"type":"line","from":"0,0","to":"1,0","color":"243,233,212","linetype":"byblock"},
              {"type":"line","from":"0,0","to":"1,0","color":0},
              {"type":"line","from":"0,0","to":"1,0","color":"magenta"}
            ]}
            """);
        Assert.Equal("A-WALL", request.Items[0].Layer);
        Assert.Null(request.Items[0].Color);
        Assert.Equal("A-GRID", request.Items[1].Layer);
        Assert.Equal("CENTER", request.Items[1].Linetype);
        Assert.Equal(new DrawColor(DrawColorKind.Index, 1), request.Items[1].Color);
        Assert.Equal(DrawColorKind.ByLayer, request.Items[2].Color!.Kind);
        Assert.Equal("ByLayer", request.Items[2].Linetype);
        Assert.Equal("243,233,212", request.Items[3].Color!.ToString());
        Assert.Equal("ByBlock", request.Items[3].Linetype);
        Assert.Equal(DrawColorKind.ByBlock, request.Items[4].Color!.Kind);
        Assert.Equal(6, request.Items[5].Color!.Index);
        Assert.Equal(["A-WALL", "A-GRID"], request.Layers);
    }

    [Fact]
    public void Standard_layers_come_from_the_template_and_the_services_layers()
    {
        var wall = StandardLayer.Find("a-wall")!;
        Assert.Equal(("A-WALL", (short)7, "Continuous", 50), (wall.Name, wall.Color, wall.Linetype, wall.Lineweight));
        var grid = StandardLayer.Find("A-GRID")!;
        Assert.Equal(("CENTER", 18), (grid.Linetype, grid.Lineweight));
        var drains = StandardLayer.Find("P-DRAN")!;
        Assert.Equal(("DASHED", 30), (drains.Linetype, drains.Lineweight));
        Assert.Null(StandardLayer.Find("MY-LAYER"));
        Assert.Null(StandardLayer.Find(" "));
    }

    // ---------------------------------------------------------------- origin, units and points

    [Fact]
    public void Origin_shifts_absolute_points_once_and_relative_points_follow()
    {
        var request = Parse("""
            {"title":"First floor","origin":"60',0","items":[
              {"type":"polyline","points":["0,0","@10',0","@0,10'","0,10'"]},
              {"type":"text","at":[60,60],"text":"STAIR"},
              {"type":"line","from":"0,0","to":"10'<90"},
              {"type":"line","from":"0,0","to":"@10'<90"}
            ]}
            """);
        Near(new DrawPoint(720, 0), request.Origin);
        Assert.Equal([new DrawPoint(720, 0), new DrawPoint(840, 0), new DrawPoint(840, 120), new DrawPoint(720, 120)], request.Items[0].Points);
        Near(new DrawPoint(780, 60), request.Items[1].At);
        Near(new DrawPoint(720, 120), request.Items[2].Points[1]); // absolute polar from the origin
        Near(new DrawPoint(720, 120), request.Items[3].Points[1]); // relative polar from the line's start
    }

    [Theory]
    [InlineData("150", 150)]
    [InlineData("4.5", 4.5)]
    [InlineData("4-1/2", 4.5)]
    [InlineData("1/2", 0.5)]
    [InlineData("-6", -6)]
    [InlineData("12'6", 150)]
    [InlineData("12'-6\"", 150)]
    [InlineData("10'-6\"", 126)]
    [InlineData("7'1.5", 85.5)]
    [InlineData("9\"", 9)]
    [InlineData("4-1/2\"", 4.5)]
    [InlineData("12ft 6in", 150)]
    [InlineData("0", 0)]
    public void Lengths_are_drawing_units_or_feet_inches(string text, double expected) =>
        Near(expected, DrawEntitiesRequest.ParseLengthText(text, Arch, out _)!.Value);

    [Fact]
    public void Feet_inches_convert_to_millimetres_and_are_refused_without_a_unit_size()
    {
        Near(3810, DrawEntitiesRequest.ParseLengthText("12'6", Mm, out _)!.Value);
        Near(150, DrawEntitiesRequest.ParseLengthText("150", Mm, out _)!.Value);
        Near(3000, DrawEntitiesRequest.ParseLength(JsonValue.Create(3000), Mm, out _)!.Value);
        Near(150, DrawEntitiesRequest.ParseLengthText("150", Unitless, out _)!.Value);
        Assert.Null(DrawEntitiesRequest.ParseLengthText("12'6", Unitless, out var error));
        Assert.Contains("plain numbers", error, StringComparison.Ordinal);
        Assert.Null(DrawEntitiesRequest.ParseLengthText("twelve", Arch, out error));
        Assert.Contains("not a length", error, StringComparison.Ordinal);

        var request = Parse("""{"title":"mm","items":[{"type":"circle","center":"1',0","radius":"6\""}]}""", Mm);
        Near(new DrawPoint(304.8, 0), request.Items[0].Center);
        Near(152.4, request.Items[0].Radius);
    }

    [Theory]
    [InlineData("left", 0, 0)]
    [InlineData("C", 1, 0)]
    [InlineData("Right", 2, 0)]
    [InlineData("middle", 4, 0)]
    [InlineData("TL", 0, 3)]
    [InlineData("top-center", 1, 3)]
    [InlineData("mc", 1, 2)]
    [InlineData("MIDDLE_RIGHT", 2, 2)]
    [InlineData("bl", 0, 1)]
    [InlineData("bottom center", 1, 1)]
    [InlineData("br", 2, 1)]
    public void Text_justifications_map_to_autocad_modes(string text, int horizontal, int vertical) =>
        Assert.Equal((horizontal, vertical), DrawEntitiesRequest.ParseTextJustify(text));

    [Fact]
    public void Mtext_attachments_and_unknown_justifications()
    {
        Assert.Equal(1, DrawEntitiesRequest.ParseMTextAttachment("tl"));
        Assert.Equal(2, DrawEntitiesRequest.ParseMTextAttachment("center"));
        Assert.Equal(5, DrawEntitiesRequest.ParseMTextAttachment("MC"));
        Assert.Equal(9, DrawEntitiesRequest.ParseMTextAttachment("bottom right"));
        Assert.Null(DrawEntitiesRequest.ParseMTextAttachment("diagonal"));
        Assert.Null(DrawEntitiesRequest.ParseTextJustify("aligned"));
        Assert.Null(DrawEntitiesRequest.ParseTextJustify(null));
    }

    [Fact]
    public void Colours_and_names_are_checked()
    {
        Assert.Equal(new DrawColor(DrawColorKind.Index, 8), DrawEntitiesRequest.ParseColor(JsonValue.Create(8), out _));
        Assert.Equal(DrawColorKind.ByLayer, DrawEntitiesRequest.ParseColor(JsonValue.Create(256), out _)!.Kind);
        Assert.Equal(DrawColorKind.TrueColor, DrawEntitiesRequest.ParseColor(JsonValue.Create("#FF8000"), out _)!.Kind);
        Assert.Null(DrawEntitiesRequest.ParseColor(JsonValue.Create(300), out var error));
        Assert.Contains("1-255", error, StringComparison.Ordinal);
        Assert.Null(DrawEntitiesRequest.ParseColor(JsonValue.Create("pinkish"), out _));
        Assert.Null(DrawEntitiesRequest.ParseColor(JsonValue.Create(2.5), out _));

        Assert.Null(DrawEntitiesRequest.NameProblem("A-ANNO-TEXT"));
        Assert.Null(DrawEntitiesRequest.NameProblem("Room labels 1"));
        Assert.NotNull(DrawEntitiesRequest.NameProblem(""));
        Assert.Contains("'*'", DrawEntitiesRequest.NameProblem("A*B"), StringComparison.Ordinal);
        Assert.NotNull(DrawEntitiesRequest.NameProblem("a/b"));
        Assert.NotNull(DrawEntitiesRequest.NameProblem(new string('x', 256)));
    }

    [Fact]
    public void Arc_through_three_points_and_dimension_rotation_helpers()
    {
        Assert.Null(DrawEntitiesRequest.ArcThrough(new DrawPoint(0, 0), new DrawPoint(1, 1), new DrawPoint(2, 2)));
        Assert.Null(DrawEntitiesRequest.ArcThrough(new DrawPoint(0, 0), new DrawPoint(0, 0), new DrawPoint(2, 2)));
        var arc = DrawEntitiesRequest.ArcThrough(new DrawPoint(0, -5), new DrawPoint(5, 0), new DrawPoint(0, 5))!.Value;
        Near(new DrawPoint(0, 0), arc.Center);
        Near(5, arc.Radius);
        Near(270, arc.StartAngle);
        Near(90, arc.EndAngle);

        Assert.Equal(0, DrawEntitiesRequest.DefaultDimensionRotation(new DrawPoint(0, 0), new DrawPoint(10, 3)));
        Assert.Equal(90, DrawEntitiesRequest.DefaultDimensionRotation(new DrawPoint(0, 0), new DrawPoint(3, 10)));
        Near(-100, DrawEntitiesRequest.SignedArea([new DrawPoint(0, 0), new DrawPoint(0, 10), new DrawPoint(10, 10), new DrawPoint(10, 0)]));
    }

    // ---------------------------------------------------------------- errors: nothing drawn, every problem named

    [Fact]
    public void Every_problem_is_reported_with_its_item_index_and_a_fix()
    {
        var errors = Errors("""
            {"title":"Broken","items":[
              {"type":"line","from":"0,0","to":"0,0"},
              {"type":"line","from":"0,0","to":"1,1"},
              {"type":"circle","center":"0,0","radius":0},
              {"type":"text","at":"0,0","text":"TWO\nLINES"},
              {"type":"polyline","points":["0,0","@1 0","@1,0"]},
              {"type":"rectangle","corner1":"0,0","corner2":"10,0"},
              {"type":"arc","center":"0,0","radius":5,"start":"1,0"},
              {"type":"hatch","points":["0,0","1,1","2,2"]},
              {"type":"insert","name":"*Model_Space","at":"0,0"},
              {"type":"insert","name":"DOOR","at":"0,0","scale":0,"attributes":[{"tag":"A","value":"1"},{"tag":"a","value":"2"}]},
              {"type":"text","at":"0,0","text":"X","justify":"diagonal"},
              {"type":"line","from":"0,0","to":"1,0","layer":"A<B"},
              {"type":"dimension","from":"0,0","to":"0,0","dimLine":"0,-1'"}
            ]}
            """);
        Assert.Equal(13, errors.Count);
        Assert.Contains(errors, e => e.StartsWith("$.items[0] (line): from and to are the same point", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[2] (circle).radius: must be more than 0", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[3] (text).text: single-line text cannot have line breaks; use type mtext", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[4] (polyline).points[1]: '@1 0' is not a point", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[5] (rectangle): corner1 and corner2 must differ in both X and Y", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[6] (arc): give either center", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[7] (hatch).points: the boundary encloses no area", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[8] (insert).name: the block name '*Model_Space' contains '*'", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[9] (insert).scale: must not be 0", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[9] (insert).attributes[1].tag: a is given twice", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[10] (text).justify: 'diagonal' is not a justification", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[11] (line).layer: the layer name 'A<B' contains '<'", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Contains("items[1]", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[12] (dimension): from and to are the same point", StringComparison.Ordinal));
    }

    [Fact]
    public void Relative_points_need_an_earlier_point_and_a_failed_point_is_reported_once()
    {
        var errors = Errors("""{"title":"x","items":[{"type":"circle","center":"@1,1","radius":1},{"type":"line","from":"zero,0","to":"@10,0"},{"type":"polyline","points":["0,0","bad","@1,0","@0,1"]}]}""");
        Assert.Equal(3, errors.Count);
        Assert.StartsWith("$.items[0] (circle).center: '@1,1' is relative (@) but there is no earlier point", errors[0], StringComparison.Ordinal);
        Assert.StartsWith("$.items[1] (line).from: 'zero,0': x '", errors[1], StringComparison.Ordinal);
        Assert.StartsWith("$.items[2] (polyline).points[1]: 'bad' is not a point", errors[2], StringComparison.Ordinal);
    }

    [Fact]
    public void Missing_fields_title_and_units_are_explained()
    {
        Assert.False(DrawEntitiesRequest.TryParse(null, Arch, out _, out var none));
        Assert.Contains("arguments are missing", Assert.Single(none), StringComparison.Ordinal);

        var errors = Errors("""{"items":[{"type":"line"},{"type":"text","at":"0,0"},{"type":"insert","at":"0,0"},{"type":"arc","center":"0,0","radius":1,"startAngle":30}]}""");
        Assert.Contains(errors, e => e.StartsWith("$.title: required", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[0] (line).from: required", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[0] (line).to: required", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[1] (text).text: required", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[2] (insert).name: required", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("$.items[3] (arc).endAngle: required", StringComparison.Ordinal));

        var unitless = Errors("""{"title":"x","items":[{"type":"line","from":"0,0","to":"10',0"}]}""", Unitless);
        Assert.Contains("no unit size", Assert.Single(unitless), StringComparison.Ordinal);

        var origin = Errors("""{"title":"x","origin":"@1,1","items":[{"type":"line","from":"0,0","to":"10,0"}]}""");
        Assert.StartsWith("$.origin: '@1,1' is relative", Assert.Single(origin), StringComparison.Ordinal);
    }

    [Fact]
    public void Limits_on_points_text_and_the_error_list()
    {
        var points = new JsonArray();
        for (var i = 0; i < DrawEntitiesTool.MaxPoints; i++)
        {
            points.Add($"{i},{i % 2}");
        }

        var items = new JsonArray();
        for (var i = 0; i < 21; i++)
        {
            items.Add(new JsonObject { ["type"] = "polyline", ["points"] = points.DeepClone() });
        }

        Assert.False(DrawEntitiesRequest.TryParse(new JsonObject { ["title"] = "Huge", ["items"] = items }, Arch, out _, out var errors));
        Assert.Contains("21000 points in one call", Assert.Single(errors), StringComparison.Ordinal);

        var longText = new string('A', DrawEntitiesTool.MaxTextLength + 1);
        var textErrors = Errors($$"""{"title":"x","items":[{"type":"text","at":"0,0","text":"{{longText}}"}]}""");
        Assert.Contains("at most 500 characters", Assert.Single(textErrors), StringComparison.Ordinal);

        var many = new JsonArray();
        for (var i = 0; i < 100; i++)
        {
            many.Add(new JsonObject { ["type"] = "circle", ["center"] = "0,0", ["radius"] = -1 });
        }

        Assert.False(DrawEntitiesRequest.TryParse(new JsonObject { ["title"] = "x", ["items"] = many }, Arch, out _, out var capped));
        Assert.Equal(61, capped.Count);
        Assert.StartsWith("... and 40 more problems", capped[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Fields_another_type_uses_are_ignored_with_a_warning_and_checkpoints_follow_the_size()
    {
        var request = Parse("""{"title":"x","autoCheckpoint":true,"items":[{"type":"line","from":"0,0","to":"1,0","radius":3,"rotation":0}]}""");
        Assert.True(request.WantsCheckpoint);
        var warning = Assert.Single(request.Warnings);
        Assert.StartsWith("items[0] (line): ignored radius, rotation", warning, StringComparison.Ordinal);

        var big = new JsonArray();
        for (var i = 0; i < DrawEntitiesTool.AutoCheckpointMinItems; i++)
        {
            big.Add(new JsonObject { ["type"] = "line", ["from"] = "0,0", ["to"] = $"{i + 1},0" });
        }

        Assert.True(DrawEntitiesRequest.TryParse(new JsonObject { ["title"] = "Stage", ["items"] = big }, Arch, out var stage, out _));
        Assert.True(stage!.WantsCheckpoint);
        Assert.True(DrawEntitiesRequest.TryParse(new JsonObject { ["title"] = "Stage", ["items"] = big.DeepClone(), ["autoCheckpoint"] = false }, Arch, out var off, out _));
        Assert.False(off!.WantsCheckpoint);
    }

    // ---------------------------------------------------------------- the AI is told, and drawing calls count

    [Fact]
    public void Instructions_prefer_draw_entities_for_new_objects_within_the_limits()
    {
        var text = CopilotInstructions.Default;
        Assert.True(text.Length < 15_500, $"{text.Length} characters");
        Assert.Contains("draw_entities {title, layer, origin, items:[{type, ...}]}", text, StringComparison.Ordinal);
        Assert.Contains("Use it for ALL new objects; run_commands only for edits", text, StringComparison.Ordinal);
        Assert.Contains("Never type TEXT or MTEXT", text, StringComparison.Ordinal);
        Assert.DoesNotContain("TEXT [\"J\",\"MC\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DIMCONTINUE", text, StringComparison.Ordinal);
        Assert.Contains(DraftingGuides.Match("hatch"), g => g.Text.Contains("draw_entities hatch items", StringComparison.Ordinal));
        Assert.All(DraftingGuides.All, g => Assert.True(g.Text.Length < 1_200, g.Name));
        Assert.Contains("draw_entities", DraftingTools.UndoDefinition().Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Draw_entities_calls_count_as_drawing_stages_of_a_job()
    {
        var journal = new ConversationJournal();
        journal.BeginJob("Draw a room");
        journal.Observe(new ToolCallStarted("1", "draw_entities", "title: Walls", "revit"));
        journal.Observe(new ToolCallFinished("1", true, "Created 8 objects"));
        journal.Observe(new ToolCallStarted("2", "run_commands", "title: Openings", "revit"));
        journal.Observe(new ToolCallFinished("2", true, "Typed 4 commands"));
        journal.Observe(new ToolCallStarted("3", "draw_entities", "title: Text", "revit"));
        journal.Observe(new ToolCallFinished("3", false, "Nothing was drawn", "bad item"));
        Assert.Equal(2, journal.DrawingStages);
    }
}
