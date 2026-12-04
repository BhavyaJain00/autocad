using System.Runtime.InteropServices;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Autodesk.Revit.UI.Selection;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.Tools.Inspect;

namespace RevitCopilot.Plugin.Interaction;

/// <summary>
/// "Click to point" and "select and ask" inside Revit (one instance per Revit session, created in OnStartup by
/// <c>HostServices.CreateInteractionPart</c>; <see cref="Current"/> for the tools).
/// <para>
/// <b>Picking.</b> The pick runs as a dispatcher item (an API context on Revit's main thread) with
/// <c>UIDocument.Selection.PickPoint(snaps, prompt)</c> in the active view: Revit shows the prompt in its status bar, the
/// user clicks with object snaps (endpoints, midpoints, intersections, nearest ...) and may zoom / pan meanwhile. Revit's
/// PickPoint has no "Enter to finish": a multi-point pick ends when the user presses Esc after at least one point (or at
/// the point limit). Picking needs a work plane: a view without one gets a sketch plane at its level (plans), its own
/// plane (sections, elevations, drafting) or the lowest level (3D), in one short undo step "AI Copilot: Work plane for
/// picking". There is no API to cancel a waiting PickPoint, so the time limit and the panel's Cancel press Esc for the
/// user, best effort: WM_KEYDOWN/UP Esc posted to Revit's main window (whatever has the focus; never typed into another
/// program). While a pick waits, other copilot work for Revit waits too (one main thread).
/// </para>
/// <para>
/// <b>Selection.</b> Follows <c>UIControlledApplication.SelectionChanged</c> (Revit 2023+; API context, read only) and
/// view activation (another model's selection), describes the first <see cref="SelectionSnapshot.MaxDescribed"/> elements
/// with <see cref="ElementSummary"/> (handle = element id, type = category, layer = level or type) and remembers the last
/// non-empty selection per model for get_selection "last". Revit has no API for the cursor position.
/// </para>
/// Compile-verified only: nothing here has run inside Revit yet.
/// </summary>
public sealed class RevitDrawingInteraction : IDrawingInteraction, IDisposable
{
    /// <summary>Snaps offered while the user picks.</summary>
    public const ObjectSnapTypes PickSnaps =
        ObjectSnapTypes.Endpoints | ObjectSnapTypes.Midpoints | ObjectSnapTypes.Intersections | ObjectSnapTypes.Nearest |
        ObjectSnapTypes.Centers | ObjectSnapTypes.Perpendicular | ObjectSnapTypes.WorkPlaneGrid | ObjectSnapTypes.Points;

    private static RevitDrawingInteraction? _current;

    private readonly UIControlledApplication _application;
    private readonly RevitDispatcher _revit;
    private readonly RevitTurnQueue? _queue;
    private readonly Dispatcher _ui;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long[]> _lastSelection = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long[]> _applied = new(StringComparer.Ordinal);
    private bool _applyingSelection;
    private SelectionSnapshot? _selection;
    private SelectionSnapshot? _lastNonEmpty;
    private DrawingRef? _activeDrawing;
    private string? _selectionDrawingId;
    private PickInProgress? _activePick;
    private volatile string? _cancelReason;
    private IntPtr _pickWindow;
    private int _picking;
    private bool _disposed;

    /// <summary>Creates the interaction and starts following the selection. Revit's main thread (OnStartup).</summary>
    /// <param name="application">Revit's start-up application (events).</param>
    /// <param name="dispatcher">The API-context dispatcher.</param>
    /// <param name="queue">The chats' turn queue: picks started in the panel wait for their turn (null = no waiting).</param>
    public RevitDrawingInteraction(UIControlledApplication application, RevitDispatcher dispatcher, RevitTurnQueue? queue)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        _revit = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _queue = queue;
        _ui = Dispatcher.CurrentDispatcher;
        application.SelectionChanged += OnSelectionChanged;
        application.ViewActivated += OnViewActivated;
        application.ControlledApplication.DocumentClosing += OnDocumentClosing;
        Volatile.Write(ref _current, this);
    }

    /// <inheritdoc />
    public event EventHandler? SelectionChanged;

    /// <inheritdoc />
    public event EventHandler? PickStateChanged;

    /// <summary>The session's instance (null when it could not start).</summary>
    public static RevitDrawingInteraction? Current => Volatile.Read(ref _current);

    /// <inheritdoc />
    public SelectionSnapshot? CurrentSelection => _selection;

    /// <summary>
    /// The last non-empty selection snapshot (any model; compare <see cref="SelectionSnapshot.DrawingTitle"/>). Kept when the
    /// selection is cleared, so a delete is still described when Revit reports the cleared selection first.
    /// </summary>
    public SelectionSnapshot? LastNonEmptySelection => Volatile.Read(ref _lastNonEmpty);

    /// <summary>
    /// The model of the last activated view, as seen in Revit's ViewActivated event (API context), or null. For callers
    /// outside an API context that must not read <c>ActiveUIDocument</c> themselves.
    /// </summary>
    public DrawingRef? LastActiveDrawing => Volatile.Read(ref _activeDrawing);

    /// <inheritdoc />
    public PickInProgress? ActivePick => _activePick;

    /// <summary>True while a pick waits for clicks.</summary>
    public bool IsPicking => Volatile.Read(ref _picking) != 0;

    /// <inheritdoc />
    public async Task<PickResult> PickPointsAsync(PickRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            if (_queue is null)
            {
                return await PickInTurnAsync(request, null, cancellationToken).ConfigureAwait(true);
            }

            // Revit has one main thread: a click asked for by the panel waits while a chat is changing the model.
            using var turn = await _queue.EnterAsync(null, "Waiting for your click", cancellationToken).ConfigureAwait(true);
            return await PickInTurnAsync(request, null, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return new PickResult { Status = PickStatus.Cancelled, Message = "The pick was cancelled." };
        }
        catch (RevitBusyException ex)
        {
            return PickResult.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Pick point failed", ex);
            return PickResult.Fail("Revit could not ask for a point: " + ex.Message);
        }
    }

    /// <summary>
    /// The pick itself, for a caller that already holds Revit's turn (the pick_point tool runs inside the pipe handler's
    /// turn). Any thread. Expected problems come back as <see cref="PickStatus.Failed"/>.
    /// </summary>
    /// <param name="request">What to ask.</param>
    /// <param name="drawingId">The model the clicks must be in (a chat's model), or null for the active one.</param>
    /// <param name="cancellationToken">Ends the pick like Esc.</param>
    public Task<PickResult> PickInTurnAsync(PickRequest request, string? drawingId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var normalized = request.Normalized();
        return _revit.InvokeAsync(app => PickOnMainThread(app, normalized, drawingId, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    public void CancelPick() => RequestCancel("Cancelled in the AI Copilot panel.");

    /// <summary>
    /// The last non-empty selection the user made in <paramref name="document"/> (elements that still exist), or empty.
    /// API context.
    /// </summary>
    public IReadOnlyList<ElementId> LastSelection(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        long[] ids;
        lock (_gate)
        {
            if (!_lastSelection.TryGetValue(DrawingDirectory.IdOf(document), out var known))
            {
                return [];
            }

            ids = known;
        }

        return [.. ids.Select(id => new ElementId(id)).Where(id => document.GetElement(id) is not null)];
    }

    /// <summary>Selects <paramref name="ids"/> for the user (replacing the selection; empty clears it). API context.</summary>
    public void Select(UIDocument uiDocument, ICollection<ElementId> ids)
    {
        ArgumentNullException.ThrowIfNull(uiDocument);
        ArgumentNullException.ThrowIfNull(ids);

        // The AI's highlight is not the user's selection: get_selection "last" must keep the user's own. Revit raises
        // SelectionChanged for SetElementIds (now or later), so mark the ids and skip remembering that echo.
        var drawingId = DrawingDirectory.IdOf(uiDocument.Document);
        lock (_gate)
        {
            if (ids.Count > 0)
            {
                _applied[drawingId] = [.. ids.Select(id => id.Value)];
            }
            else
            {
                _applied.Remove(drawingId);
            }
        }

        _applyingSelection = true;
        try
        {
            uiDocument.Selection.SetElementIds(ids);
        }
        finally
        {
            _applyingSelection = false;
        }

        // Revit raises SelectionChanged for this too; describe it now in case it does not.
        Refresh(uiDocument.Document, ids);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.CompareExchange(ref _current, null, this);
        try
        {
            _application.SelectionChanged -= OnSelectionChanged;
            _application.ViewActivated -= OnViewActivated;
            _application.ControlledApplication.DocumentClosing -= OnDocumentClosing;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not detach the selection handlers", ex);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Picking (API context, Revit's main thread)
    // ---------------------------------------------------------------------------------------------------------------

    private PickResult PickOnMainThread(UIApplication app, PickRequest request, string? drawingId, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _picking, 1, 0) != 0)
        {
            return PickResult.Fail("Revit is already waiting for the user to click a point. Wait for that pick to finish.");
        }

        try
        {
            if (app.ActiveUIDocument is not { } uiDocument)
            {
                return PickResult.Fail("No model is open in Revit, so there is nothing to click in. Ask the user to open one.");
            }

            var document = uiDocument.Document;
            var title = DrawingDirectory.Title(document);
            if (drawingId is not null && !string.Equals(DrawingDirectory.IdOf(document), drawingId, StringComparison.Ordinal))
            {
                var wanted = DrawingDirectory.Find(app, drawingId) is { } chatModel ? DrawingDirectory.Title(chatModel) : "this chat's model";
                return PickResult.Fail($"'{title}' is the active model in Revit, not '{wanted}', so the user cannot click in this chat's model. Ask the user to switch to '{wanted}', then try again.");
            }

            if (uiDocument.ActiveView is not { } view)
            {
                return PickResult.Fail("Revit has no active view. Ask the user to open a floor plan, then try again.");
            }

            if (view is ViewSheet || view.ViewType is ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule or ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.Report)
            {
                return PickResult.Fail($"The active view '{view.Name}' is a {InspectLookup.KindLabel(view)}, where points cannot be picked. Ask the user to open a floor plan (or the view to click in), then try again.");
            }

            EnsureWorkPlane(app, document, view);
            var points = new List<PickedPoint>();
            _cancelReason = null;

            // Read before the pick: switching views or closing the model also ends it, and the view may be gone then.
            var viewId = view.Id;
            var viewName = view.Name;
            var documentId = DrawingDirectory.IdOf(document);

            // Read here, on the main thread: the time limit presses Esc from a pool thread.
            _pickWindow = _revit.MainWindowHandle;
            if (_pickWindow == IntPtr.Zero)
            {
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                _pickWindow = process.MainWindowHandle;
            }

            SetActivePick(new PickInProgress(request.Prompt, request.Source, request.MaxPoints, 0));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(request.Timeout);
            using var registration = limit.Token.Register(() => RequestCancel(cancellationToken.IsCancellationRequested ? "Cancelled." : "timeout"));
            string? failure = null;

            // PickPoint runs a modal loop: work posted meanwhile on the UI thread must queue, not run inline in the pick.
            using var modal = RevitDispatcher.Current?.EnterModal();
            try
            {
                while (points.Count < request.MaxPoints && _cancelReason is null)
                {
                    XYZ picked;
                    try
                    {
                        picked = uiDocument.Selection.PickPoint(PickSnaps, StatusPrompt(request, points.Count));
                    }
                    catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                    {
                        // Esc (by the user, the time limit or Cancel), or the user switched views / closed the model.
                        _cancelReason ??= LeftTheView(app, documentId, viewId) ? "view" : "Esc";
                        break;
                    }

                    points.Add(new PickedPoint(
                        RevitUnits.Round(picked.X),
                        RevitUnits.Round(picked.Y),
                        RevitUnits.Round(picked.Z),
                        RevitUnits.FeetInchText(picked.X),
                        RevitUnits.FeetInchText(picked.Y)));
                    SetActivePick(new PickInProgress(request.Prompt, request.Source, request.MaxPoints, points.Count));
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                CopilotLog.Warn("Pick point: Revit refused to prompt", ex);
                failure = $"Revit could not ask for a point in '{viewName}' ({ex.Message}). Ask the user to open a floor plan, or set a work plane (Architecture > Work Plane > Set), then try again.";
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                CopilotLog.Warn("Pick point failed", ex);
                failure = "Revit could not ask for a point right now: " + ex.Message;
            }
            finally
            {
                SetActivePick(null);
            }

            if (points.Count > 0)
            {
                return new PickResult
                {
                    Status = PickStatus.Picked,
                    Points = points,
                    DrawingTitle = title,
                    Message = points.Count == 1 ? $"The user clicked 1 point in {title} ({viewName})." : $"The user clicked {points.Count} points in {title} ({viewName}).",
                };
            }

            if (failure is not null)
            {
                return PickResult.Fail(failure) with { DrawingTitle = title };
            }

            return _cancelReason switch
            {
                "timeout" => new PickResult { Status = PickStatus.TimedOut, DrawingTitle = title, Message = $"Nobody clicked within {request.Timeout.TotalSeconds:0} s." },
                // Failed, not Cancelled: the AI may ask again once the user is back in a view to click in.
                "view" => new PickResult { Status = PickStatus.Failed, DrawingTitle = title, Message =$"The pick ended because the user switched views (or models) away from '{viewName}'; ask again once they are in the view to click in." },
                _ => new PickResult { Status = PickStatus.Cancelled, DrawingTitle = title, Message = "The user pressed Esc (no point was picked)." },
            };
        }
        finally
        {
            Volatile.Write(ref _picking, 0);
        }
    }

    // After PickPoint was cancelled: true when the active model or view is no longer the one the pick ran in.
    private static bool LeftTheView(UIApplication app, string documentId, ElementId viewId)
    {
        try
        {
            if (app.ActiveUIDocument is not { } active)
            {
                return true;
            }

            return !string.Equals(DrawingDirectory.IdOf(active.Document), documentId, StringComparison.Ordinal)
                || active.ActiveView?.Id != viewId;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
        {
            return true;
        }
    }

    // "Click where the kitchen should go - point 2 of up to 5 (Esc when done)". Revit's pick ends with Esc, not Enter.
    private static string StatusPrompt(PickRequest request, int picked)
    {
        var prompt = request.Prompt
            .Replace("(Enter when done)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Enter when done", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim()
            .TrimEnd(',', ';', ':', '-')
            .Trim();
        if (request.MaxPoints <= 1)
        {
            return "AI Copilot: " + prompt;
        }

        return picked == 0
            ? $"AI Copilot: {prompt} - point 1 of up to {request.MaxPoints} (Esc when done)"
            : $"AI Copilot: {prompt} - point {picked + 1} (Esc when done)";
    }

    // A view without a work plane cannot be picked in: give it one (one short undo step of the copilot's own).
    private static void EnsureWorkPlane(UIApplication app, Document document, View view)
    {
        try
        {
            if (view.SketchPlane is not null || document.IsReadOnly || document.IsModifiable || view.IsTemplate)
            {
                return;
            }

            RevitDispatcher.RunWrite(app, document, "Work plane for picking", scope =>
            {
                SketchPlane plane;
                if (view.GenLevel is { } level)
                {
                    plane = SketchPlane.Create(scope.Document, level.Id);
                }
                else if (view.ViewType == ViewType.ThreeD)
                {
                    var lowest = InspectLookup.Levels(scope.Document).FirstOrDefault();
                    plane = lowest is null
                        ? SketchPlane.Create(scope.Document, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero))
                        : SketchPlane.Create(scope.Document, lowest.Id);
                }
                else
                {
                    plane = SketchPlane.Create(scope.Document, Plane.CreateByNormalAndOrigin(view.ViewDirection, view.Origin));
                }

                view.SketchPlane = plane;
                return true;
            });
            CopilotLog.Info($"Pick point: gave view '{view.Name}' a work plane.");
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or RevitCopilot.Core.Tools.ToolException or InvalidOperationException)
        {
            // PickPoint then explains that the view has no work plane.
            CopilotLog.Warn($"Pick point: could not give view '{view.Name}' a work plane", ex);
        }
    }

    // Any thread: ends the waiting PickPoint by pressing Esc for the user (best effort; Revit has no cancel API).
    private void RequestCancel(string reason)
    {
        if (Volatile.Read(ref _picking) == 0 || _activePick is null)
        {
            return;
        }

        _cancelReason ??= reason;
        try
        {
            EscapeKey.Send(_pickWindow);
        }
        catch (Exception ex) when (ex is ExternalException or EntryPointNotFoundException or DllNotFoundException or InvalidOperationException)
        {
            CopilotLog.Warn("Could not press Esc to end the pick", ex);
        }
    }

    private void SetActivePick(PickInProgress? pick)
    {
        _activePick = pick;
        RunOnUi(() => Raise(PickStateChanged));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Selection (Revit's events: API context, main thread)
    // ---------------------------------------------------------------------------------------------------------------

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var document = e.GetDocument();
            var ids = e.GetSelectedElements();
            if (document is null)
            {
                SetSelection(null, null);
                return;
            }

            if (ids is not { Count: > 0 })
            {
                Refresh(document, new List<ElementId>());
                return;
            }

            if (!_applyingSelection && !IsAppliedEcho(document, ids))
            {
                Remember(document, ids);
            }

            Refresh(document, ids);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not read the selection", ex);
        }
    }

    private void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (e.CurrentActiveView?.Document is { IsLinked: false } activated)
            {
                Volatile.Write(ref _activeDrawing, DrawingDirectory.Describe(activated));
            }

            // Another model became active: its selection is the one to show.
            if (e.CurrentActiveView?.Document is { IsLinked: false } document
                && !string.Equals(DrawingDirectory.IdOf(document), _selectionDrawingId, StringComparison.Ordinal))
            {
                Refresh(document, new UIDocument(document).Selection.GetElementIds());
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not read the selection of the activated model", ex);
        }
    }

    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        try
        {
            if (e.Document is not { IsLinked: false } document)
            {
                return;
            }

            var id = DrawingDirectory.IdOf(document);
            lock (_gate)
            {
                _lastSelection.Remove(id);
                _applied.Remove(id);
            }

            if (string.Equals(Volatile.Read(ref _activeDrawing)?.Id, id, StringComparison.Ordinal))
            {
                Volatile.Write(ref _activeDrawing, null);
            }

            if (string.Equals(Volatile.Read(ref _lastNonEmpty)?.DrawingTitle, DrawingDirectory.Title(document), StringComparison.Ordinal))
            {
                Volatile.Write(ref _lastNonEmpty, null);
            }

            if (string.Equals(id, _selectionDrawingId, StringComparison.Ordinal))
            {
                SetSelection(null, null);
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not forget the selection of a closing model", ex);
        }
    }

    private void Refresh(Document document, ICollection<ElementId> ids)
    {
        var drawingId = DrawingDirectory.IdOf(document);
        if (ids.Count == 0)
        {
            SetSelection(null, drawingId);
            return;
        }

        SetSelection(Describe(document, ids), drawingId);
    }

    // True when ids are exactly what select_elements last set in this model (Revit's echo of SetElementIds). Any other
    // selection ends the mark, so the user's own later selection of the same elements is remembered again.
    private bool IsAppliedEcho(Document document, ICollection<ElementId> ids)
    {
        var drawingId = DrawingDirectory.IdOf(document);
        lock (_gate)
        {
            if (!_applied.TryGetValue(drawingId, out var applied))
            {
                return false;
            }

            var same = applied.Length == ids.Count && new HashSet<long>(applied).SetEquals(ids.Select(id => id.Value));
            if (!same)
            {
                _applied.Remove(drawingId);
            }

            return same;
        }
    }

    private void Remember(Document document, ICollection<ElementId> ids)
    {
        var drawingId = DrawingDirectory.IdOf(document);
        lock (_gate)
        {
            _lastSelection[drawingId] = [.. ids.Select(id => id.Value)];
        }
    }

    /// <summary>The selection chip's snapshot of <paramref name="ids"/> (first <see cref="SelectionSnapshot.MaxDescribed"/> described).</summary>
    public static SelectionSnapshot Describe(Document document, ICollection<ElementId> ids)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(ids);
        var items = new List<SelectedObject>();
        foreach (var id in ids.Take(SelectionSnapshot.MaxDescribed))
        {
            if (document.GetElement(id) is not { } element)
            {
                continue;
            }

            var summary = ElementSummary.Summarize(element);
            var layer = ElementSummary.LevelOf(element)?.Name ?? ElementSummary.TypeLabel(element) ?? "-";
            items.Add(new SelectedObject(RevitIds.Text(id), InspectCategories.NameOf(element), layer, ElementSummary.OneLine(summary)));
        }

        return new SelectionSnapshot { Count = ids.Count, Items = items, DrawingTitle = DrawingDirectory.Title(document) };
    }

    private void SetSelection(SelectionSnapshot? selection, string? drawingId)
    {
        _selectionDrawingId = drawingId;
        if (selection is { IsEmpty: false })
        {
            Volatile.Write(ref _lastNonEmpty, selection);
        }

        if (selection?.Key == _selection?.Key)
        {
            return;
        }

        _selection = selection;
        RunOnUi(() => Raise(SelectionChanged));
    }

    private void Raise(EventHandler? handler)
    {
        try
        {
            handler?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("A panel handler of the drawing interaction failed", ex);
        }
    }

    private void RunOnUi(Action action)
    {
        if (_ui.CheckAccess())
        {
            action();
        }
        else if (!_ui.HasShutdownStarted)
        {
            _ = _ui.BeginInvoke(DispatcherPriority.Normal, action);
        }
    }

    /// <summary>
    /// Presses Esc for the user (see the class remarks): WM_KEYDOWN / WM_KEYUP Esc posted to Revit's main window, so it
    /// reaches Revit whatever has the keyboard focus (the copilot panel after a click on Cancel, or another program) and
    /// never types into another program.
    /// </summary>
    private static class EscapeKey
    {
        private const int VkEscape = 0x1B;
        private const uint WmKeyDown = 0x0100;
        private const uint WmKeyUp = 0x0101;

        public static void Send(IntPtr mainWindow)
        {
            if (mainWindow == IntPtr.Zero)
            {
                CopilotLog.Warn("Could not press Esc to end the pick: Revit's main window is unknown.");
                return;
            }

            // lParam: repeat count 1, scan code 1 (Esc); key up also sets the previous-state and transition bits.
            if (!PostMessage(mainWindow, WmKeyDown, VkEscape, 0x00010001) || !PostMessage(mainWindow, WmKeyUp, VkEscape, unchecked((nint)0xC0010001)))
            {
                CopilotLog.Warn("Could not press Esc to end the pick: error " + Marshal.GetLastPInvokeError().ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, nint wParam, nint lParam);
    }
}
