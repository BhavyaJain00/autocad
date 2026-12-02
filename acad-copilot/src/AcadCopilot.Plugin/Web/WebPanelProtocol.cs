using System.Text.Json;
using System.Text.Json.Serialization;

namespace AcadCopilot.Plugin.Web;

/*
  Snapshot the web panel renders (web-panel/src/lib/host/protocol.ts, HostSnapshot). Serialized camelCase; keep both files
  in step. Items are typed object so System.Text.Json writes each record's own properties (a "kind" discriminator each).
  The records are documented field by field in protocol.ts, so CS1591 is off for this file.
*/
#pragma warning disable CS1591

/// <summary>JSON settings of the web panel messages.</summary>
public static class WebPanelJson
{
    /// <summary>Protocol version both sides check.</summary>
    public const int Version = 1;

    /// <summary>camelCase, nulls written (the page expects every field).</summary>
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    };
}

public sealed record WebSnapshot(
    int V,
    string Theme,
    string Product,
    IReadOnlyList<WebTab> Tabs,
    string SelectedTabId,
    bool CanAddTab,
    string NewTabToolTip,
    string RunningText,
    WebPendingClose? PendingClose,
    WebLearning? Learning,
    WebLayout Layout,
    WebQuickAsk? QuickAsk,
    WebQuickPrompts? QuickPrompts,
    WebChat Chat);

public sealed record WebTab(string Id, string Title, string DrawingTitle, bool IsDrawingClosed, string State, string? StatusText, string ToolTip);

public sealed record WebPendingClose(string TabId, string Text);

public sealed record WebLearning(
    string State,
    bool Saving,
    bool ConfirmingDiscard,
    string Headline,
    string Counters,
    string DiscardQuestion,
    string StartToolTip);

public sealed record WebLayout(bool CanFocus, bool IsFocusMode, string FocusToolTip, bool FocusOnOpen, bool FollowAiDrawing);

public sealed record WebQuickAsk(bool ShowButton, string Shortcut);

public sealed record WebQuickPrompt(string Id, string Title, string Text, bool BuiltIn);

public sealed record WebQuickPrompts(IReadOnlyList<WebQuickPrompt> BuiltIns, IReadOnlyList<WebQuickPrompt> Saved);

public sealed record WebProvider(
    string Id,
    string Name,
    string State,
    string StatusText,
    string DetailText,
    string ToolTip,
    bool CanSignIn,
    bool Usable);

public sealed record WebModel(string Id, string Label);

public sealed record WebActivityLine(string Text, string Elapsed);

public sealed record WebNotice(string Text, bool IsError);

public sealed record WebChat(
    string Id,
    string Title,
    string DrawingTitle,
    bool IsDrawingClosed,
    IReadOnlyList<WebProvider> Providers,
    string SelectedProviderId,
    IReadOnlyList<WebModel> Models,
    string SelectedModelId,
    bool Busy,
    WebActivityLine? Activity,
    WebPlan? PinnedPlan,
    IReadOnlyList<object> Items,
    bool ShowSetup,
    bool ShowWelcome,
    IReadOnlyList<string> ExamplePrompts,
    WebNotice? Notice,
    WebComposer Composer,
    WebChatSettings Settings,
    bool HasKnowledgeFolder);

public sealed record WebComposer(
    string Text,
    int TextVersion,
    string Placeholder,
    IReadOnlyList<WebAttachment> Attachments,
    bool CanAttach,
    bool CanSend,
    bool CanAddToQueue,
    bool CanPickPoint,
    bool IsPickingPoint,
    WebPick? Pick,
    WebSelection? Selection,
    WebQueue? Queue,
    WebVoice? Voice,
    bool WebResearch,
    string WebResearchToolTip,
    string Pace);

public sealed record WebAttachment(string Id, string Name, string Kind, string? PreviewUrl);

public sealed record WebPick(string Text, string Hint);

public sealed record WebSelection(string Text, string ToolTip);

public sealed record WebQueueItem(string Id, string Title, string ToolTip);

public sealed record WebQueue(string Header, bool Paused, string StatusText, IReadOnlyList<WebQueueItem> Items);

public sealed record WebVoiceProblem(string Text, bool IsError, bool HasSettings);

public sealed record WebVoice(string State, string StatusText, string MicToolTip, string? EngineNotice, WebVoiceProblem? Problem);

public sealed record WebVoiceLanguage(string Id, string Label);

public sealed record WebChatSettings(
    string ApprovalMode,
    bool HasFeatures,
    bool AutoSwitchProvider,
    bool AskBeforeDrawing,
    bool AutoReview,
    bool TutorMode,
    bool WebResearch,
    bool HasVoice,
    bool VoiceAutoSend,
    string VoiceLanguage,
    IReadOnlyList<WebVoiceLanguage> VoiceLanguages,
    string ProviderOrderText);

public sealed record WebPlanTask(int Number, string Title, string Status);

public sealed record WebPlan(string? Title, string Header, int Done, int Total, string? Current, bool Expanded, IReadOnlyList<WebPlanTask> Tasks);

public sealed record WebCommandStep(int Number, string Text, string? Note, string State, string? Problem, string? AutoFixed, string ToolTip);

public sealed record WebActivityRow(
    string Id,
    string Name,
    string Kind,
    string Title,
    string Subtitle,
    string? StepCountText,
    string State,
    string? ResultSummary,
    bool ShowResultLine,
    string? Error,
    string Duration,
    string? Outcome,
    IReadOnlyList<string> Warnings,
    string? Picture,
    string? CheckpointText,
    string? ExportFileName,
    bool HasDetails,
    bool Expanded,
    string? DetailsText,
    IReadOnlyList<WebCommandStep> Steps,
    bool HasHiddenSteps,
    string MoreStepsText,
    bool ShowAllSteps);

public sealed record WebQuestionOption(string Label, string? Description, bool Recommended, bool Selected);

public sealed record WebQuestion(
    string? Header,
    string Question,
    bool MultiSelect,
    bool AllowCustom,
    bool OtherSelected,
    string CustomText,
    string AnswerText,
    IReadOnlyList<WebQuestionOption> Options);

public sealed record WebReviewFinding(bool Major, string Text);

// Conversation items (HostItem). "Kind" first so the page can switch on it.
public sealed record WebUserItem(string Kind, string Id, string Text, IReadOnlyList<string> Attachments, string? SelectionNote, bool FromQueue);

public sealed record WebAssistantItem(string Kind, string Id, string Text, bool Streaming);

public sealed record WebActivityItem(string Kind, string Id, bool Expanded, string CountText, bool Running, bool Failed, IReadOnlyList<WebActivityRow> Rows);

public sealed record WebPlanItem(string Kind, string Id, WebPlan Plan);

public sealed record WebQuestionItem(string Kind, string Id, string Title, bool Answered, bool Skipped, bool ShowSubmit, IReadOnlyList<WebQuestion> Questions);

public sealed record WebApprovalItem(
    string Kind,
    string Id,
    string ToolTitle,
    string ToolName,
    string Summary,
    bool Destructive,
    bool ShowAlways,
    string? ArgumentsText,
    bool ShowDetails,
    bool Resolved,
    bool Rejected,
    string DecisionText);

public sealed record WebErrorItem(string Kind, string Id, string Title, string Message, bool ShowSignIn, string SignInText);

public sealed record WebFooterItem(string Kind, string Id, string Text, string Outcome);

public sealed record WebSwitchItem(string Kind, string Id, string Message, string? Detail);

public sealed record WebReviewItem(
    string Kind,
    string Id,
    string Title,
    string Summary,
    string CountText,
    bool Clean,
    IReadOnlyList<WebReviewFinding> Findings,
    bool FixRequested,
    string FixButtonText);

public sealed record WebResumeItem(
    string Kind,
    string Id,
    string Title,
    string Subtitle,
    string Summary,
    string ProgressText,
    IReadOnlyList<string> RemainingTasks,
    bool Open,
    string? Outcome);
