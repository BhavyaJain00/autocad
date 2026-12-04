using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Learning;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Interaction;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.Tools.Inspect;

namespace RevitCopilot.Plugin.Learning;

/// <summary>
/// "Learn from me" in Revit: records the user's own manual work while the user lets it (Start learning in the panel) into
/// a <see cref="UserRecording"/>, saved as knowledge\recordings\*.md by <see cref="RecordingMarkdown"/> exactly like the
/// AutoCAD recorder. Revit has no command events, so one committed transaction (one Undo-list entry) is one recorded
/// "command": its name is the transaction name ("Wall", "Place Door", "Move"; undo / redo by the user as "Undo ...",
/// "Redo ..."), its "layer" is the active view's level, and its objects are the elements the transaction added, modified
/// or deleted (<see cref="RevisionTracker.Changed"/>, from Application.DocumentChanged), described with
/// <see cref="ElementSummary"/>: category, level, "Family: Type" and key sizes with feet-inches, plus the element id.
/// <para>
/// Ignored: everything the copilot does (transactions named "AI Copilot: ...", and any change while
/// <see cref="CopilotActivity.Shared"/> is active), rolled-back transactions, and noise elements (views, sketch planes,
/// sketches and sketch lines, internal and analytical elements; types only when created). Deleted elements are described
/// from what the recorder saw earlier (or the selection chip's description), since Revit only reports their ids.
/// No style analysis (the local style analyzer reads AutoCAD drawings): StopAndSave only saves the recording.
/// </para>
/// Handlers run on Revit's main thread, never throw and are attached only while a recording exists.
/// Compile-verified only: nothing here has run inside Revit yet.
/// </summary>
public sealed class RevitActionRecorder : IUserActionRecorder, IDisposable
{
    /// <summary>Most element descriptions remembered for describing later deletions.</summary>
    private const int MaxKnown = 20_000;

    /// <summary>Longest recorded command name.</summary>
    private const int MaxCommandName = 80;

    private readonly RevitDispatcher _dispatcher;
    private readonly RevisionTracker _revisions;
    private readonly KnowledgeStore _knowledge;
    private readonly CopilotActivity _copilot;
    private readonly Dictionary<(string Drawing, long Id), RecordedObject> _known = new();
    private UserRecording? _recording;
    private bool _hooked;
    private bool _disposed;

    /// <summary>Creates the recorder (idle: nothing is attached until <see cref="Start"/>).</summary>
    /// <param name="dispatcher">Revit's main-thread dispatcher.</param>
    /// <param name="revisions">The model change events.</param>
    /// <param name="knowledge">The knowledge folder (recordings go to its recordings\ folder).</param>
    /// <param name="copilot">The copilot's activity flag (default <see cref="CopilotActivity.Shared"/>).</param>
    public RevitActionRecorder(RevitDispatcher dispatcher, RevisionTracker revisions, KnowledgeStore knowledge, CopilotActivity? copilot = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _revisions = revisions ?? throw new ArgumentNullException(nameof(revisions));
        _knowledge = knowledge ?? throw new ArgumentNullException(nameof(knowledge));
        _copilot = copilot ?? CopilotActivity.Shared;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public RecorderState State => _recording?.State ?? RecorderState.Off;

    /// <inheritdoc />
    public int ActionCount => _recording?.ActionCount ?? 0;

    /// <inheritdoc />
    public TimeSpan Elapsed => _recording?.Elapsed ?? TimeSpan.Zero;

    /// <inheritdoc />
    public string? Start()
    {
        if (_disposed)
        {
            return "Revit is closing.";
        }

        if (!_dispatcher.IsMainThread)
        {
            return "Learning can only be started from the panel.";
        }

        if (_recording is { State: not RecorderState.Off })
        {
            return null;
        }

        // Called from a panel click, outside an API context: reading ActiveUIDocument there usually works but is not
        // guaranteed, so fall back to the model of the last activated view (tracked inside Revit's ViewActivated event).
        DrawingRef? active;
        try
        {
            active = DrawingDirectory.Active();
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
        {
            active = RevitDrawingInteraction.Current?.LastActiveDrawing;
            CopilotLog.Warn($"Learn from me: the active model could not be read{(active is null ? string.Empty : $"; using '{active.Title}', the model of the last activated view")}", ex);
        }

        if (active is null)
        {
            return "Open a model in Revit first, then start learning.";
        }

        var recording = new UserRecording();
        try
        {
            _recording = recording;
            _known.Clear();
            recording.DrawingSwitched(active.Title, byCopilot: false);
            if (!_hooked)
            {
                _revisions.Changed += OnModelChanged;
                _hooked = true;
            }

            CopilotLog.Info($"Learn from me: recording started in {active.Title} by the user.");
        }
        catch (Exception ex)
        {
            CopilotLog.Error("Learn from me: could not start recording", ex);
            Unhook();
            _recording = null;
            return "Could not start learning: " + ex.Message;
        }

        RaiseChanged();
        return null;
    }

    /// <inheritdoc />
    public void Pause()
    {
        _recording?.Pause();
        RaiseChanged();
    }

    /// <inheritdoc />
    public void Resume()
    {
        _recording?.Resume();
        RaiseChanged();
    }

    /// <inheritdoc />
    public async Task<RecordingOutcome> StopAndSaveAsync(CancellationToken cancellationToken = default)
    {
        if (_recording is not { } recording || recording.State == RecorderState.Off)
        {
            return new RecordingOutcome(null, 0, null, "Learning is not on.");
        }

        recording.Stop();
        Unhook();
        _known.Clear();
        RaiseChanged();
        CopilotLog.Info($"Learn from me: recording stopped ({recording.ActionCount} actions, {recording.TotalCreated} elements created).");

        if (recording.ActionCount == 0)
        {
            _recording = null;
            RaiseChanged();
            return new RecordingOutcome(null, 0, null, "Nothing was recorded: you made no changes in Revit while learning was on.");
        }

        string? path = null;
        string? problem = null;
        try
        {
            var markdown = RecordingMarkdown.Write(recording);
            var library = new RecordingLibrary(_knowledge.Directory);
            path = await Task.Run(() => library.Save(recording.Started, recording.Drawings.FirstOrDefault(), markdown), cancellationToken).ConfigureAwait(true);
            CopilotLog.Info("Learn from me: saved " + path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CopilotLog.Error("Learn from me: could not save the recording", ex);
            problem = "Could not save the recording in " + _knowledge.Directory + ": " + ex.Message;
        }

        var actions = recording.ActionCount;
        _recording = null;
        RaiseChanged();
        return new RecordingOutcome(path, actions, null, problem);
    }

    /// <inheritdoc />
    public void Discard()
    {
        if (_recording is null)
        {
            return;
        }

        var actions = _recording.ActionCount;
        _recording.Stop();
        Unhook();
        _known.Clear();
        _recording = null;
        CopilotLog.Info($"Learn from me: recording discarded by the user ({actions} actions, nothing saved).");
        RaiseChanged();
    }

    /// <summary>Detaches the handler (Revit is closing).</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _recording?.Stop();
        Unhook();
    }

    // "Wall", "Place Door + Tag", "Undo Wall".
    private static string CommandName(ModelChange change)
    {
        var names = change.TransactionNames
            .Select(n => (n ?? string.Empty).Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var name = names.Count == 0 ? "Change" : string.Join(" + ", names.Take(3)) + (names.Count > 3 ? " + ..." : string.Empty);
        name = change.Operation switch
        {
            UndoOperation.TransactionUndone => "Undo " + name,
            UndoOperation.TransactionRedone => "Redo " + name,
            _ => name,
        };
        return name.Length > MaxCommandName ? name[..MaxCommandName].TrimEnd() + "..." : name;
    }

    // Elements worth a line: model and annotation elements the user placed or changed (not views, sketches, internals).
    private static bool IsRecordable(Element element, ObjectChange change)
    {
        if (element is View or SketchPlane or Sketch)
        {
            return false;
        }

        if (element is ElementType)
        {
            // A new type ("Duplicate..." in Type Properties) is part of the user's way of working; type edits are not
            // reported reliably enough to be worth the noise.
            return change == ObjectChange.Created;
        }

        try
        {
            if (element.Category is not { } category || category.CategoryType is not (CategoryType.Model or CategoryType.Annotation))
            {
                return false;
            }

            return category.BuiltInCategory is not (BuiltInCategory.OST_SketchLines or BuiltInCategory.OST_WeakDims or
                BuiltInCategory.OST_IOSSketchGrid or BuiltInCategory.OST_Cameras or BuiltInCategory.OST_Viewers);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return false;
        }
    }

    // "id 312456, Basic Wall: Brick 9", 20'-0" long, 9" thick, 10'-0" high, from (0'-0", 0'-0") to (20'-0", 0'-0")".
    private static RecordedObject Describe(Element element, ObjectChange change)
    {
        var summary = ElementSummary.Summarize(element);
        var text = ElementSummary.OneLine(summary, withLocation: true);
        if (text.Length == 0)
        {
            text = ElementSummary.TypeLabel(element) ?? string.Empty;
        }

        var id = "id " + RevitIds.Text(element.Id);
        var level = ElementSummary.LevelOf(element)?.Name;
        return new RecordedObject(change, InspectCategories.NameOf(element), string.IsNullOrWhiteSpace(level) ? "no level" : level, text.Length == 0 ? id : id + ", " + text);
    }

    // The selection chip's descriptions of the elements selected in 'drawing' (the user usually selects, then deletes).
    private static Dictionary<long, RecordedObject> SelectionDescriptions(string drawing)
    {
        var result = new Dictionary<long, RecordedObject>();

        // The last non-empty selection too: Revit may report the cleared selection before the deletion's DocumentChanged.
        var interaction = RevitDrawingInteraction.Current;
        foreach (var selection in new[] { interaction?.LastNonEmptySelection, interaction?.CurrentSelection })
        {
            if (selection is null || !string.Equals(selection.DrawingTitle, drawing, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var item in selection.Items)
            {
                if (long.TryParse(item.Handle, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                {
                    var text = "id " + item.Handle + (string.IsNullOrWhiteSpace(item.Detail) ? string.Empty : ", " + item.Detail);
                    result[id] = new RecordedObject(ObjectChange.Erased, item.Type, item.Layer, text);
                }
            }
        }

        return result;
    }

    private void Unhook()
    {
        if (!_hooked)
        {
            return;
        }

        _hooked = false;
        try
        {
            _revisions.Changed -= OnModelChanged;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Learn from me: detaching the model change handler failed", ex);
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Learn from me: the panel could not refresh", ex);
        }
    }

    // Revit's main thread, inside DocumentChanged (reading is allowed, changing is not).
    private void OnModelChanged(object? sender, ModelChange change)
    {
        try
        {
            if (_recording is not { IsCapturing: true } recording)
            {
                return;
            }

            if (change.Operation is not (UndoOperation.TransactionCommitted or UndoOperation.TransactionUndone or UndoOperation.TransactionRedone))
            {
                return;
            }

            // The copilot's own transactions, and anything that happens while it works (also commands it posted).
            if (change.ByCopilot || _copilot.IsActive)
            {
                return;
            }

            if (DrawingDirectory.Find(change.DrawingId) is not { } document)
            {
                return;
            }

            var drawing = DrawingDirectory.Title(document);
            recording.DrawingSwitched(drawing, byCopilot: false);
            var action = recording.CommandStarted(drawing, CommandName(change), ActiveLevel(document), byCopilot: false);
            if (action is not null)
            {
                recording.CommandFinished(action, CommandOutcome.Ended, null, Objects(document, drawing, change));
            }

            RaiseChanged();
        }
        catch (Exception ex)
        {
            // Never disturb Revit: a recording gap is better than an error in the user's command.
            CopilotLog.Warn("Learn from me: a model change could not be recorded", ex);
        }
    }

    // The level of the active view when the change is in the active model ("on layer Level 1" in the recording).
    private string? ActiveLevel(Document document)
    {
        try
        {
            var active = _dispatcher.UiApplication?.ActiveUIDocument;
            if (active is null || !string.Equals(DrawingDirectory.IdOf(active.Document), DrawingDirectory.IdOf(document), StringComparison.Ordinal))
            {
                return null;
            }

            return active.ActiveView?.GenLevel?.Name;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
        {
            return null;
        }
    }

    // One object per element the transaction created (still present), modified or deleted; at most
    // UserRecording.MaxObjectsPerCommand described, the rest only counted.
    private List<RecordedObject> Objects(Document document, string drawing, ModelChange change)
    {
        var added = new HashSet<long>(change.Added);
        var deleted = new HashSet<long>(change.Deleted);
        var result = new List<RecordedObject>();
        var described = 0;

        void FromModel(long id, ObjectChange kind)
        {
            Element? element;
            try
            {
                element = document.GetElement(new ElementId(id));
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                element = null;
            }

            if (element is null || !IsRecordable(element, kind))
            {
                return;
            }

            if (described >= UserRecording.MaxObjectsPerCommand)
            {
                result.Add(new RecordedObject(kind, InspectCategories.NameOf(element), string.Empty, string.Empty));
                return;
            }

            described++;
            var obj = Describe(element, kind);
            if (_known.Count < MaxKnown || _known.ContainsKey((drawing, id)))
            {
                _known[(drawing, id)] = obj;
            }

            result.Add(obj);
        }

        foreach (var id in change.Added)
        {
            if (!deleted.Contains(id))
            {
                FromModel(id, ObjectChange.Created);
            }
        }

        foreach (var id in change.Modified)
        {
            if (!added.Contains(id) && !deleted.Contains(id))
            {
                FromModel(id, ObjectChange.Modified);
            }
        }

        // Deleted elements are gone: describe the ones seen before. The others are usually internal parts of what was
        // deleted (Revit reports them too), so they are only mentioned when nothing known was deleted.
        Dictionary<long, RecordedObject>? selection = null;
        var unknown = 0;
        var known = 0;
        foreach (var id in change.Deleted)
        {
            if (added.Contains(id))
            {
                continue;
            }

            selection ??= SelectionDescriptions(drawing);
            if (_known.Remove((drawing, id), out var seen) || selection.TryGetValue(id, out seen))
            {
                known++;
                result.Add(seen with { Change = ObjectChange.Erased });
            }
            else
            {
                unknown++;
            }
        }

        if (known == 0 && unknown > 0)
        {
            result.Add(new RecordedObject(
                ObjectChange.Erased,
                "Elements",
                "no level",
                string.Create(CultureInfo.InvariantCulture, $"{unknown} element(s) the recorder had not seen before (Revit counts internal parts too)")));
        }

        return result;
    }
}
