using System.Globalization;
using RevitCopilot.Core.Diagnostics;

namespace RevitCopilot.Core.Panel;

/// <summary>Where a chat session stands in the Revit turn queue.</summary>
public enum RevitTurnState
{
    /// <summary>Not waiting for Revit and not working in it.</summary>
    None,

    /// <summary>A Revit action of this chat waits for another chat's action to finish.</summary>
    Waiting,

    /// <summary>This chat's action is working in Revit now.</summary>
    Drawing,
}

/// <summary>A chat session's place in the <see cref="RevitTurnQueue"/>.</summary>
/// <param name="State">Waiting, working in Revit or neither.</param>
/// <param name="Position">1 = working in Revit now, 2 = next ("2nd in line"), ...; 0 when <see cref="RevitTurnState.None"/>.</param>
/// <param name="Label">What the action is ("Outer walls"), when known.</param>
public readonly record struct RevitTurnStatus(RevitTurnState State, int Position, string? Label = null)
{
    /// <summary>Neither waiting nor working in Revit.</summary>
    public static RevitTurnStatus Idle => default;

    /// <summary>True while this chat's action works in Revit.</summary>
    public bool IsDrawing => State == RevitTurnState.Drawing;

    /// <summary>True while this chat's action waits for its turn.</summary>
    public bool IsWaiting => State == RevitTurnState.Waiting;

    /// <summary>"Working in Revit", "Waiting for Revit (2nd in line)", or null.</summary>
    public string? Text => State switch
    {
        RevitTurnState.Drawing => "Working in Revit",
        RevitTurnState.Waiting => $"Waiting for Revit ({Ordinal(Position)} in line)",
        _ => null,
    };

    /// <summary>Short form for a tab: "In Revit", "2nd in line", or null.</summary>
    public string? ShortText => State switch
    {
        RevitTurnState.Drawing => "In Revit",
        RevitTurnState.Waiting => $"{Ordinal(Position)} in line",
        _ => null,
    };

    /// <summary>"1st", "2nd", "3rd", "4th", "11th", "21st".</summary>
    public static string Ordinal(int number)
    {
        var suffix = (number % 100) is 11 or 12 or 13
            ? "th"
            : (number % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return number.ToString(CultureInfo.InvariantCulture) + suffix;
    }
}

/// <summary>One entry of the queue (for diagnostics and the panel).</summary>
/// <param name="Owner">Chat session id, or null for a client outside the panel.</param>
/// <param name="Label">What the action is.</param>
/// <param name="Position">1 = running, 2 = next, ...</param>
public sealed record RevitTurnEntry(string? Owner, string Label, int Position)
{
    /// <summary>True for the action that runs in Revit now.</summary>
    public bool IsRunning => Position == 1;
}

/// <summary>
/// Revit runs one model change at a time, so the chats' Revit actions (building, editing, undo, and reads that have to
/// switch the active model first) take turns: first come, first served, one at a time. Chats keep thinking and
/// planning in parallel; only their Revit actions wait here. Cancelling a waiting entry removes it from the queue
/// at once (Stop in that chat). Thread-safe; contains no Revit code.
/// </summary>
public sealed class RevitTurnQueue
{
    private readonly Lock _gate = new();
    private readonly LinkedList<Ticket> _waiting = new();
    private Ticket? _running;

    /// <summary>Raised (on the thread that changed the queue, never under its lock) after every change.</summary>
    public event EventHandler? Changed;

    /// <summary>Number of entries (running plus waiting).</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _waiting.Count + (_running is null ? 0 : 1);
            }
        }
    }

    /// <summary>
    /// Waits for the turn of <paramref name="owner"/> and returns the lease; dispose it when the action is done (the
    /// next entry starts then). Cancelling <paramref name="cancellationToken"/> while waiting removes the entry and
    /// throws <see cref="OperationCanceledException"/>.
    /// </summary>
    /// <param name="owner">Chat session id (null = a client outside the panel).</param>
    /// <param name="label">What the action is ("run_commands: Outer walls").</param>
    /// <param name="cancellationToken">Stop.</param>
    public async Task<IDisposable> EnterAsync(string? owner, string label, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ticket = new Ticket(this, owner, label);
        bool granted;
        lock (_gate)
        {
            granted = _running is null && _waiting.Count == 0;
            if (granted)
            {
                _running = ticket;
                ticket.Granted.TrySetResult();
            }
            else
            {
                _waiting.AddLast(ticket);
            }
        }

        RaiseChanged();
        if (granted)
        {
            return ticket;
        }

        using (cancellationToken.Register(() => Abandon(ticket, cancellationToken)))
        {
            await ticket.Granted.Task.ConfigureAwait(false);
        }

        return ticket;
    }

    /// <summary>The running entry first, then the waiting ones in order.</summary>
    public IReadOnlyList<RevitTurnEntry> Snapshot()
    {
        lock (_gate)
        {
            var entries = new List<RevitTurnEntry>(_waiting.Count + 1);
            var position = 1;
            if (_running is not null)
            {
                entries.Add(new RevitTurnEntry(_running.Owner, _running.Label, position));
            }

            position++;
            foreach (var ticket in _waiting)
            {
                entries.Add(new RevitTurnEntry(ticket.Owner, ticket.Label, position++));
            }

            return entries;
        }
    }

    /// <summary>Where <paramref name="owner"/> stands: drawing, waiting (its first entry), or idle.</summary>
    public RevitTurnStatus StatusOf(string? owner)
    {
        RevitTurnEntry? first = null;
        foreach (var entry in Snapshot())
        {
            if (string.Equals(entry.Owner, owner, StringComparison.Ordinal))
            {
                first = entry;
                break;
            }
        }

        return first switch
        {
            null => RevitTurnStatus.Idle,
            { IsRunning: true } => new RevitTurnStatus(RevitTurnState.Drawing, 1, first.Label),
            _ => new RevitTurnStatus(RevitTurnState.Waiting, first.Position, first.Label),
        };
    }

    private void Abandon(Ticket ticket, CancellationToken cancellationToken)
    {
        bool removed;
        lock (_gate)
        {
            removed = _waiting.Remove(ticket);
        }

        if (removed)
        {
            ticket.Granted.TrySetCanceled(cancellationToken);
            RaiseChanged();
        }
    }

    private void Release(Ticket ticket)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_running, ticket))
            {
                _waiting.Remove(ticket);
                return;
            }

            _running = null;
            while (_waiting.First?.Value is { } next)
            {
                _waiting.RemoveFirst();
                if (next.Granted.TrySetResult())
                {
                    _running = next;
                    break;
                }
            }
        }

        RaiseChanged();
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Revit turn queue listener failed", ex);
        }
    }

    private sealed class Ticket : IDisposable
    {
        private readonly RevitTurnQueue _queue;
        private int _released;

        public Ticket(RevitTurnQueue queue, string? owner, string label)
        {
            _queue = queue;
            Owner = owner;
            Label = label;
        }

        public string? Owner { get; }

        public string Label { get; }

        public TaskCompletionSource Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _queue.Release(this);
            }
        }
    }
}
