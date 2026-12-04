using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitCopilot.Core.Diagnostics;

namespace RevitCopilot.Plugin.Revit;

/// <summary>One model change as Revit reported it (Application.DocumentChanged), reduced to plain data.</summary>
/// <param name="DrawingId">The changed model (<see cref="DrawingDirectory"/> id).</param>
/// <param name="Operation">Committed, undone or redone (Revit's <see cref="UndoOperation"/>).</param>
/// <param name="TransactionNames">Names of the transactions (Undo list entries) involved.</param>
/// <param name="Added">Element ids added.</param>
/// <param name="Modified">Element ids modified.</param>
/// <param name="Deleted">Element ids deleted.</param>
/// <param name="ByCopilot">True when every transaction name starts with <see cref="RevitDispatcher.TransactionPrefix"/>.</param>
public sealed record ModelChange(
    string DrawingId,
    UndoOperation Operation,
    IReadOnlyList<string> TransactionNames,
    IReadOnlyList<long> Added,
    IReadOnlyList<long> Modified,
    IReadOnlyList<long> Deleted,
    bool ByCopilot);

/// <summary>
/// Counts model changes (any open model, by the user or the copilot): every tool result carries the current revision so
/// the AI knows when the model changed under it. Also raises <see cref="Changed"/> with the details, for the
/// "Learn from me" recorder and the undo checks. Revit raises DocumentChanged on its main thread.
/// </summary>
public sealed class RevisionTracker : IDisposable
{
    private ControlledApplication? _application;
    private long _revision;

    /// <summary>Raised on Revit's main thread after every committed, undone or redone change.</summary>
    public event EventHandler<ModelChange>? Changed;

    /// <summary>The current revision (any thread).</summary>
    public long Current => Interlocked.Read(ref _revision);

    /// <summary>The last change reported (any thread; null before the first change).</summary>
    public ModelChange? LastChange { get; private set; }

    /// <summary>Increments the revision.</summary>
    public long Bump() => Interlocked.Increment(ref _revision);

    /// <summary>Starts listening to Revit's DocumentChanged event.</summary>
    public void Attach(ControlledApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        _application = application;
        application.DocumentChanged += OnDocumentChanged;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_application is { } application)
        {
            _application = null;
            try
            {
                application.DocumentChanged -= OnDocumentChanged;
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Could not detach the DocumentChanged handler", ex);
            }
        }
    }

    private void OnDocumentChanged(object? sender, DocumentChangedEventArgs e)
    {
        Bump();
        try
        {
            var document = e.GetDocument();
            var names = e.GetTransactionNames().ToList();
            var change = new ModelChange(
                DrawingDirectory.IdOf(document),
                e.Operation,
                names,
                e.GetAddedElementIds().Select(id => id.Value).ToList(),
                e.GetModifiedElementIds().Select(id => id.Value).ToList(),
                e.GetDeletedElementIds().Select(id => id.Value).ToList(),
                names.Count > 0 && names.All(n => n.StartsWith(RevitDispatcher.TransactionPrefix, StringComparison.Ordinal)));
            LastChange = change;
            Changed?.Invoke(this, change);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not read a DocumentChanged event", ex);
        }
    }
}
