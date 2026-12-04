using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using RevitCopilot.Core.Agents;
using RevitCopilot.Core.Interaction;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.ViewModels;
using RevitCopilot.Plugin.Web;

namespace RevitCopilot.Plugin.Ui.Tests;

/// <summary>
/// The web panel's bridge (Web/WebPanelBridge.cs) on the real view models: snapshots in the shape of
/// web-panel/src/lib/host/protocol.ts and the page's commands. No WebView2 and no window.
/// </summary>
public sealed class WebPanelBridgeTests : IDisposable
{
    private readonly string _temp;

    public WebPanelBridgeTests()
    {
        TestEnvironment.Isolate();
        _temp = Directory.CreateTempSubdirectory("revitcopilot-web-").FullName;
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
    public void Nothing_is_posted_until_the_page_is_ready_then_the_welcome_snapshot() => Sta.Run(async () =>
    {
        var (bridge, channel, _, shell) = Create(FakeBackend.Create());
        await shell.SelectedTab.RefreshStatusesAsync();
        bridge.Flush(force: true);
        Assert.Empty(channel.Messages);

        bridge.OnMessage("""{"cmd":"ready","v":1}""");
        await Sta.Settle();

        var snapshot = channel.LastSnapshot();
        Assert.Equal(1, snapshot.GetProperty("v").GetInt32());
        Assert.Equal("dark", snapshot.GetProperty("theme").GetString());
        Assert.Equal("Revit 2027", snapshot.GetProperty("product").GetString());
        var tab = Assert.Single(snapshot.GetProperty("tabs").EnumerateArray());
        Assert.Equal(snapshot.GetProperty("selectedTabId").GetString(), tab.GetProperty("id").GetString());
        Assert.Equal("idle", tab.GetProperty("state").GetString());

        var chat = snapshot.GetProperty("chat");
        Assert.True(chat.GetProperty("showWelcome").GetBoolean());
        Assert.False(chat.GetProperty("busy").GetBoolean());
        Assert.Equal(JsonValueKind.Null, chat.GetProperty("activity").ValueKind);
        Assert.Equal(5, chat.GetProperty("examplePrompts").GetArrayLength());
        Assert.Equal(["Claude", "Codex", "Gemini"], chat.GetProperty("providers").EnumerateArray().Select(p => p.GetProperty("id").GetString()));
        Assert.Equal("ready", chat.GetProperty("providers")[0].GetProperty("state").GetString());
        Assert.Equal("signed-out", chat.GetProperty("providers")[1].GetProperty("state").GetString());
        Assert.Equal("Claude", chat.GetProperty("selectedProviderId").GetString());
        Assert.Equal(shell.SelectedTab.IsWatchPace ? "watch" : "fast", chat.GetProperty("composer").GetProperty("pace").GetString());
        Assert.Equal(0, chat.GetProperty("composer").GetProperty("textVersion").GetInt32());

        // Unchanged state is not posted again.
        var count = bridge.PostedCount;
        bridge.Flush();
        Assert.Equal(count, bridge.PostedCount);
        shell.Dispose();
    });

    [Fact]
    public void Send_runs_a_turn_and_the_conversation_items_follow_the_protocol() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        backend.Script.AddRange(PaneRenderTests.DraftingScript());
        backend.Script.Add(new TextDone("Plot and outer walls are drawn."));
        var (bridge, channel, _, shell) = Create(backend);
        Ready(bridge);

        bridge.OnMessage("""{"cmd":"send","text":"Draw the plot"}""");
        await Sta.WaitUntil(() => !shell.SelectedTab.IsBusy && shell.SelectedTab.Items.OfType<TurnFooterItem>().Any(), "the turn to finish");
        bridge.Flush();

        Assert.Equal(["Draw the plot"], backend.Sent);
        var chat = channel.LastSnapshot().GetProperty("chat");
        var items = chat.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["user", "assistant", "activity", "assistant", "footer"], items.Select(i => i.GetProperty("kind").GetString()));
        Assert.Equal("Draw the plot", items[0].GetProperty("text").GetString());
        Assert.False(items[1].GetProperty("streaming").GetBoolean());
        Assert.Equal("completed", items[4].GetProperty("outcome").GetString());

        var rows = items[2].GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal(5, rows.Count);
        Assert.Equal("Read the drawing info", rows[0].GetProperty("title").GetString());
        var commands = rows[2];
        Assert.Equal("commands", commands.GetProperty("kind").GetString());
        Assert.Equal("Plot and outer walls", commands.GetProperty("title").GetString());
        // Steps come from the plug-in's tool sink in Revit (not from the fake backend's events).
        Assert.Equal(JsonValueKind.Array, commands.GetProperty("steps").ValueKind);
        Assert.All(rows, r => Assert.Equal(JsonValueKind.String, r.GetProperty("id").ValueKind));
        Assert.Equal("Looked at the drawing", rows[3].GetProperty("title").GetString());

        // The sent text was cleared by the view model: the page gets the empty box with a new version.
        Assert.Equal(string.Empty, chat.GetProperty("composer").GetProperty("text").GetString());
        Assert.True(chat.GetProperty("composer").GetProperty("textVersion").GetInt32() > 0);
        shell.Dispose();
    });

    [Fact]
    public void Row_and_group_commands_expand_what_the_page_asks_for() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        backend.Script.AddRange(PaneRenderTests.DraftingScript());
        var (bridge, channel, _, shell) = Create(backend);
        Ready(bridge);
        bridge.OnMessage("""{"cmd":"send","text":"Draw it"}""");
        await Sta.WaitUntil(() => !shell.SelectedTab.IsBusy && shell.SelectedTab.Items.OfType<TurnFooterItem>().Any(), "the turn to finish");
        bridge.Flush();

        var group = channel.LastSnapshot().GetProperty("chat").GetProperty("items").EnumerateArray().First(i => i.GetProperty("kind").GetString() == "activity");
        var groupId = group.GetProperty("id").GetString();
        var row = group.GetProperty("rows")[2];
        Assert.False(row.GetProperty("expanded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("detailsText").ValueKind);

        Run(bridge, new { cmd = "row", itemId = groupId, rowId = row.GetProperty("id").GetString(), action = "toggle" });
        var expanded = channel.LastSnapshot().GetProperty("chat").GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("kind").GetString() == "activity").GetProperty("rows")[2];
        Assert.True(expanded.GetProperty("expanded").GetBoolean());
        Assert.Equal(JsonValueKind.String, expanded.GetProperty("detailsText").ValueKind);

        var wasExpanded = group.GetProperty("expanded").GetBoolean();
        Run(bridge, new { cmd = "item", itemId = groupId, action = "toggle" });
        Assert.NotEqual(wasExpanded, shell.SelectedTab.Items.OfType<ActivityGroupItem>().Single().IsExpanded);
        shell.Dispose();
    });

    [Fact]
    public void Approval_card_is_answered_from_the_page() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var (bridge, channel, _, shell) = Create(backend);
        Ready(bridge);
        var request = new ApprovalRequest
        {
            ToolName = "run_commands:Save the drawing (QSAVE)",
            ToolTitle = "Save the drawing (QSAVE)",
            Summary = "QSAVE writes the drawing to disk.",
            Risk = ToolRisk.Destructive,
        };

        var pending = backend.Ui!.RequestApprovalAsync(request, CancellationToken.None);
        bridge.Flush();
        var card = channel.LastSnapshot().GetProperty("chat").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "approval");
        Assert.True(card.GetProperty("destructive").GetBoolean());
        Assert.False(card.GetProperty("showAlways").GetBoolean());
        Assert.False(card.GetProperty("resolved").GetBoolean());
        Assert.Equal("Save the drawing (QSAVE)", card.GetProperty("toolTitle").GetString());

        Run(bridge, new { cmd = "item", itemId = card.GetProperty("id").GetString(), action = "approve" });
        Assert.Equal(ApprovalDecision.Approve, await pending);
        var resolved = channel.LastSnapshot().GetProperty("chat").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("kind").GetString() == "approval");
        Assert.True(resolved.GetProperty("resolved").GetBoolean());
        shell.Dispose();
    });

    [Fact]
    public void Typed_text_does_not_bump_the_version_but_host_changes_do() => Sta.Run(async () =>
    {
        var (bridge, channel, _, shell) = Create(FakeBackend.Create());
        Ready(bridge);

        Run(bridge, new { cmd = "composer.text", text = "Draw a" });
        Assert.Equal("Draw a", shell.SelectedTab.ComposerText);
        var composer = channel.LastSnapshot().GetProperty("chat").GetProperty("composer");
        Assert.Equal(0, composer.GetProperty("textVersion").GetInt32());
        Assert.True(composer.GetProperty("canSend").GetBoolean());

        // A quick prompt puts its text in the message box: the page must take it.
        var prompt = shell.SelectedTab.QuickPrompts;
        Assert.Null(prompt); // no quick prompts in this shell: use an example instead
        shell.SelectedTab.UseExampleCommand.Execute("Add dimensions to the plan");
        bridge.Flush();
        composer = channel.LastSnapshot().GetProperty("chat").GetProperty("composer");
        Assert.Equal("Add dimensions to the plan", composer.GetProperty("text").GetString());
        Assert.Equal(1, composer.GetProperty("textVersion").GetInt32());
        await Task.CompletedTask;
        shell.Dispose();
    });

    [Fact]
    public void Settings_pace_provider_and_model_commands_change_the_view_models() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        var (bridge, channel, _, shell) = Create(backend);
        Ready(bridge);
        var tab = shell.SelectedTab;

        Run(bridge, new { cmd = "setting", key = "approvalMode", value = "never" });
        Assert.True(tab.IsAutoApprove);
        Run(bridge, new { cmd = "pace", pace = "fast" });
        Assert.True(tab.IsFastPace);
        Assert.Equal("fast", channel.LastSnapshot().GetProperty("chat").GetProperty("composer").GetProperty("pace").GetString());
        Run(bridge, new { cmd = "pace", pace = "watch" });
        Assert.True(tab.IsWatchPace);
        Assert.Equal("watch", channel.LastSnapshot().GetProperty("chat").GetProperty("composer").GetProperty("pace").GetString());
        Assert.Equal("never", channel.LastSnapshot().GetProperty("chat").GetProperty("settings").GetProperty("approvalMode").GetString());

        var models = channel.LastSnapshot().GetProperty("chat").GetProperty("models").EnumerateArray().ToList();
        Assert.True(models.Count > 1);
        var last = models[^1].GetProperty("id").GetString()!;
        Run(bridge, new { cmd = "model.select", modelId = last });
        Assert.Equal(last, tab.SelectedModel?.Id ?? string.Empty);
        Assert.Equal(last, channel.LastSnapshot().GetProperty("chat").GetProperty("selectedModelId").GetString());

        Run(bridge, new { cmd = "provider.signIn", providerId = "Codex" });
        Assert.Equal([ProviderId.Codex], backend.SignIns);

        // Unknown and malformed commands are ignored.
        Run(bridge, new { cmd = "no.such.command" });
        bridge.OnMessage("not json");
        await Sta.Settle();
        shell.Dispose();
    });

    [Fact]
    public void Busy_send_goes_to_the_queue_and_queue_commands_work() => Sta.Run(async () =>
    {
        var backend = FakeBackend.Create();
        backend.HoldOpen = true;
        var (bridge, channel, _, shell) = Create(backend);
        Ready(bridge);
        var tab = shell.SelectedTab;

        Run(bridge, new { cmd = "send", text = "Draw the plan" });
        await Sta.WaitUntil(() => tab.IsBusy, "the turn to start");
        Run(bridge, new { cmd = "send", text = "Then add dimensions" });
        Assert.Single(tab.Queue);
        var queue = channel.LastSnapshot().GetProperty("chat").GetProperty("composer").GetProperty("queue");
        var queued = Assert.Single(queue.GetProperty("items").EnumerateArray());
        Assert.Equal("working", channel.LastSnapshot().GetProperty("tabs")[0].GetProperty("state").GetString());

        Run(bridge, new { cmd = "queue", action = "remove", id = queued.GetProperty("id").GetString() });
        Assert.Empty(tab.Queue);

        Run(bridge, new { cmd = "stop" });
        backend.Release();
        await Sta.WaitUntil(() => !tab.IsBusy, "the turn to stop");
        shell.Dispose();
    });

    [Fact]
    public void Close_button_asks_the_host_to_hide_the_palette() => Sta.Run(() =>
    {
        var panelSettings = new PanelSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".json"));
        var settings = new CopilotSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + "-settings.json"));
        using var shell = new CopilotPanelViewModel(
            new SingleSessionHub(FakeBackend.Create()),
            session => new ChatViewModel(session, Dispatcher.CurrentDispatcher, null, panelSettings, settings),
            canCreateTabs: false);
        var closed = 0;
        var bridge = new WebPanelBridge(shell, layout: null, Dispatcher.CurrentDispatcher, new FakeChannel(), () => true, new WebPanelMedia(), closePanel: () => closed++);
        Ready(bridge);

        Run(bridge, new { cmd = "panel.close" });
        Assert.Equal(1, closed);

        // Without a host action (tests, WPF fallback) the command is ignored.
        var (plain, _, _, plainShell) = Create(FakeBackend.Create());
        Ready(plain);
        Run(plain, new { cmd = "panel.close" });
        plainShell.Dispose();
        return Task.CompletedTask;
    });

    private static void Ready(WebPanelBridge bridge) => Run(bridge, new { cmd = "ready", v = 1 });

    private static void Run(WebPanelBridge bridge, object command) =>
        bridge.Run(JsonSerializer.SerializeToElement(command));

    private (WebPanelBridge Bridge, FakeChannel Channel, WebPanelMedia Media, CopilotPanelViewModel Shell) Create(FakeBackend backend)
    {
        var panelSettings = new PanelSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + ".json"));
        var settings = new CopilotSettingsStore(Path.Combine(_temp, Guid.NewGuid().ToString("N") + "-settings.json"));
        var shell = new CopilotPanelViewModel(
            new SingleSessionHub(backend),
            session => new ChatViewModel(session, Dispatcher.CurrentDispatcher, null, panelSettings, settings),
            canCreateTabs: false);
        var channel = new FakeChannel();
        var media = new WebPanelMedia();
        var bridge = new WebPanelBridge(shell, layout: null, Dispatcher.CurrentDispatcher, channel, () => true, media);
        return (bridge, channel, media, shell);
    }

    private sealed class FakeChannel : IWebPanelChannel
    {
        public List<string> Messages { get; } = [];

        public void PostJson(string json) => Messages.Add(json);

        public JsonElement LastSnapshot()
        {
            for (var i = Messages.Count - 1; i >= 0; i--)
            {
                using var document = JsonDocument.Parse(Messages[i]);
                if (document.RootElement.GetProperty("type").GetString() == "snapshot")
                {
                    return document.RootElement.GetProperty("snapshot").Clone();
                }
            }

            throw new InvalidOperationException("No snapshot was posted.");
        }
    }
}
