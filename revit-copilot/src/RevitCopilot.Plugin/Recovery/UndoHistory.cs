using System.Globalization;
using Autodesk.Revit.DB.Events;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Recovery;

/// <summary>One entry of a model's Undo list as the copilot saw it being made (a committed transaction or group).</summary>
internal sealed record UndoStep
{
    /// <summary>Unique number (grows with time; never reused).</summary>
    public required long Serial { get; init; }

    /// <summary>The Undo list entry: the name of its first transaction ("AI Copilot: Inner walls", "Wall").</summary>
    public required string Name { get; init; }

    /// <summary>True when the copilot made it (its name starts with <see cref="RevitDispatcher.TransactionPrefix"/>, or it was committed inside the copilot's API context).</summary>
    public required bool ByCopilot { get; init; }

    /// <summary>The transaction names that went into it (several for a copilot write with Watch-mode steps).</summary>
    public required IReadOnlyList<string> Names { get; init; }

    /// <summary>When it was committed (UTC).</summary>
    public required DateTime Utc { get; init; }

    /// <summary>Elements it added / modified / deleted.</summary>
    public int Added { get; init; }

    /// <inheritdoc cref="Added"/>
    public int Modified { get; init; }

    /// <inheritdoc cref="Added"/>
    public int Deleted { get; init; }

    /// <summary>Committed inside the copilot's API context.</summary>
    public bool InApi { get; init; }

    /// <summary>Environment.TickCount64 of its last transaction.</summary>
    public long Tick { get; init; }

    /// <summary>The title without the copilot prefix ("Inner walls").</summary>
    public string Title => Name.StartsWith(RevitDispatcher.TransactionPrefix, StringComparison.Ordinal) ? Name[RevitDispatcher.TransactionPrefix.Length..] : Name;

    /// <summary>"'Inner walls' (copilot, 10:42)" for messages.</summary>
    public string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"'{(Title.Length == 0 ? "(unnamed)" : Title)}' ({(ByCopilot ? "copilot" : "the user")}, {Utc.ToLocalTime():HH:mm:ss})");
}

/// <summary>What the copilot knows about one model's Undo and Redo lists (oldest first).</summary>
/// <param name="Undo">Undo list, oldest first (the last one is what Undo undoes next).</param>
/// <param name="Redo">Redo list, oldest first (the last one is what Redo redoes next).</param>
/// <param name="Uncertain">True when an undo or redo did not match what was recorded (the lists may be off).</param>
internal sealed record UndoHistorySnapshot(IReadOnlyList<UndoStep> Undo, IReadOnlyList<UndoStep> Redo, bool Uncertain)
{
    /// <summary>The next step Undo would undo, or null.</summary>
    public UndoStep? Top => Undo.Count > 0 ? Undo[^1] : null;

    /// <summary>Copilot steps on top of the Undo list before the first step of the user.</summary>
    public int CopilotStepsOnTop
    {
        get
        {
            var count = 0;
            for (var i = Undo.Count - 1; i >= 0 && Undo[i].ByCopilot; i--)
            {
                count++;
            }

            return count;
        }
    }
}

/// <summary>
/// Keeps, per open model, the Undo / Redo lists as Revit builds them (from <see cref="RevisionTracker.Changed"/>):
/// every commit (copilot or user), undo and redo. Revit has no API to read its Undo list, so this is what lets the copilot
/// undo ONLY its own calls (undo, restore_checkpoint) and refuse when the newest step is the user's.
/// <para>
/// A copilot write is ONE undo step (a transaction group assimilated) but may commit several transactions ("AI Copilot:
/// X", "AI Copilot: X (2)" ... in Watch mode, or Revit edit scopes inside it); those are merged into one step. Revit raises
/// DocumentChanged on its main thread; the lists are guarded by a lock for readers on other threads.
/// </para>
/// </summary>
internal static class UndoHistory
{
    /// <summary>Most steps remembered per model (Revit's own Undo list is shorter).</summary>
    public const int MaxSteps = 300;

    private const long BurstMs = 120_000;
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Model> Models = new(StringComparer.Ordinal);
    private static RevisionTracker? _tracker;
    private static long _serial;

    /// <summary>True once it listens to the revision tracker.</summary>
    public static bool IsAttached
    {
        get
        {
            lock (Gate)
            {
                return _tracker is not null;
            }
        }
    }

    /// <summary>Starts listening (idempotent). Call as early as possible (start-up) so no change is missed.</summary>
    public static void Attach(RevisionTracker tracker)
    {
        ArgumentNullException.ThrowIfNull(tracker);
        lock (Gate)
        {
            if (ReferenceEquals(_tracker, tracker))
            {
                return;
            }

            if (_tracker is { } old)
            {
                old.Changed -= OnChanged;
            }

            _tracker = tracker;
            tracker.Changed += OnChanged;
        }

        CopilotLog.Info("Undo history: listening to model changes.");
    }

    /// <summary>Stops listening (shutdown).</summary>
    public static void Detach()
    {
        lock (Gate)
        {
            if (_tracker is { } tracker)
            {
                tracker.Changed -= OnChanged;
                _tracker = null;
            }

            Models.Clear();
        }
    }

    /// <summary>The lists of model <paramref name="drawingId"/> (empty when nothing was recorded). Any thread.</summary>
    public static UndoHistorySnapshot Snapshot(string drawingId)
    {
        ArgumentNullException.ThrowIfNull(drawingId);
        lock (Gate)
        {
            return Models.TryGetValue(drawingId, out var model)
                ? new UndoHistorySnapshot([.. model.Undo], [.. model.Redo], model.Uncertain)
                : new UndoHistorySnapshot([], [], false);
        }
    }

    private static void OnChanged(object? sender, ModelChange change)
    {
        try
        {
            var inApi = RevitDispatcher.Current?.IsInApiContext == true;
            lock (Gate)
            {
                if (!Models.TryGetValue(change.DrawingId, out var model))
                {
                    model = new Model();
                    Models[change.DrawingId] = model;
                }

                switch (change.Operation)
                {
                    case UndoOperation.TransactionCommitted:
                        Committed(model, change, inApi);
                        break;
                    case UndoOperation.TransactionUndone:
                        Move(model, model.Undo, model.Redo, change, "undo");
                        break;
                    case UndoOperation.TransactionRedone:
                        if (model.Redo.Count == 0)
                        {
                            // A redo of something not recorded (history started late): record it as it is.
                            model.Uncertain = true;
                            Committed(model, change, inApi: false, clearRedo: false);
                        }
                        else
                        {
                            Move(model, model.Redo, model.Undo, change, "redo");
                        }

                        break;
                    case UndoOperation.TransactionGroupRolledBack:
                        GroupRolledBack(model, change, inApi);
                        break;
                    default:
                        // TransactionRolledBack: never committed, never recorded.
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Undo history: could not record a model change", ex);
        }
    }

    private static void Committed(Model model, ModelChange change, bool inApi, bool clearRedo = true)
    {
        if (clearRedo)
        {
            model.Redo.Clear();
        }

        var names = change.TransactionNames.Count > 0 ? change.TransactionNames : [string.Empty];
        var now = Environment.TickCount64;
        UndoStep? touched = null;
        foreach (var name in names)
        {
            var prefixed = name.StartsWith(RevitDispatcher.TransactionPrefix, StringComparison.Ordinal);
            var top = model.Undo.Count > 0 ? model.Undo[^1] : null;
            var merge = top is { ByCopilot: true } && (
                (prefixed && IsContinuation(top, name)) ||
                (!prefixed && inApi && top.InApi && now - top.Tick < BurstMs));
            if (merge)
            {
                touched = top! with { Names = [.. top!.Names, name], Tick = now };
                model.Undo[^1] = touched;
            }
            else
            {
                touched = new UndoStep
                {
                    Serial = Interlocked.Increment(ref _serial),
                    Name = name,
                    ByCopilot = prefixed || inApi,
                    Names = [name],
                    Utc = DateTime.UtcNow,
                    InApi = inApi,
                    Tick = now,
                };
                model.Undo.Add(touched);
            }
        }

        if (touched is not null)
        {
            model.Undo[^1] = touched with
            {
                Added = touched.Added + change.Added.Count,
                Modified = touched.Modified + change.Modified.Count,
                Deleted = touched.Deleted + change.Deleted.Count,
            };
        }

        if (model.Undo.Count > MaxSteps)
        {
            model.Undo.RemoveRange(0, model.Undo.Count - MaxSteps);
        }
    }

    // "AI Copilot: X (3)" continues "AI Copilot: X" (the Watch-mode steps of one write).
    private static bool IsContinuation(UndoStep top, string name)
    {
        var start = top.Name + " (";
        if (!name.StartsWith(start, StringComparison.Ordinal) || !name.EndsWith(')'))
        {
            return false;
        }

        var middle = name[start.Length..^1];
        return int.TryParse(middle, NumberStyles.None, CultureInfo.InvariantCulture, out var step) && step >= 2;
    }

    // Undo moves steps from the Undo list to the Redo list (redo the other way): as many as the event's names cover, at least one.
    private static void Move(Model model, List<UndoStep> from, List<UndoStep> to, ModelChange change, string what)
    {
        if (from.Count == 0)
        {
            model.Uncertain = true;
            CopilotLog.Info($"Undo history: an {what} in {change.DrawingId} found nothing recorded ({string.Join(", ", change.TransactionNames)}).");
            return;
        }

        var remaining = new List<string>(change.TransactionNames);
        var first = true;
        while (from.Count > 0)
        {
            var step = from[^1];
            var matches = step.Names.Any(remaining.Contains);
            if (!first && !matches)
            {
                break;
            }

            if (first && !matches && remaining.Count > 0)
            {
                model.Uncertain = true;
                CopilotLog.Info($"Undo history: {what} of '{string.Join(", ", change.TransactionNames)}' in {change.DrawingId} did not match the recorded step '{step.Name}'.");
            }

            from.RemoveAt(from.Count - 1);
            to.Add(step);
            first = false;
            foreach (var name in step.Names)
            {
                remaining.Remove(name);
            }

            if (remaining.Count == 0)
            {
                break;
            }
        }
    }

    // A copilot write that failed after committing some of its transactions: its group is rolled back, so the step goes.
    private static void GroupRolledBack(Model model, ModelChange change, bool inApi)
    {
        if (model.Undo.Count == 0)
        {
            return;
        }

        var top = model.Undo[^1];
        if (inApi && top.InApi && Environment.TickCount64 - top.Tick < BurstMs && top.Names.Any(change.TransactionNames.Contains))
        {
            model.Undo.RemoveAt(model.Undo.Count - 1);
        }
    }

    private sealed class Model
    {
        public List<UndoStep> Undo { get; } = [];

        public List<UndoStep> Redo { get; } = [];

        public bool Uncertain { get; set; }
    }
}
