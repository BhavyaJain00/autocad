using System.IO;
using System.Text.Json.Nodes;
using RevitCopilot.Core.Agents;
using RevitCopilot.Core.Drafting;
using RevitCopilot.Core.Interaction;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Resources;
using RevitCopilot.Plugin.ViewModels;
using RevitCopilot.Plugin.Views;

namespace RevitCopilot.Plugin.Ui.Tests;

/// <summary>
/// Renders every panel state off-screen (RenderTargetBitmap, no window) to artifacts\ui\*.png so the look can be
/// reviewed, and asserts the key elements exist in each state. 430 px is the width of the palette docked on the right
/// of Revit; 320 px checks a narrow palette.
/// </summary>
public sealed class PaneRenderTests : IDisposable
{
    private const double Width = 430;
    private const double NarrowWidth = 320;
    private const double Height = 760;

    private readonly string _temp;

    public PaneRenderTests()
    {
        TestEnvironment.Isolate();
        _temp = Directory.CreateTempSubdirectory("revitcopilot-ui-").FullName;
    }

    public void Dispose()
    {
        DraftingPace.Watch = true;
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Theory]
    [InlineData(PanelTheme.Light)]
    [InlineData(PanelTheme.Dark)]
    public void Setup_state_when_no_provider_is_signed_in(PanelTheme theme) => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create(claude: SignInState.SignedOut, codexInstalled: false, gemini: SignInState.SignedOut);
        var pane = await CreatePaneAsync(backend, theme);
        Assert.True(pane.ViewModel.ShowSetup);
        Assert.False(pane.ViewModel.ShowWelcome);
        Save(pane, "01-setup", theme);
        pane.ViewModel.Dispose();
    });

    [Theory]
    [InlineData(PanelTheme.Light)]
    [InlineData(PanelTheme.Dark)]
    public void Welcome_state_with_example_prompts(PanelTheme theme) => Sta.Run(async () =>
    {
        var pane = await CreatePaneAsync(FakeBackend.Create(), theme);
        Assert.True(pane.ViewModel.ShowWelcome);
        Assert.Contains("Make the four elevations of this model", pane.ViewModel.ExamplePrompts);
        Assert.True(pane.ViewModel.HasModelChoice);
        Assert.True(pane.ViewModel.IsWatchPace);
        Save(pane, "02-welcome", theme);
        pane.ViewModel.Dispose();
    });

    [Theory]
    [InlineData(PanelTheme.Light, Width, "03-drafting")]
    [InlineData(PanelTheme.Dark, Width, "03-drafting")]
    [InlineData(PanelTheme.Light, NarrowWidth, "09-narrow-drafting")]
    [InlineData(PanelTheme.Dark, NarrowWidth, "09-narrow-drafting")]
    public void Drafting_turn_with_commands_picture_and_task_progress(PanelTheme theme, double width, string name) => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var pane = await CreatePaneAsync(backend, theme);
        var vm = pane.ViewModel;
        backend.HoldOpen = true;
        backend.Script.AddRange(DraftingScript());
        vm.ComposerText = ExamplePlanPrompt;
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<ActivityGroupItem>().Any(g => g.Rows.Count == 5), "tool rows");
        ReportDraftingCalls(vm);
        backend.Ui!.UpdatePlan(Plan(PlanTaskStatus.Completed, PlanTaskStatus.Completed, PlanTaskStatus.InProgress, PlanTaskStatus.Pending, PlanTaskStatus.Pending, PlanTaskStatus.Pending, PlanTaskStatus.Pending));
        await Sta.Settle();

        Assert.True(vm.IsBusy);
        Assert.True(vm.IsPlanPinned);
        Assert.Equal("Task Progress (2/7)", vm.Plan.Header);
        var rows = vm.Items.OfType<ActivityGroupItem>().Single().Rows;
        Assert.Equal(["Read the model info", "Set up the project", "Created 4 walls", "Looked at the model", "Creating walls"], rows.Select(r => r.Title));
        Assert.Equal([ActivityState.Succeeded, ActivityState.Succeeded, ActivityState.Succeeded, ActivityState.Succeeded, ActivityState.Running], rows.Select(r => r.State));
        Assert.True(rows[3].HasPicture);
        Assert.Equal("Outer walls (9\")", rows[2].SubtitleText);
        Assert.Equal("4 created · 1 changed", rows[2].OutcomeText);
        Save(pane, name, theme, width);
        if (width == Width)
        {
            // The whole conversation (the normal view keeps the newest part in sight).
            Save(pane, name + "-full", theme, width, 1560);
        }

        backend.Release();
        await send;
        vm.Dispose();
    });

    [Theory]
    [InlineData(PanelTheme.Light)]
    [InlineData(PanelTheme.Dark)]
    public void Room_list_and_build_it_question(PanelTheme theme) => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var pane = await CreatePaneAsync(backend, theme);
        var vm = pane.ViewModel;
        backend.HoldOpen = true;
        backend.Script.Add(new TextDone(RoomListMarkdown));
        vm.ComposerText = ExamplePlanPrompt;
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<AssistantMessageItem>().Any(), "room list");
        var answer = backend.Ui!.AskUserAsync(BuildItQuestion(), CancellationToken.None);
        await Sta.Settle();

        var card = vm.Items.OfType<QuestionCardItem>().Single();
        Assert.False(card.ShowSubmit);
        Assert.Equal(" (Recommended)", card.Questions[0].Options[0].RecommendedTag);
        Save(pane, "04-room-list-question", theme, Width, 900);

        card.Questions[0].Options[0].SelectCommand.Execute(null);
        var response = await answer;
        Assert.Equal(["Build it"], response.Answers[0].Selected);
        backend.Release();
        await send;
        vm.Dispose();
    });

    [Fact]
    public void Brief_questions_with_typed_other_answer() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var pane = await CreatePaneAsync(backend, PanelTheme.Light);
        var vm = pane.ViewModel;
        backend.HoldOpen = true;
        backend.Script.Add(new TextDone("A few details before I plan the rooms:"));
        vm.ComposerText = "Draw a ground floor plan for my plot";
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<AssistantMessageItem>().Any(), "assistant text");
        var answer = backend.Ui!.AskUserAsync(BriefQuestions(), CancellationToken.None);
        await Sta.Settle();

        var card = vm.Items.OfType<QuestionCardItem>().Single();
        Assert.True(card.ShowSubmit);
        card.Questions[0].Options[1].SelectCommand.Execute(null);
        card.Questions[1].OtherCommand.Execute(null);
        card.Questions[1].CustomText = "North-east corner, 3'-6\" wide";
        await Sta.Settle();
        Save(pane, "04b-brief-questions", PanelTheme.Light);

        card.SubmitCommand.Execute(null);
        var response = await answer;
        Assert.False(response.Cancelled);
        Assert.Equal("North-east corner, 3'-6\" wide", response.Answers[1].Custom);

        backend.Release();
        await send;
        vm.Dispose();
    });

    [Theory]
    [InlineData(PanelTheme.Light)]
    [InlineData(PanelTheme.Dark)]
    public void Approval_card_for_deleting_elements(PanelTheme theme) => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var pane = await CreatePaneAsync(backend, theme);
        var vm = pane.ViewModel;
        backend.HoldOpen = true;
        backend.Script.Add(new TextDone("The old partition between the kitchen and the dining room goes. I'll delete it now."));
        backend.Script.Add(new ToolCallStarted("s1", "delete_elements", "ids: 2 items", "revit"));
        vm.ComposerText = "Remove the kitchen partition";
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<ActivityGroupItem>().Any(), "row");

        var approval = backend.Ui!.RequestApprovalAsync(
            new ApprovalRequest
            {
                ToolName = "delete_elements",
                ToolTitle = "Delete 2 elements",
                Summary = "Deletes the wall 312456 (Brick - 4 1/2\", 10' long) and the door 312470 hosted in it.",
                Risk = ToolRisk.Destructive,
            },
            CancellationToken.None);
        await Sta.Settle();
        var card = vm.Items.OfType<ApprovalCardItem>().Single();
        Assert.False(card.ShowAlways);
        Save(pane, "05-approval", theme);

        card.ApproveCommand.Execute(null);
        Assert.Equal(ApprovalDecision.Approve, await approval);
        await Sta.Settle();
        Save(pane, "05b-approved", theme);

        backend.Release();
        await send;
        vm.Dispose();
    });

    [Fact]
    public void Not_signed_in_error_with_sign_in_button() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create(claude: SignInState.SignedOut, codex: SignInState.SignedIn);
        var pane = await CreatePaneAsync(backend, PanelTheme.Light);
        var vm = pane.ViewModel;
        backend.Script.Add(new TurnFailed("Claude Code is not signed in on this PC.", AgentFailureKind.NotSignedIn));
        vm.ComposerText = "What is in this model?";
        await vm.SendAsync();
        await Sta.Settle();

        var error = vm.Items.OfType<ErrorItem>().Single();
        Assert.True(error.ShowSignIn);
        Assert.True(vm.Items.OfType<TurnFooterItem>().Single().IsFailed);
        Save(pane, "06-not-signed-in", PanelTheme.Light);

        error.SignInCommand!.Execute(null);
        Assert.Equal([ProviderId.Claude], backend.SignIns);
        vm.Dispose();
    });

    [Theory]
    [InlineData(PanelTheme.Light)]
    [InlineData(PanelTheme.Dark)]
    public void Completed_turn_with_markdown_plan_and_footer(PanelTheme theme) => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var pane = await CreatePaneAsync(backend, theme);
        var vm = pane.ViewModel;
        backend.HoldOpen = true;
        backend.Script.AddRange(
        [
            new ToolCallStarted("a", "get_model_info", "", "revit"),
            new ToolCallFinished("a", true, "Feet and inches, 4 levels, 214 elements"),
            new ToolCallStarted("b", "list_views", "", "revit"),
            new ToolCallFinished("b", true, "12 views, 3 sheets"),
            new ToolCallStarted("c", "capture_view", "", "revit"),
            new ToolCallFinished("c", true, "GROUND FLOOR, 46' x 32' around the plan"),
            new TextDone(SummaryMarkdown),
            new Usage("claude-opus", 18_400, 1_300),
        ]);
        vm.ComposerText = "What is in this model?";
        var send = vm.SendAsync();
        await Sta.WaitUntil(() => vm.Items.OfType<AssistantMessageItem>().Any(), "summary");
        backend.Ui!.UpdatePlan(Plan(PlanTaskStatus.Completed, PlanTaskStatus.Completed, PlanTaskStatus.Completed, PlanTaskStatus.Completed, PlanTaskStatus.Completed, PlanTaskStatus.Completed, PlanTaskStatus.Skipped));
        await Sta.Settle();
        backend.Release();
        await send;
        await Sta.Settle(6);

        Assert.False(vm.IsBusy);
        Assert.Single(vm.Items.OfType<PlanCardItem>());
        Assert.Contains("19.7k tokens", vm.Items.OfType<TurnFooterItem>().Single().Text, StringComparison.Ordinal);
        vm.Items.OfType<PlanCardItem>().Single().Plan.IsExpanded = true;
        await Sta.Settle();
        Save(pane, "07-completed", theme, Width, 980);
        vm.Dispose();
    });

    [Theory]
    [InlineData(PanelTheme.Light)]
    [InlineData(PanelTheme.Dark)]
    public void Settings_open_with_sign_in_notice(PanelTheme theme) => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var pane = await CreatePaneAsync(backend, theme);
        var vm = pane.ViewModel;
        vm.IsSettingsOpen = true;
        vm.SignIn(vm.Providers[1]);
        await Sta.Settle();
        Assert.True(vm.HasNotice);
        Assert.Equal([ProviderId.Codex], backend.SignIns);
        Save(pane, "08-settings", theme);
        vm.Dispose();
    });

    [Fact]
    public void Composer_with_attachments_and_fast_mode() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var pane = await CreatePaneAsync(backend, PanelTheme.Light);
        var vm = pane.ViewModel;
        var pdf = Path.Combine(_temp, "Site plan - plot 14.pdf");
        var jpg = Path.Combine(_temp, "hand-sketch.jpg");
        File.WriteAllText(pdf, "pdf");
        File.WriteAllText(jpg, "jpg");
        vm.AddAttachments([pdf, jpg, Path.Combine(_temp, "missing.png")]);
        vm.ComposerText = "Use my hand sketch for the room layout and the site plan for the setbacks.\nKeep the car parking on the east side.";
        vm.IsFastPace = true;
        await Sta.Settle();
        Assert.Equal(2, vm.Attachments.Count);
        Assert.True(vm.NoticeIsError);
        Assert.False(DraftingPace.Watch);
        Save(pane, "10-attachments-fast", PanelTheme.Light);
        vm.Dispose();
    });

    [Fact]
    public void Switching_theme_recolors_the_same_pane() => Sta.Run(async () =>
    {
        var pane = await CreatePaneAsync(FakeBackend.Create(), PanelTheme.Light);
        pane.ApplyTheme(PanelTheme.Dark);
        Assert.Equal(PanelTheme.Dark, pane.Theme);
        Assert.True((bool)pane.FindResource("IsDarkTheme"));
        pane.ViewModel.Dispose();
    });

    [Fact]
    public void Both_themes_define_the_same_colors() => Sta.Run(() =>
    {
        var light = PanelThemes.Create(PanelTheme.Light);
        var dark = PanelThemes.Create(PanelTheme.Dark);
        Assert.Equal(light.Keys.Cast<object>().Select(k => k.ToString()).Order(), dark.Keys.Cast<object>().Select(k => k.ToString()).Order());
        Assert.Contains("AccentText", light.Keys.Cast<object>().Select(k => k.ToString()));
        return Task.CompletedTask;
    });

    internal const string ExamplePlanPrompt = "Build the ground floor for a 30' x 40' east-facing plot: car parking, living, kitchen, 2 bedrooms, 1 toilet, staircase";

    internal static IEnumerable<AgentEvent> DraftingScript() =>
    [
        new SessionStarted("session-1"),
        new TextDelta("Starting with the project setup, then the 9\" outer walls. "),
        new TextDone("Starting with the project setup, then the 9\" outer walls. I'll look at the model after each stage."),
        new ToolCallStarted("c1", "get_model_info", "", "revit"),
        new ToolCallFinished("c1", true, "Feet and inches, levels Level 1 and Level 2, empty model"),
        new ToolCallStarted("c2", "setup_project", "units: feet_inches, floors: 2", "revit"),
        new ToolCallFinished("c2", true, "Set up 6 levels, 2 wall types and 7 door and window types."),
        new ToolCallStarted("c3", "create_elements", "title: Outer walls (9\"), items: 1 item", "revit"),
        new ToolCallFinished("c3", true, "Created 4 walls."),
        new ToolCallStarted("c4", "capture_view", "", "revit"),
        new ToolCallFinished("c4", true, "GROUND FLOOR, 46' x 32' around the plan"),
        new ToolCallStarted("c5", "create_elements", "title: Inner walls (4 1/2\"), items: 3 items", "revit"),
    ];

    /// <summary>What the add-in reports for the calls of <see cref="DraftingScript"/> (full arguments and results).</summary>
    internal static void ReportDraftingCalls(IToolActivitySink sink)
    {
        var setup = new JsonObject { ["units"] = "feet_inches", ["floors"] = 2 };
        sink.OnToolCallStarting("setup_project", setup);
        sink.OnToolCallFinished("setup_project", setup, new ToolResult { Success = true, Message = "Set up 6 levels, 2 wall types and 7 door and window types.", CreatedIds = [501, 502, 503, 504] });

        var walls = Items("Outer walls (9\")", new JsonObject
        {
            ["type"] = "walls",
            ["points"] = new JsonArray("2'4.5,3'4.5", "27'7.5,3'4.5", "27'7.5,36'7.5", "2'4.5,36'7.5"),
            ["closed"] = true,
            ["thickness"] = "9",
            ["top_level"] = "FIRST FLOOR",
        });
        sink.OnToolCallStarting("create_elements", walls);
        sink.OnToolCallFinished("create_elements", walls, new ToolResult
        {
            Success = true,
            Message = "Created 4 walls.",
            CreatedIds = [0x2A1, 0x2A2, 0x2A3, 0x2A4],
            ModifiedIds = [0x2A0],
            Warnings = ["Highlighted walls overlap. One of them may be ignored when Revit finds room boundaries."],
        });

        sink.OnToolCallFinished("capture_view", new JsonObject(), new ToolResult
        {
            Success = true,
            Message = "GROUND FLOOR, 46' x 32' around the plan",
            Images = [ToolImage.FromPng(TestImages.DrawingPng(360, 240))],
        });

        var inner = Items("Inner walls (4 1/2\")",
            new JsonObject { ["type"] = "wall", ["from"] = "12'2.25,3'4.5", ["to"] = "12'2.25,36'7.5", ["thickness"] = "4.5" },
            new JsonObject { ["type"] = "wall", ["from"] = "2'4.5,19'2.25", ["to"] = "12'2.25,19'2.25", ["thickness"] = "4.5" },
            new JsonObject { ["type"] = "wall", ["from"] = "12'2.25,24'2.25", ["to"] = "27'7.5,24'2.25", ["thickness"] = "4.5" });
        sink.OnToolCallStarting("create_elements", inner);
    }

    internal static JsonObject Items(string title, params JsonObject[] items) =>
        new() { ["title"] = title, ["level"] = "GROUND FLOOR", ["items"] = new JsonArray([.. items]) };

    internal static PlanUpdate Plan(params PlanTaskStatus[] statuses)
    {
        string[] titles = ["Setup: levels and types", "Outer walls (9\")", "Inner walls (4 1/2\")", "Doors and windows", "Staircase", "Rooms", "Dimensions and tags"];
        return new PlanUpdate
        {
            Title = "Ground floor plan · 30' x 40' plot, east facing",
            Tasks = [.. statuses.Select((s, i) => new PlanTask { Title = titles[i], Status = s })],
        };
    }

    internal static QuestionRequest BuildItQuestion() => new()
    {
        Questions =
        [
            new UserQuestion
            {
                Header = "Room sizes",
                Question = "Shall I build this?",
                Options =
                [
                    new QuestionOption { Label = "Build it", Description = "Levels, 9\" outer walls, rooms as listed", Recommended = true },
                    new QuestionOption { Label = "Change sizes" },
                    new QuestionOption { Label = "Change rooms" },
                ],
            },
        ],
    };

    internal static QuestionRequest BriefQuestions() => new()
    {
        Questions =
        [
            new UserQuestion
            {
                Header = "Road side",
                Question = "Which side of the plot faces the road?",
                Options =
                [
                    new QuestionOption { Label = "North" },
                    new QuestionOption { Label = "East", Description = "Main door and car parking on the east", Recommended = true },
                    new QuestionOption { Label = "South" },
                    new QuestionOption { Label = "West" },
                ],
                AllowCustom = false,
            },
            new UserQuestion
            {
                Header = "Staircase",
                Question = "Where should the staircase go?",
                Options =
                [
                    new QuestionOption { Label = "Inside, near the living room" },
                    new QuestionOption { Label = "Outside, along the side setback" },
                ],
            },
        ],
    };

    private const string RoomListMarkdown = """
        Here is the plan I propose for the **30' x 40'** east-facing plot (road on the east):

        | Room | Clear size | Position |
        |---|---|---|
        | Car parking | 10'-0" x 18'-0" | front-left (NE) |
        | Living | 12'-0" x 14'-0" | front-right |
        | Kitchen | 8'-0" x 10'-0" | middle-right |
        | Bedroom 1 | 11'-0" x 12'-0" | rear-left |
        | Bedroom 2 | 10'-0" x 11'-0" | rear-right |
        | Toilet | 5'-0" x 7'-0" | rear-middle |
        | Staircase | 3'-6" wide, dog-legged | middle-left |

        Outer walls 9", inner walls 4 1/2". Building 24'-0" x 30'-0" with 3' side and 5' front setbacks.
        """;

    private const string SummaryMarkdown = """
        ## Model summary

        **GF-plan-30x40.rvt** uses feet and inches and holds the ground floor of a G+1 house.

        | Category | Elements | Notes |
        |---|---|---|
        | Walls | 14 | 9" outer, 4 1/2" inner |
        | Doors | 7 | MD 3'-6" main door |
        | Dimensions | 22 | all in feet-inches |

        Worth checking:
        - **Toilet** has no window yet
        - The staircase has 18 risers of 6 1/2"
          - Landing 3'-6" deep
        1. Add the toilet ventilator
        2. Dimension the staircase

        > Each AI step is one undo step in Revit (Ctrl+Z).

        ```
        Plot      30'-0" x 40'-0"
        Building  24'-0" x 30'-0"
        ```
        """;

    private async Task<CopilotPane> CreatePaneAsync(FakeBackend backend, PanelTheme theme)
    {
        var pane = new CopilotPane(backend, new CopilotPaneOptions
        {
            Theme = theme,
            FilePicker = new NoFiles(),
            PanelSettingsPath = Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".json"),
            SettingsPath = Path.Combine(_temp, Guid.NewGuid().ToString("N") + "-settings.json"),
            CheckProviderStatusOnLoad = false,
        });
        await pane.ViewModel.RefreshStatusesAsync();
        Assert.Same(pane.ViewModel, backend.Ui);
        return pane;
    }

    private static void Save(CopilotPane pane, string name, PanelTheme theme, double width = Width, double height = Height)
    {
        var path = Snapshot.Render(pane, width, height, $"{name}-{theme.ToString().ToLowerInvariant()}");
        Assert.True(new FileInfo(path).Length > 1000, "PNG was not written: " + path);
    }

    private sealed class NoFiles : IFilePicker
    {
        public IReadOnlyList<string> PickFiles() => [];
    }
}
