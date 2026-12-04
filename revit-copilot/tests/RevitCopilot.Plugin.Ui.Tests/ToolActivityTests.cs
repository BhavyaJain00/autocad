using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RevitCopilot.Core.Agents;
using RevitCopilot.Core.Learning;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.ViewModels;

namespace RevitCopilot.Plugin.Ui.Tests;

/// <summary>"CAD activity" rows of the Revit tools: titles from the arguments, add-in reports, capture_view pictures (no rendering).</summary>
public sealed class ToolActivityTests : IDisposable
{
    private readonly string _temp;

    public ToolActivityTests()
    {
        TestEnvironment.Isolate();
        _temp = Directory.CreateTempSubdirectory("revitcopilot-activity-").FullName;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public void Every_registered_tool_and_bridge_tool_has_a_label()
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.All(registry.Definitions, d => Assert.True(ToolActivityText.IsKnown(d.Name), d.Name + " has no panel label."));

        string[] named =
        [
            "get_model_info", "list_elements", "get_element", "list_types", "list_views", "capture_view", "pick_point", "get_selection", "select_elements",
            "create_elements", "modify_elements", "set_parameters", "create_types", "delete_elements", "undo",
            "create_checkpoint", "list_checkpoints", "restore_checkpoint", "get_resume_info",
            "create_views", "set_active_view", "set_view_properties", "add_dimensions", "tag_elements", "create_sheets", "plan_drawing_set", "create_drawing_set", "export_pdf",
            "validate_plan", "check_model", "setup_project", "load_family", "place_services_legend", "set_presentation_style", "export_view_png",
            "revit_status", KnowledgeTools.RecallKnowledge, KnowledgeTools.RememberRule, KnowledgeTools.SaveRecipe, KnowledgeTools.SaveLesson,
            KnowledgeTools.Forget, KnowledgeTools.LearnStyleFromModel, KnowledgeTools.ListRecordings, KnowledgeTools.ReadRecording,
        ];
        Assert.All(named, n => Assert.True(ToolActivityText.IsKnown(n), n));
        Assert.Equal("Checking the Revit connection", ToolActivityText.Title("revit_status", ActivityState.Running));
        Assert.Equal("Selected elements to show you", ToolActivityText.Title("select_elements", ActivityState.Succeeded));
        Assert.False(ToolActivityText.IsKnown("select_objects"));
    }

    [Fact]
    public void Build_rows_say_what_is_built_and_keep_the_call_title_as_subtitle()
    {
        var group = new ActivityGroupItem();
        var row = group.Add("c1", "create_elements", "title: Outer walls, items: 1 item", "revit");
        Assert.True(row.IsBuild);
        Assert.Equal(ActivityKind.Other, row.Kind);
        Assert.Equal("Creating elements", row.Title);
        Assert.Equal("Outer walls", row.SubtitleText);

        row.ApplyArguments(OuterWalls());
        Assert.Equal("Creating walls", row.Title);
        Assert.Equal("Outer walls (9\")", row.SubtitleText);
        Assert.Equal("Outer walls (9\")", row.CallTitle);

        row.Finish(true, "Created 4 walls.", null);
        Assert.Equal("Created 4 walls", row.Title);

        var failed = group.Add("c2", "create_elements", "title: Doors", "revit");
        failed.ApplyArguments(new JsonObject { ["title"] = "Doors", ["items"] = new JsonArray(new JsonObject { ["type"] = "door" }) });
        Assert.Equal("Creating a door", failed.Title);
        failed.Finish(false, "items[0]: no wall at the point.", null);
        Assert.Equal("Create a door", failed.Title);
    }

    [Theory]
    [InlineData("create_elements", """{"items":[{"type":"door"},{"type":"window"},{"type":"window"}]}""", "Created 3 doors and windows")]
    [InlineData("create_elements", """{"items":[{"type":"walls","points":["0,0","10',0","10',10'"],"closed":false},{"type":"wall","from":"0,0","to":"0,10'"}]}""", "Created 3 walls")]
    [InlineData("create_elements", """{"items":[{"type":"level"},{"type":"room"},{"type":"stair"}]}""", "Created 3 elements")]
    [InlineData("create_elements", """{"items":[{"type":"room"}]}""", "Created 1 room")]
    [InlineData("create_views", """{"items":[{"kind":"elevation","direction":"all"}]}""", "Created 4 elevations")]
    [InlineData("create_views", """{"items":[{"kind":"section"},{"kind":"floor_plan"}]}""", "Created 2 views")]
    [InlineData("create_sheets", """{"sheets":[{"number":"A-101"},{"number":"A-102"}]}""", "Created 2 sheets")]
    [InlineData("add_dimensions", """{"view":"GROUND FLOOR","items":[{"kind":"wall_chain"},{"kind":"overall"}]}""", "Added 2 dimension strings")]
    [InlineData("tag_elements", """{"categories":["rooms","doors","windows"]}""", "Tagged rooms, doors and windows")]
    [InlineData("delete_elements", """{"ids":["1001","1002"]}""", "Deleted 2 elements")]
    [InlineData("modify_elements", """{"operations":[{"op":"move","ids":["1001","1002","1003"]}]}""", "Moved 3 elements")]
    [InlineData("modify_elements", """{"operations":[{"op":"move","ids":["1"]},{"op":"rotate","ids":["2"]}]}""", "Changed 2 elements")]
    [InlineData("set_parameters", """{"items":[{"id":"1001"}]}""", "Set parameters of 1 element")]
    [InlineData("list_elements", """{"category":"OST_Walls"}""", "Listed walls")]
    [InlineData("list_types", """{"category":"Doors"}""", "Listed door types")]
    [InlineData("undo", """{"count":3}""", "Undid the last 3 steps")]
    [InlineData("undo", """{"count":1}""", "Undid the last step")]
    [InlineData("capture_view", """{"view":"FRONT ELEVATION"}""", "Looked at FRONT ELEVATION")]
    [InlineData("capture_view", """{"view":"312456"}""", "Looked at the model")]
    [InlineData("create_elements", """{"items":"not an array"}""", "Created elements")]
    public void Done_titles_come_from_the_arguments(string tool, string arguments, string expected) =>
        Assert.Equal(expected, ToolActivityText.Title(tool, ActivityState.Succeeded, JsonNode.Parse(arguments)!.AsObject()));

    [Fact]
    public void Build_row_uses_the_cli_summary_until_the_add_in_reports_the_call() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var vm = Create(backend);
        backend.HoldOpen = true;
        backend.Script.Add(new ToolCallStarted("c1", "create_elements", "title: Outer walls, items: 1 item", "revit"));
        vm.ComposerText = "Build the outer walls";
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<ActivityGroupItem>().Any(), "row");
        var row = vm.Items.OfType<ActivityGroupItem>().Single().Rows.Single();
        Assert.Equal("Creating elements", row.Title);
        Assert.Equal("Outer walls", row.SubtitleText);
        Assert.Equal("Building in Revit: Outer walls", ActivityStatus.Label(false, row, false));

        IToolActivitySink sink = vm;
        var arguments = OuterWalls();
        sink.OnToolCallStarting("create_elements", arguments);
        arguments["title"] = "changed by the caller later";
        await Sta.Settle();
        Assert.True(row.HasCallDetails);
        Assert.Equal("Creating walls", row.Title);
        Assert.Equal("Outer walls (9\")", row.SubtitleText);

        sink.OnToolCallFinished("create_elements", OuterWalls(), new ToolResult
        {
            Success = true,
            Message = "Created 4 walls.",
            CreatedIds = [1001, 1002, 1003, 1004],
            DeletedIds = [990],
            Warnings = ["Highlighted walls overlap."],
        });
        await Sta.Settle();
        Assert.Equal("4 created · 1 deleted", row.OutcomeText);
        Assert.Single(row.Warnings);
        Assert.True(row.IsRunning);

        backend.Release();
        await send;
        vm.Dispose();
    });

    [Fact]
    public void Reports_that_arrive_before_the_cli_row_wait_for_it_and_pair_by_arguments() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var vm = Create(backend);
        backend.HoldOpen = true;
        vm.ComposerText = "Build";
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.IsBusy, "busy");

        IToolActivitySink sink = vm;
        var first = Levels();
        var second = OuterWalls();
        sink.OnToolCallStarting("create_elements", first);
        sink.OnToolCallFinished("create_elements", first, new ToolResult { Success = true, Message = "2 levels" });
        await Sta.Settle();
        Assert.Empty(vm.Items.OfType<ActivityGroupItem>());

        vm.Apply(new ToolCallStarted("a", "create_elements", "title: Levels, items: 2 items", "revit"), CurrentTurn(vm));
        vm.Apply(new ToolCallStarted("b", "create_elements", "title: Outer walls (9\"), items: 1 item", "revit"), CurrentTurn(vm));
        var rows = vm.Items.OfType<ActivityGroupItem>().Single().Rows;
        Assert.True(rows[0].HasCallDetails);
        Assert.True(rows[0].HasResultDetails);
        Assert.False(rows[1].HasCallDetails);
        Assert.Equal("Creating levels", rows[0].Title);

        sink.OnToolCallStarting("create_elements", second);
        sink.OnToolCallFinished("create_elements", second, new ToolResult { Success = true, CreatedIds = [1, 2] });
        await Sta.Settle();
        Assert.Equal("2 created", rows[1].OutcomeText);
        Assert.Null(rows[0].OutcomeText);
        Assert.Equal("Creating walls", rows[1].Title);

        backend.Release();
        await send;
        vm.Dispose();
    });

    [Fact]
    public void Reports_outside_a_panel_turn_are_ignored() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var vm = Create(backend);
        IToolActivitySink sink = vm;
        sink.OnToolCallStarting("create_elements", OuterWalls());
        sink.OnToolCallFinished("create_elements", OuterWalls(), new ToolResult { Success = true, CreatedIds = [1] });
        await Sta.Settle();

        backend.Script.Add(new ToolCallStarted("c1", "create_elements", "title: Outer walls, items: 1 item", "revit"));
        backend.Script.Add(new ToolCallFinished("c1", true, "Created 4 walls."));
        vm.ComposerText = "Build";
        await vm.SendAsync();
        var row = vm.Items.OfType<ActivityGroupItem>().Single().Rows.Single();
        Assert.False(row.HasCallDetails);
        Assert.True(row.ShowResultLine);
        Assert.Equal("Created 4 walls.", row.ResultSummary);
        Assert.Equal("Created elements", row.Title);
        vm.Dispose();
    });

    [Fact]
    public void Capture_view_row_says_looked_at_the_model_and_shows_the_picture() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var vm = Create(backend);
        backend.HoldOpen = true;
        backend.Script.Add(new ToolCallStarted("v1", "capture_view", string.Empty, "revit"));
        vm.ComposerText = "What is in this model?";
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<ActivityGroupItem>().Any(), "row");
        var row = vm.Items.OfType<ActivityGroupItem>().Single().Rows.Single();
        Assert.Equal("Looking at the model", row.Title);

        IToolActivitySink sink = vm;
        sink.OnToolCallFinished("capture_view", null, new ToolResult
        {
            Success = true,
            Message = "GROUND FLOOR, 46' x 32'",
            Images = [ToolImage.FromPng(TestImages.DrawingPng(320, 200))],
        });
        vm.Apply(new ToolCallFinished("v1", true, "GROUND FLOOR, 46' x 32'"), CurrentTurn(vm));
        await Sta.Settle();
        Assert.Equal("Looked at the model", row.Title);
        Assert.True(row.HasPicture);
        Assert.Equal(320, ((BitmapSource)row.Picture!).PixelWidth);
        Assert.Equal(string.Empty, row.SubtitleText);

        backend.Release();
        await send;
        vm.Dispose();
    });

    [Fact]
    public void Build_row_shows_its_checkpoint_and_the_export_row_links_the_png() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var revealed = new List<string>();
        var vm = new ChatViewModel(
            backend,
            Dispatcher.CurrentDispatcher,
            null,
            new PanelSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".json")),
            new CopilotSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + "-settings.json")))
        {
            FileRevealer = revealed.Add,
        };
        backend.HoldOpen = true;
        backend.Script.Add(new ToolCallStarted("c1", "create_elements", "title: Outer walls, items: 1 item", "revit"));
        backend.Script.Add(new ToolCallStarted("e1", "export_view_png", "view: FRONT ELEVATION", "revit"));
        vm.ComposerText = "Build the outer walls and export a PNG";
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<ActivityGroupItem>().Any(g => g.Rows.Count == 2), "rows");
        var rows = vm.Items.OfType<ActivityGroupItem>().Single().Rows;

        IToolActivitySink sink = vm;
        sink.OnToolCallStarting("create_elements", OuterWalls());
        sink.OnToolCallFinished("create_elements", OuterWalls(), new ToolResult
        {
            Success = true,
            Message = "Created 4 walls.",
            CreatedIds = [1001, 1002, 1003, 1004],
            Data = new JsonObject { ["checkpoint"] = new JsonObject { ["name"] = "before Outer walls" } },
        });

        var file = Path.Combine(_temp, "front_20261120-101500.png");
        sink.OnToolCallFinished("export_view_png", new JsonObject { ["view"] = "FRONT ELEVATION" }, new ToolResult
        {
            Success = true,
            Message = "Exported.",
            Data = new JsonObject { ["file"] = file, ["folder"] = _temp },
        });
        await Sta.Settle();

        var walls = rows[0];
        Assert.True(walls.HasCheckpoint);
        Assert.Contains("'before Outer walls'", walls.CheckpointText, StringComparison.Ordinal);
        Assert.False(walls.HasExportFile);

        var export = rows[1];
        Assert.False(export.HasCheckpoint);
        Assert.True(export.HasExportFile);
        Assert.Equal("front_20261120-101500.png", export.ExportFileName);
        Assert.True(vm.OpenExportFolderCommand.CanExecute(export.ExportFile));
        vm.OpenExportFolderCommand.Execute(export.ExportFile);
        Assert.Equal([file], revealed);

        backend.Release();
        await send;
        vm.Dispose();
    });

    [Fact]
    public void Status_lines_say_what_happens_in_revit()
    {
        var group = new ActivityGroupItem();
        Assert.Equal("Working in Revit", ActivityStatus.Label(false, null, false, new RevitTurnStatus(RevitTurnState.Drawing, 1)));
        Assert.Equal("Waiting for Revit (2nd in line)", ActivityStatus.Label(false, null, false, new RevitTurnStatus(RevitTurnState.Waiting, 2)));
        Assert.Equal("In Revit", new RevitTurnStatus(RevitTurnState.Drawing, 1).ShortText);

        var dims = group.Add("d", "add_dimensions", "title: Dimensions GF, view: GROUND FLOOR", "revit");
        Assert.Equal("Building in Revit: Dimensions GF", ActivityStatus.Label(false, dims, false));
        var untitled = group.Add("t", "tag_elements", "categories: 3 items", "revit");
        untitled.ApplyArguments(new JsonObject { ["categories"] = new JsonArray("rooms", "doors") });
        Assert.Equal("Tagging rooms and doors", ActivityStatus.Label(false, untitled, false));
        var look = group.Add("v", "capture_view", string.Empty, "revit");
        Assert.Equal("Looking at the model", ActivityStatus.Label(false, look, false));
        Assert.Equal("Using Some new tool", ActivityStatus.Label(false, group.Add("x", "some_new_tool", string.Empty, "revit"), false));
        Assert.Equal("Thinking", ActivityStatus.Label(false, null, false));
    }

    [Fact]
    public void Inspect_tools_get_readable_titles()
    {
        Assert.Equal("Listed views and sheets", ToolActivityText.Title("list_views", ActivityState.Succeeded));
        Assert.Equal("Reading the model info", ToolActivityText.Title("get_model_info", ActivityState.Running));
        Assert.Equal("Look at the model", ToolActivityText.Title("capture_view", ActivityState.Failed));
        Assert.Equal("Some new tool", ToolActivityText.Title("some_new_tool", ActivityState.Succeeded));
        Assert.Null(ToolActivityText.Outcome(new ToolResult { Success = true }));
        Assert.Equal("1 created · 2 changed", ToolActivityText.Outcome(new ToolResult { CreatedIds = [1], ModifiedIds = [2, 3] }));
        Assert.Equal("1 deleted", ToolActivityText.Outcome(new ToolResult { DeletedIds = [7] }));
    }

    internal static JsonObject OuterWalls() => new()
    {
        ["title"] = "Outer walls (9\")",
        ["items"] = new JsonArray(new JsonObject
        {
            ["type"] = "walls",
            ["points"] = new JsonArray("2'4.5,3'4.5", "27'7.5,3'4.5", "27'7.5,36'7.5", "2'4.5,36'7.5"),
            ["closed"] = true,
            ["thickness"] = "9",
        }),
    };

    internal static JsonObject Levels() => new()
    {
        ["title"] = "Levels",
        ["items"] = new JsonArray(
            new JsonObject { ["type"] = "level", ["name"] = "GROUND FLOOR", ["elevation"] = "1'6" },
            new JsonObject { ["type"] = "level", ["name"] = "FIRST FLOOR", ["elevation"] = "12'" }),
    };

    private static TurnInfo CurrentTurn(ChatViewModel vm) => vm.CurrentTurn ?? throw new InvalidOperationException("No turn is running.");

    private ChatViewModel Create(FakeBackend backend) =>
        new(backend, Dispatcher.CurrentDispatcher, null,
            new PanelSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".json")),
            new CopilotSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + "-settings.json")));
}
