using System.Globalization;
using Autodesk.Revit.DB;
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
/// <param name="UncertainUpTo">
/// When an undo or redo did not match what was recorded, the newest serial at that moment: steps with a serial up to it
/// may be off (0 = no mismatch). Steps recorded later are reliable.
/// </param>
/// <param name="ClearedAt">The newest serial when Revit last cleared the model's Undo list (Synchronize with Central, Reload Latest); 0 = never.</param>
internal sealed record UndoHistorySnapshot(IReadOnlyList<UndoStep> Undo, IReadOnlyList<UndoStep> Redo, long UncertainUpTo = 0, long ClearedAt = 0)
{
    /// <summary>The next step Undo would undo, or null.</summary>
    public UndoStep? Top => Undo.Count > 0 ? Undo[^1] : null;

    /// <summary>True when an undo or redo did not match what was recorded (the lists may be off).</summary>
    public bool Uncertain => UncertainUpTo > 0;

    /// <summary>True when the newest step was recorded before a mismatch, so it may not be what Revit's Undo would undo.</summary>
    public bool TopUncertain => Top is { } top && top.Serial <= UncertainUpTo;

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
/// X", "AI Copilot: X (2)" ... in Watch mode, or Revit edit scopes inside it); those are merged into one step. While the
/// write runs inside <see cref="TrackWrite"/> (exact), every commit of it goes into its one step whatever the transaction
/// names; otherwise the names and timing are used (best effort). Revit raises DocumentChanged on its main thread; the
/// lists are guarded by a lock for readers on other threads.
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
    private static ActiveWrite? _active;

    /// <summary>The newest serial handed out so far (any thread).</summary>
    public static long LatestSerial => Interlocked.Read(ref _serial);

    /// <summary>
    /// Marks one copilot write (one transaction group, ONE item on Revit's Undo list) while it runs: every transaction
    /// committed in <paramref name="document"/> until the result is disposed goes into one step named
    /// <paramref name="groupName"/>, and a rollback of the group removes only that step. Call it in the API context right
    /// before the group starts and dispose it after the group was assimilated or rolled back (RevitDispatcher.RunWrite).
    /// A nested call (a write inside a write) joins the outer one.
    /// </summary>
    public static IDisposable TrackWrite(Document document, string groupName)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        var write = new ActiveWrite(DrawingDirectory.IdOf(document), groupName);
        lock (Gate)
        {
            if (_active is not null)
            {
                return NoWrite.Instance;
            }

            _active = write;
        }

        return write;
    }

    /// <summary>
    /// Revit cleared the Undo list of model <paramref name="drawingId"/> (Synchronize with Central, Reload Latest): forget
    /// its steps, so undo and restore_checkpoint do not count on them. Any thread.
    /// </summary>
    public static void Reset(string drawingId)
    {
        ArgumentNullException.ThrowIfNull(drawingId);
        lock (Gate)
        {
            Models[drawingId] = new Model { ClearedAt = Interlocked.Read(ref _serial) };
        }

        CopilotLog.Info($"Undo history: Revit cleared the Undo list of {drawingId}; its recorded steps were dropped.");
    }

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
                ? new UndoHistorySnapshot([.. model.Undo], [.. model.Redo], model.UncertainUpTo, model.ClearedAt)
                : new UndoHistorySnapshot([], []);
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
                            MarkUncertain(model);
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
        if (inApi && WriteOf(change.DrawingId) is { } write)
        {
            CommittedInWrite(model, change, write, names, now);
            return;
        }

        UndoStep? touched = null;
        foreach (var name in names)
        {
            var prefixed = name.StartsWith(RevitDispatcher.TransactionPrefix, StringComparison.Ordinal);
            var top = model.Undo.Count > 0 ? model.Undo[^1] : null;
            var merge = top is { ByCopilot: true } && !prefixed && inApi && top.InApi && now - top.Tick < BurstMs;
            var continued = prefixed && inApi ? ContinuedStep(model, name, now) : -1;
            if (continued >= 0)
            {
                // "AI Copilot: X (3)" continues "AI Copilot: X": fold in the steps recorded after it by the same write
                // (Revit edit scopes inside it, e.g. "AI Copilot: stair").
                var step = model.Undo[continued];
                var folded = model.Undo.Skip(continued + 1).ToList();
                model.Undo.RemoveRange(continued + 1, model.Undo.Count - continued - 1);
                touched = step with
                {
                    Names = [.. step.Names, .. folded.SelectMany(s => s.Names), name],
                    Tick = now,
                    Added = step.Added + folded.Sum(s => s.Added),
                    Modified = step.Modified + folded.Sum(s => s.Modified),
                    Deleted = step.Deleted + folded.Sum(s => s.Deleted),
                };
                model.Undo[^1] = touched;
            }
            else if (merge)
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

    // A tracked write: every commit goes into its one step (created on its first commit, named after the group).
    private static void CommittedInWrite(Model model, ModelChange change, ActiveWrite write, IReadOnlyList<string> names, long now)
    {
        var index = write.Serial == 0 ? -1 : model.Undo.FindLastIndex(s => s.Serial == write.Serial);
        if (index < 0)
        {
            var step = new UndoStep
            {
                Serial = Interlocked.Increment(ref _serial),
                Name = write.Name,
                ByCopilot = true,
                Names = [.. new[] { write.Name }.Concat(names).Distinct(StringComparer.Ordinal)],
                Utc = DateTime.UtcNow,
                InApi = true,
                Tick = now,
                Added = change.Added.Count,
                Modified = change.Modified.Count,
                Deleted = change.Deleted.Count,
            };
            write.Serial = step.Serial;
            model.Undo.Add(step);
            if (model.Undo.Count > MaxSteps)
            {
                model.Undo.RemoveRange(0, model.Undo.Count - MaxSteps);
            }

            return;
        }

        var existing = model.Undo[index];
        model.Undo[index] = existing with
        {
            Names = [.. existing.Names.Concat(names).Distinct(StringComparer.Ordinal)],
            Tick = now,
            Added = existing.Added + change.Added.Count,
            Modified = existing.Modified + change.Modified.Count,
            Deleted = existing.Deleted + change.Deleted.Count,
        };
    }

    // The tracked write of model <drawingId>, if one runs. Under Gate.
    private static ActiveWrite? WriteOf(string drawingId) =>
        _active is { } write && string.Equals(write.DrawingId, drawingId, StringComparison.Ordinal) ? write : null;

    // Untracked writes: the index of the recent copilot step that <name> ("AI Copilot: X (3)") continues, when only recent
    // copilot steps of the API context lie above it; -1 when none.
    private static int ContinuedStep(Model model, string name, long now)
    {
        for (var i = model.Undo.Count - 1; i >= 0; i--)
        {
            var step = model.Undo[i];
            if (!step.ByCopilot || !step.InApi || now - step.Tick >= BurstMs)
            {
                return -1;
            }

            if (IsContinuation(step, name))
            {
                return i;
            }
        }

        return -1;
    }

    private static void MarkUncertain(Model model) => model.UncertainUpTo = Interlocked.Read(ref _serial);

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
            MarkUncertain(model);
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
                MarkUncertain(model);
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
        if (inApi && WriteOf(change.DrawingId) is { } write)
        {
            // A tracked write: remove only its own step (none when it committed nothing).
            if (write.Serial != 0)
            {
                model.Undo.RemoveAll(s => s.Serial == write.Serial);
                write.Serial = 0;
            }

            return;
        }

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

        public long UncertainUpTo { get; set; }

        public long ClearedAt { get; init; }
    }

    // The copilot write that runs now (TrackWrite); main thread, read and changed under Gate.
    private sealed class ActiveWrite(string drawingId, string name) : IDisposable
    {
        public string DrawingId { get; } = drawingId;

        public string Name { get; } = name;

        // Serial of its step once its first transaction committed (0 = none yet).
        public long Serial { get; set; }

        public void Dispose()
        {
            lock (Gate)
            {
                if (ReferenceEquals(_active, this))
                {
                    _active = null;
                }
            }
        }
    }

    private sealed class NoWrite : IDisposable
    {
        public static readonly NoWrite Instance = new();

        public void Dispose()
        {
        }
    }
}
