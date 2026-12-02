using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using AcadCopilot.Core.Interaction;
using AcadCopilot.Core.Learning;
using AcadCopilot.Core.Tools;
using AcadCopilot.Plugin.QuickAsk;
using AcadCopilot.Plugin.ViewModels;
using AcadCopilot.Plugin.Voice;

namespace AcadCopilot.Plugin.Web;

/// <summary>Stable string ids for view-model objects (tabs, items, rows, queue entries) while they live.</summary>
public sealed class WebIdRegistry
{
    private readonly ConditionalWeakTable<object, string> _ids = new();
    private int _next;

    /// <summary>The id of <paramref name="item"/> ("i12"), made on first use.</summary>
    public string IdOf(object item) => _ids.GetValue(item, _ => "i" + Interlocked.Increment(ref _next).ToString(CultureInfo.InvariantCulture));
}

/// <summary>Pictures and attachment previews the page loads from https://acadcopilot.media/ (see <see cref="WebCopilotPane"/>).</summary>
public sealed class WebPanelMedia
{
    /// <summary>Host name the page requests media from.</summary>
    public const string Host = "acadcopilot.media";

    /// <summary>Largest attachment served as a preview.</summary>
    public const long MaxPreviewBytes = 15L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, ToolImage> _pictures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    /// <summary>URL of a capture_view picture, registered under <paramref name="key"/>.</summary>
    public string PictureUrl(string key, ToolImage image)
    {
        lock (_gate)
        {
            _pictures[key] = image;
        }

        return $"https://{Host}/picture/{key}";
    }

    /// <summary>URL of an attached image file (only attached files are ever served).</summary>
    public string FileUrl(string key, string path)
    {
        lock (_gate)
        {
            _files[key] = path;
        }

        return $"https://{Host}/file/{key}";
    }

    /// <summary>Bytes and MIME type for a media URL path ("/picture/i3"), or null.</summary>
    public (byte[] Bytes, string MimeType)? Resolve(string path)
    {
        var parts = path.Trim('/').Split('/', 2);
        if (parts.Length != 2)
        {
            return null;
        }

        lock (_gate)
        {
            if (parts[0] == "picture" && _pictures.TryGetValue(parts[1], out var image))
            {
                try
                {
                    return (image.GetBytes(), image.MimeType);
                }
                catch (FormatException)
                {
                    return null;
                }
            }

            if (parts[0] == "file" && _files.TryGetValue(parts[1], out var file))
            {
                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists || info.Length > MaxPreviewBytes)
                    {
                        return null;
                    }

                    return (File.ReadAllBytes(file), MimeOf(file));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    private static string MimeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };
}

/// <summary>
/// Builds the <see cref="WebSnapshot"/> the web panel renders from the panel's view models. Pure reads: nothing in the
/// view models changes, except that the composer text version moves on when the host changed the text itself.
/// </summary>
public sealed class WebPanelSnapshotBuilder(WebIdRegistry ids, WebPanelMedia media)
{
    private readonly ConditionalWeakTable<ChatViewModel, ComposerSync> _composer = new();

    /// <summary>Product shown in the header.</summary>
    public string Product { get; init; } = "AutoCAD 2027";

    /// <summary>Id registry shared with the command handler.</summary>
    public WebIdRegistry Ids => ids;

    /// <summary>The page set the message box of <paramref name="tab"/> to <paramref name="text"/> (no version change).</summary>
    public void NoteComposerFromPage(ChatViewModel tab, string text) => _composer.GetOrCreateValue(tab).Known = text;

    /// <summary>The snapshot of <paramref name="shell"/>.</summary>
    public WebSnapshot Build(CopilotPanelViewModel shell, FocusLayoutViewModel? layout, bool dark, QuickAskOptions? quickAsk)
    {
        ArgumentNullException.ThrowIfNull(shell);
        var selected = shell.SelectedTab;
        return new WebSnapshot(
            WebPanelJson.Version,
            dark ? "dark" : "light",
            Product,
            [.. shell.Tabs.Select(Tab)],
            ids.IdOf(selected),
            shell.CanAddTab,
            shell.NewTabToolTip,
            shell.RunningText,
            shell.PendingClose is { } pending ? new WebPendingClose(ids.IdOf(pending), shell.PendingCloseText) : null,
            shell.Learning is { } learning ? Learning(learning) : null,
            layout is null
                ? new WebLayout(false, false, string.Empty, false, false)
                : new WebLayout(layout.CanFocus, layout.IsFocusMode, layout.FocusToolTip, layout.FocusModeOnOpen, layout.FollowAiDrawing),
            quickAsk is null ? null : new WebQuickAsk(quickAsk.ShowButton, quickAsk.ShortcutText),
            selected.QuickPrompts is { } prompts
                ? new WebQuickPrompts([.. prompts.BuiltIns.Select(Prompt)], [.. prompts.Saved.Select(Prompt)])
                : null,
            Chat(selected));
    }

    private WebTab Tab(ChatViewModel tab) => new(
        ids.IdOf(tab),
        tab.Title,
        tab.DrawingTitle,
        tab.IsDrawingClosed,
        tab.TabState switch
        {
            ChatTabState.Working => "working",
            ChatTabState.Waiting => "waiting",
            _ => "idle",
        },
        tab.TabStatusText,
        tab.TabToolTip);

    private static WebLearning Learning(LearningViewModel learning) => new(
        learning.State switch
        {
            RecorderState.Recording => "recording",
            RecorderState.Paused => "paused",
            _ => "off",
        },
        learning.IsSaving,
        learning.IsConfirmingDiscard,
        learning.HeadlineText,
        learning.CountersText,
        learning.DiscardQuestion,
        learning.StartToolTip);

    private static WebQuickPrompt Prompt(QuickPromptItem item) => new(item.Id, item.Title, item.Text, item.IsBuiltIn);

    private WebChat Chat(ChatViewModel tab)
    {
        var selectedModel = tab.SelectedModel;
        return new WebChat(
            ids.IdOf(tab),
            tab.Title,
            tab.DrawingTitle,
            tab.IsDrawingClosed,
            [.. tab.Providers.Select(Provider)],
            tab.SelectedProvider.Id.ToString(),
            [.. tab.Models.Select(m => new WebModel(m.Id ?? string.Empty, m.DisplayName))],
            selectedModel?.Id ?? string.Empty,
            tab.IsBusy,
            tab.ShowActivity ? new WebActivityLine(tab.ActivityText, tab.ActivityElapsed) : null,
            tab.IsPlanPinned ? Plan(tab.Plan) : null,
            [.. tab.Items.Select(Item).OfType<object>()],
            tab.ShowSetup,
            tab.ShowWelcome,
            tab.ExamplePrompts,
            tab.Notice is { } notice ? new WebNotice(notice, tab.NoticeIsError) : null,
            Composer(tab),
            Settings(tab),
            tab.HasKnowledgeDirectory);
    }

    private static WebProvider Provider(ProviderViewModel provider) => new(
        provider.Id.ToString(),
        provider.DisplayName,
        provider.State switch
        {
            ProviderState.Ready => "ready",
            ProviderState.SignedOut => "signed-out",
            ProviderState.NotInstalled => "not-installed",
            _ => "checking",
        },
        provider.StatusText,
        provider.DetailText,
        provider.ToolTip,
        provider.CanSignIn,
        provider.IsUsable);

    private WebComposer Composer(ChatViewModel tab)
    {
        var sync = _composer.GetOrCreateValue(tab);
        if (!string.Equals(sync.Known, tab.ComposerText, StringComparison.Ordinal))
        {
            // Changed by the host (voice, Point, sent, quick prompt): the page takes the new text.
            sync.Known = tab.ComposerText;
            sync.Version++;
        }

        return new WebComposer(
            tab.ComposerText,
            sync.Version,
            tab.ComposerPlaceholder,
            [.. tab.Attachments.Select(Attachment)],
            tab.CanAttach,
            tab.CanSend,
            tab.CanAddToQueue,
            tab.CanPickPoint,
            tab.IsPickingPoint,
            tab.ShowPickBanner ? new WebPick(tab.PickBannerText, tab.PickBannerHint) : null,
            tab.HasSelectionChip ? new WebSelection(tab.SelectionChipText, tab.SelectionChipToolTip) : null,
            tab.HasQueue
                ? new WebQueue(
                    tab.QueueHeader,
                    tab.IsQueuePaused,
                    tab.QueueStatusText,
                    [.. tab.Queue.Select(q => new WebQueueItem(ids.IdOf(q), q.Title, q.ToolTip))])
                : null,
            tab.Voice is { } voice ? Voice(voice) : null,
            tab.WebResearch,
            tab.WebResearchToolTip,
            tab.IsWatchPace ? "watch" : "fast");
    }

    private WebAttachment Attachment(AttachmentViewModel attachment)
    {
        var kind = attachment.IsImage ? "image" : attachment.IsPdf ? "pdf" : "file";
        var preview = attachment.IsImage ? media.FileUrl(ids.IdOf(attachment), attachment.Path) : null;
        return new WebAttachment(attachment.Path, attachment.Name, kind, preview);
    }

    private static WebVoice Voice(VoiceInputViewModel voice) => new(
        voice.State switch
        {
            VoiceState.Starting => "starting",
            VoiceState.Listening => "listening",
            VoiceState.Stopping => "stopping",
            _ => "idle",
        },
        voice.StatusText,
        voice.MicToolTip,
        voice.EngineNotice,
        voice.Problem is { } problem
            ? new WebVoiceProblem(string.IsNullOrWhiteSpace(problem.Detail) ? problem.Title : $"{problem.Title} {problem.Detail}", problem.IsError, problem.SettingsUri is not null)
            : null);

    private static WebChatSettings Settings(ChatViewModel tab) => new(
        tab.ApprovalMode == ApprovalMode.AutoApprove ? "never" : "ask",
        tab.HasFeatures,
        tab.AutoSwitchProvider,
        tab.AskBeforeDrawing,
        tab.AutoReview,
        tab.TutorMode,
        tab.WebResearch,
        tab.HasVoice,
        tab.VoiceAutoSend,
        tab.SelectedVoiceLanguage?.Tag ?? string.Empty,
        [.. tab.VoiceLanguageChoices.Select(c => new WebVoiceLanguage(c.Tag ?? string.Empty, c.DisplayName))],
        tab.ProviderOrderText);

    private static WebPlan Plan(PlanViewModel plan) => new(
        plan.Title,
        plan.Header,
        plan.Done,
        plan.Total,
        plan.CurrentTaskText,
        plan.IsExpanded,
        [.. plan.Tasks.Select(t => new WebPlanTask(t.Number, t.Title, t.Status switch
        {
            PlanTaskStatus.InProgress => "in-progress",
            PlanTaskStatus.Completed => "completed",
            PlanTaskStatus.Failed => "failed",
            PlanTaskStatus.Skipped => "skipped",
            _ => "pending",
        }))]);

    private object? Item(ChatItem item)
    {
        var id = ids.IdOf(item);
        return item switch
        {
            UserMessageItem user => new WebUserItem("user", id, user.Text, user.AttachmentNames, user.SelectionNote, user.FromQueue),
            AssistantMessageItem assistant => new WebAssistantItem("assistant", id, assistant.Text, assistant.IsStreaming),
            ActivityGroupItem group => new WebActivityItem(
                "activity", id, group.IsExpanded, group.CountText, group.HasRunning, group.HasFailures, [.. group.Rows.Select(Row)]),
            PlanCardItem plan => new WebPlanItem("plan", id, Plan(plan.Plan)),
            QuestionCardItem card => new WebQuestionItem(
                "question", id, card.Title, card.IsAnswered, card.IsSkipped, card.ShowSubmit, [.. card.Questions.Select(Question)]),
            ApprovalCardItem approval => new WebApprovalItem(
                "approval",
                id,
                approval.ToolTitle,
                approval.ToolName,
                approval.Summary,
                approval.IsDestructive,
                approval.ShowAlways,
                approval.ArgumentsText,
                approval.ShowDetails,
                approval.IsResolved,
                approval.IsRejected,
                approval.DecisionText),
            ErrorItem error => new WebErrorItem("error", id, error.Title, error.Message, error.ShowSignIn, error.SignInText),
            TurnFooterItem footer => new WebFooterItem("footer", id, footer.Text, footer.Outcome switch
            {
                TurnOutcome.Stopped => "stopped",
                TurnOutcome.Failed => "failed",
                _ => "completed",
            }),
            SwitchNoticeItem notice => new WebSwitchItem("switch", id, notice.Message, notice.Detail),
            ReviewCardItem review => new WebReviewItem(
                "review",
                id,
                review.Title,
                review.Summary,
                review.CountText,
                review.IsClean,
                [.. review.Findings.Select(f => new WebReviewFinding(f.IsMajor, f.Text))],
                review.IsFixRequested,
                review.FixButtonText),
            ResumeCardItem resume => new WebResumeItem(
                "resume",
                id,
                resume.Title,
                resume.Subtitle,
                resume.Summary,
                resume.ProgressText,
                resume.RemainingTasks,
                resume.IsOpen,
                resume.Outcome),
            _ => null,
        };
    }

    private WebActivityRow Row(ToolActivityItem row)
    {
        var id = ids.IdOf(row);
        return new WebActivityRow(
            id,
            row.Name,
            row.Kind switch
            {
                ActivityKind.Commands => "commands",
                ActivityKind.Look => "look",
                _ => "other",
            },
            row.Title,
            row.SubtitleText,
            row.StepCountText,
            row.State switch
            {
                ActivityState.Running => "running",
                ActivityState.Succeeded => "succeeded",
                ActivityState.Failed => "failed",
                _ => "cancelled",
            },
            row.ResultSummary,
            row.ShowResultLine,
            row.Error,
            row.DurationText,
            row.OutcomeText,
            row.Warnings,
            row.PictureImage is { } image ? media.PictureUrl(id, image) : null,
            row.CheckpointText,
            row.HasExportFile ? row.ExportFileName : null,
            row.HasDetails,
            row.IsExpanded,
            row.IsExpanded ? row.DetailsText : null,
            [.. row.VisibleSteps.Select(Step)],
            row.HasHiddenSteps,
            row.MoreStepsText,
            row.ShowAllSteps);
    }

    private static WebCommandStep Step(CommandStepItem step) => new(
        step.Number,
        step.Text,
        step.Note,
        step.State switch
        {
            CommandStepState.Done => "done",
            CommandStepState.Warning => "warning",
            CommandStepState.Failed => "failed",
            CommandStepState.NotRun => "not-run",
            _ => "unknown",
        },
        step.Problem,
        step.AutoFixedText,
        step.ToolTip);

    private static WebQuestion Question(QuestionViewModel question) => new(
        question.Header,
        question.Question,
        question.MultiSelect,
        question.AllowCustom,
        question.IsOtherSelected,
        question.CustomText,
        question.AnswerText,
        [.. question.Options.Select(o => new WebQuestionOption(o.Label, o.Description, o.Recommended, o.IsSelected))]);

    private sealed class ComposerSync
    {
        public string Known { get; set; } = string.Empty;

        public int Version { get; set; }
    }
}
