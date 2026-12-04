using System.Text.Json;
using AcadCopilot.Core.Diagnostics;
using AcadCopilot.Plugin.QuickAsk;
using AcadCopilot.Plugin.ViewModels;

namespace AcadCopilot.Plugin.Web;

/// <summary>
/// Runs the web panel's commands (web-panel/src/lib/host/protocol.ts, HostCommand) on the panel's view models, through the
/// same commands and properties the WPF panel binds to. Call on the UI thread.
/// </summary>
public sealed class WebPanelCommandHandler(
    CopilotPanelViewModel shell,
    FocusLayoutViewModel? layout,
    WebPanelSnapshotBuilder builder,
    QuickAskOptions? quickAsk = null)
{
    /// <summary>Short message for the page ("toast"): text, is error.</summary>
    public Action<string, bool>? Toast { get; init; }

    /// <summary>Opens an http(s) link in the user's browser.</summary>
    public Action<Uri>? OpenUrl { get; init; }

    /// <summary>Hides the palette (the page's × button: the palette has no title bar of its own).</summary>
    public Action? ClosePanel { get; init; }

    private ChatViewModel Tab => shell.SelectedTab;

    /// <summary>Runs <paramref name="command"/>; <paramref name="files"/> are the paths of dropped files (attach.files).</summary>
    /// <returns>False for an unknown or malformed command.</returns>
    public bool Handle(JsonElement command, IReadOnlyList<string>? files = null)
    {
        if (command.ValueKind != JsonValueKind.Object || Str(command, "cmd") is not { } name)
        {
            return false;
        }

        var tab = Tab;
        switch (name)
        {
            case "ready":
                return true;

            case "tab.select":
                return With(FindTab(Str(command, "tabId")), shell.SelectTab);
            case "tab.new":
                Run(shell.NewTabCommand);
                return true;
            case "tab.close":
                return With(FindTab(Str(command, "tabId")), shell.RequestClose);
            case "tab.confirmClose":
                shell.ConfirmClose();
                return true;
            case "tab.cancelClose":
                Run(shell.CancelCloseCommand);
                return true;

            case "composer.text":
                var typed = Str(command, "text") ?? string.Empty;
                builder.NoteComposerFromPage(tab, typed);
                tab.ComposerText = typed;
                return true;
            case "send":
                return Send(tab, Str(command, "text"), queue: false);
            case "queue.add":
                return Send(tab, Str(command, "text"), queue: true);
            case "stop":
                Run(tab.StopCommand);
                return true;
            case "newChat":
                Run(tab.NewChatCommand);
                return true;

            case "provider.select":
                return With(FindProvider(tab, Str(command, "providerId")), p => Run(tab.SelectProviderCommand, p));
            case "model.select":
                var modelId = Str(command, "modelId") ?? string.Empty;
                return With(tab.Models.FirstOrDefault(m => (m.Id ?? string.Empty) == modelId), m => tab.SelectedModel = m);
            case "provider.signIn":
                return With(FindProvider(tab, Str(command, "providerId")), p => Run(tab.SignInCommand, p));
            case "provider.refresh":
                Run(tab.RefreshStatusCommand);
                return true;

            case "attach.pick":
                Run(tab.AttachCommand);
                return true;
            case "attach.files":
                if (files is { Count: > 0 })
                {
                    tab.AddAttachments(files);
                }

                return true;
            case "attach.remove":
                var path = Str(command, "id");
                return With(tab.Attachments.FirstOrDefault(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)), a => Run(tab.RemoveAttachmentCommand, a));

            case "pace":
                if (Str(command, "pace") == "watch")
                {
                    tab.IsWatchPace = true;
                }
                else
                {
                    tab.IsFastPace = true;
                }

                return true;
            case "setting":
                return Setting(tab, Str(command, "key"), command.TryGetProperty("value", out var value) ? value : default);
            case "notice.dismiss":
                Run(tab.DismissNoticeCommand);
                return true;

            case "item":
                return Item(tab, command);
            case "row":
                return Row(tab, command);
            case "pinnedPlan.toggle":
                Run(tab.Plan.ToggleCommand);
                return true;

            case "queue":
                return Queue(tab, Str(command, "action"), Str(command, "id"));

            case "quickPrompt.use":
                return With(FindPrompt(tab, Str(command, "id")), tab.UseQuickPrompt);
            case "quickPrompt.save":
                return SavePrompt(tab, Str(command, "id"), Str(command, "title") ?? string.Empty, Str(command, "text") ?? string.Empty);
            case "quickPrompt.delete":
                return With(FindPrompt(tab, Str(command, "id")), p => tab.QuickPrompts?.Delete(p));

            case "point.pick":
                Run(tab.PickPointCommand);
                return true;
            case "point.cancel":
                Run(tab.CancelPickCommand);
                return true;
            case "selection.dismiss":
                Run(tab.DismissSelectionCommand);
                return true;

            case "voice.toggle":
                Run(tab.Voice?.ToggleCommand);
                return true;
            case "voice.dismissProblem":
                Run(tab.Voice?.DismissProblemCommand);
                return true;
            case "voice.openSettings":
                Run(tab.Voice?.OpenProblemSettingsCommand);
                return true;

            case "learning":
                return Learning(Str(command, "action"));
            case "learnStyle":
                Run(tab.LearnStyleCommand);
                return true;
            case "secondOpinion":
                Run(tab.SecondOpinionCommand);
                return true;
            case "openKnowledgeFolder":
                Run(tab.OpenKnowledgeFolderCommand);
                return true;
            case "focus.toggle":
                Run(layout?.ToggleFocusCommand);
                return true;
            case "quickAsk.resetShortcut":
                Run(tab.ResetQuickAskShortcutCommand);
                return true;
            case "openUrl":
                if (Uri.TryCreate(Str(command, "url"), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    OpenUrl?.Invoke(uri);
                    return true;
                }

                return false;

            case "panel.close":
                if (ClosePanel is null)
                {
                    return false;
                }

                ClosePanel();
                return true;

            default:
                CopilotLog.Warn($"Web panel: unknown command '{name}'.");
                return false;
        }
    }

    private bool Send(ChatViewModel tab, string? text, bool queue)
    {
        text ??= string.Empty;
        if (string.IsNullOrWhiteSpace(text) && tab.Attachments.Count == 0)
        {
            return false;
        }

        // Known = the sent text, so the box the view model empties after sending reaches the page as a new version.
        builder.NoteComposerFromPage(tab, text);
        tab.ComposerText = text;
        if (queue || tab.IsBusy)
        {
            if (!tab.AddToQueue())
            {
                Toast?.Invoke("The queue is full: wait for a request to finish first.", true);
            }

            return true;
        }

        Run(tab.SendCommand);
        return true;
    }

    private bool Setting(ChatViewModel tab, string? key, JsonElement value)
    {
        bool Flag() => value.ValueKind == JsonValueKind.True;
        string Text() => value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

        switch (key)
        {
            case "approvalMode":
                tab.ApprovalMode = Text() == "never" ? ApprovalMode.AutoApprove : ApprovalMode.AskDestructive;
                return true;
            case "autoSwitchProvider":
                tab.AutoSwitchProvider = Flag();
                return true;
            case "askBeforeDrawing":
                tab.AskBeforeDrawing = Flag();
                return true;
            case "autoReview":
                tab.AutoReview = Flag();
                return true;
            case "tutorMode":
                tab.TutorMode = Flag();
                return true;
            case "webResearch":
                tab.WebResearch = Flag();
                return true;
            case "voiceAutoSend":
                tab.VoiceAutoSend = Flag();
                return true;
            case "voiceLanguage":
                var tag = Text();
                return With(tab.VoiceLanguageChoices.FirstOrDefault(c => (c.Tag ?? string.Empty) == tag), c => tab.SelectedVoiceLanguage = c);
            case "focusOnOpen":
                if (layout is not null)
                {
                    layout.FocusModeOnOpen = Flag();
                }

                return layout is not null;
            case "followAiDrawing":
                if (layout is not null)
                {
                    layout.FollowAiDrawing = Flag();
                }

                return layout is not null;
            case "quickAskButton":
                if (quickAsk is not null)
                {
                    quickAsk.ShowButton = Flag();
                }

                return quickAsk is not null;
            default:
                return false;
        }
    }

    private bool Item(ChatViewModel tab, JsonElement command)
    {
        var id = Str(command, "itemId");
        var item = tab.Items.FirstOrDefault(i => builder.Ids.IdOf(i) == id);
        var action = Str(command, "action");
        var q = Int(command, "question");
        var o = Int(command, "option");
        switch (item, action)
        {
            case (ActivityGroupItem group, "toggle"):
                Run(group.ToggleCommand);
                return true;
            case (PlanCardItem plan, "toggle"):
                Run(plan.Plan.ToggleCommand);
                return true;
            case (ApprovalCardItem approval, "approve"):
                Run(approval.ApproveCommand);
                return true;
            case (ApprovalCardItem approval, "reject"):
                Run(approval.RejectCommand);
                return true;
            case (ApprovalCardItem approval, "always"):
                Run(approval.AlwaysCommand);
                return true;
            case (ApprovalCardItem approval, "toggleDetails"):
                Run(approval.ToggleDetailsCommand);
                return true;
            case (QuestionCardItem card, "choose"):
                return With(At(card.Questions, q), question => With(At(question.Options, o), option => Run(option.SelectCommand)));
            case (QuestionCardItem card, "other"):
                return With(At(card.Questions, q), question => Run(question.OtherCommand));
            case (QuestionCardItem card, "customText"):
                return With(At(card.Questions, q), question => question.CustomText = Str(command, "text") ?? string.Empty);
            case (QuestionCardItem card, "submit"):
                Run(card.SubmitCommand);
                return true;
            case (QuestionCardItem card, "skip"):
                Run(card.SkipCommand);
                return true;
            case (ReviewCardItem review, "fix"):
                Run(review.FixCommand);
                return true;
            case (ResumeCardItem resume, "resume"):
                Run(resume.ResumeCommand);
                return true;
            case (ResumeCardItem resume, "dismiss"):
                Run(resume.DismissCommand);
                return true;
            case (ErrorItem error, "signIn"):
                Run(error.SignInCommand);
                return true;
            default:
                return false;
        }
    }

    private bool Row(ChatViewModel tab, JsonElement command)
    {
        var groupId = Str(command, "itemId");
        var rowId = Str(command, "rowId");
        var group = tab.Items.OfType<ActivityGroupItem>().FirstOrDefault(g => builder.Ids.IdOf(g) == groupId);
        var row = group?.Rows.FirstOrDefault(r => builder.Ids.IdOf(r) == rowId);
        if (row is null)
        {
            return false;
        }

        switch (Str(command, "action"))
        {
            case "toggle":
                Run(row.ToggleCommand);
                return true;
            case "toggleSteps":
                Run(row.ToggleStepsCommand);
                return true;
            case "openExport":
                Run(tab.OpenExportFolderCommand, row.ExportFile);
                return true;
            default:
                return false;
        }
    }

    private bool Queue(ChatViewModel tab, string? action, string? id)
    {
        var request = tab.Queue.FirstOrDefault(r => builder.Ids.IdOf(r) == id);
        switch (action)
        {
            case "remove":
                return With(request, r => Run(tab.RemoveQueuedCommand, r));
            case "up":
                return With(request, r => Run(tab.MoveQueuedUpCommand, r));
            case "down":
                return With(request, r => Run(tab.MoveQueuedDownCommand, r));
            case "pause":
                Run(tab.PauseQueueCommand);
                return true;
            case "resume":
                Run(tab.ResumeQueueCommand);
                return true;
            case "clear":
                Run(tab.ClearQueueCommand);
                return true;
            default:
                return false;
        }
    }

    private bool SavePrompt(ChatViewModel tab, string? id, string title, string text)
    {
        if (tab.QuickPrompts is not { } prompts)
        {
            return false;
        }

        if (id is not null && FindPrompt(tab, id) is { IsUserPrompt: true } existing)
        {
            prompts.BeginEdit(existing);
        }
        else
        {
            prompts.BeginSave(text);
        }

        prompts.EditTitle = title;
        prompts.EditText = text;
        if (!prompts.CommitEdit())
        {
            var error = prompts.EditError ?? "The quick prompt could not be saved.";
            prompts.CancelEdit();
            Toast?.Invoke(error, true);
            return false;
        }

        Toast?.Invoke($"Saved \"{title.Trim()}\" in your quick prompts.", false);
        return true;
    }

    private bool Learning(string? action)
    {
        if (shell.Learning is not { } learning)
        {
            return false;
        }

        var command = action switch
        {
            "start" => learning.StartCommand,
            "pause" => learning.PauseCommand,
            "resume" => learning.ResumeCommand,
            "stopAndLearn" => learning.StopAndLearnCommand,
            "discard" => learning.DiscardCommand,
            "confirmDiscard" => learning.ConfirmDiscardCommand,
            "cancelDiscard" => learning.CancelDiscardCommand,
            _ => null,
        };
        Run(command);
        return command is not null;
    }

    private ChatViewModel? FindTab(string? id) => shell.Tabs.FirstOrDefault(t => builder.Ids.IdOf(t) == id);

    private static ProviderViewModel? FindProvider(ChatViewModel tab, string? id) =>
        tab.Providers.FirstOrDefault(p => string.Equals(p.Id.ToString(), id, StringComparison.OrdinalIgnoreCase));

    private static QuickPromptItem? FindPrompt(ChatViewModel tab, string? id) =>
        tab.QuickPrompts is { } prompts
            ? prompts.BuiltIns.Concat(prompts.Saved).FirstOrDefault(p => p.Id == id)
            : null;

    private static void Run(RelayCommand? command, object? parameter = null)
    {
        if (command?.CanExecute(parameter) == true)
        {
            command.Execute(parameter);
        }
    }

    private static bool With<T>(T? value, Action<T> action)
        where T : class
    {
        if (value is null)
        {
            return false;
        }

        action(value);
        return true;
    }

    private static T? At<T>(IReadOnlyList<T> list, int? index)
        where T : class =>
        index is { } i && i >= 0 && i < list.Count ? list[i] : null;

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i) ? i : null;
}
