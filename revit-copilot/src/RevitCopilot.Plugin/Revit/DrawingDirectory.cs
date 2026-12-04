using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Revit;

/// <summary>
/// Thrown when a chat's tool call needs its model to be the active one (views, selection) while another model is
/// active. The pipe handler then retries the call in the turn queue, which activates the chat's model first.
/// </summary>
public sealed class DrawingNotActiveException : ToolException
{
    /// <summary>Creates the exception.</summary>
    public DrawingNotActiveException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Ids for open Revit models (project documents, not linked models or families opened for editing count too), so each chat
/// tab stays bound to "its" model. Revit documents have no user data, so the ids live in a list keyed by
/// <see cref="Document.Equals(Document)"/> and are dropped when the document closes. API context only (the dispatcher).
/// </summary>
public static class DrawingDirectory
{
    private static readonly Lock Gate = new();
    private static readonly List<(Document Document, string Id)> Known = [];
    private static int _nextId;

    /// <summary>The id of <paramref name="document"/> (assigned on first use).</summary>
    public static string IdOf(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        lock (Gate)
        {
            Known.RemoveAll(k => !IsAlive(k.Document));
            foreach (var (known, id) in Known)
            {
                if (Same(known, document))
                {
                    return id;
                }
            }

            var next = "rvt-" + Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Known.Add((document, next));
            return next;
        }
    }

    /// <summary>Forgets a closing document.</summary>
    public static void Forget(Document document)
    {
        lock (Gate)
        {
            Known.RemoveAll(k => !IsAlive(k.Document) || Same(k.Document, document));
        }
    }

    /// <summary>Forgets the model <paramref name="id"/> (it closed), and any other document that is no longer valid.</summary>
    public static void Forget(string id)
    {
        lock (Gate)
        {
            Known.RemoveAll(k => !IsAlive(k.Document) || string.Equals(k.Id, id, StringComparison.Ordinal));
        }
    }

    /// <summary><paramref name="document"/> as a <see cref="DrawingRef"/>.</summary>
    public static DrawingRef Describe(Document document) => new(IdOf(document), Title(document));

    /// <summary>The active model, or null when none is open.</summary>
    public static DrawingRef? Active()
    {
        var app = RevitDispatcher.Current?.UiApplication;
        return app is null ? null : Active(app);
    }

    /// <summary>The active model of <paramref name="app"/>, or null when none is open.</summary>
    public static DrawingRef? Active(UIApplication app)
    {
        var document = app?.ActiveUIDocument?.Document;
        return document is null ? null : Describe(document);
    }

    /// <summary>Every open model (projects and families opened by the user; linked models excluded).</summary>
    public static IReadOnlyList<DrawingRef> All()
    {
        var app = RevitDispatcher.Current?.UiApplication;
        var list = new List<DrawingRef>();
        if (app is null)
        {
            return list;
        }

        foreach (Document document in app.Application.Documents)
        {
            if (!document.IsLinked)
            {
                list.Add(Describe(document));
            }
        }

        return list;
    }

    /// <summary>The open document with <paramref name="id"/>, or null when it was closed.</summary>
    public static Document? Find(string id)
    {
        var app = RevitDispatcher.Current?.UiApplication;
        return app is null ? null : Find(app, id);
    }

    /// <summary>The open document with <paramref name="id"/>, or null when it was closed.</summary>
    public static Document? Find(UIApplication app, string id)
    {
        ArgumentNullException.ThrowIfNull(app);
        Document? match = null;
        lock (Gate)
        {
            foreach (var (known, knownId) in Known)
            {
                if (string.Equals(knownId, id, StringComparison.Ordinal) && IsAlive(known))
                {
                    match = known;
                    break;
                }
            }
        }

        if (match is null)
        {
            return null;
        }

        foreach (Document document in app.Application.Documents)
        {
            if (Same(document, match))
            {
                return document;
            }
        }

        return null;
    }

    /// <summary>True when the model <paramref name="id"/> is the active one.</summary>
    public static bool IsActive(string id)
    {
        var app = RevitDispatcher.Current?.UiApplication;
        return app?.ActiveUIDocument?.Document is { } active && string.Equals(IdOf(active), id, StringComparison.Ordinal);
    }

    /// <summary>
    /// Makes <paramref name="drawing"/> the active model so the user sees the copilot work in it. Revit can change a
    /// model that is not active, so when switching is not possible (a new, unsaved model) the work goes on in the
    /// background and the result says so. Returns a sentence for the tool result, or null when it was active already.
    /// </summary>
    /// <exception cref="ToolException">The model was closed.</exception>
    public static Task<string?> ActivateAsync(RevitDispatcher dispatcher, DrawingRef drawing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(drawing);
        return dispatcher.InvokeAsync<string?>(
            app =>
            {
                var document = Find(app, drawing.Id)
                    ?? throw new ToolException(
                        $"The model '{drawing.Title}' that this chat works on was closed, so nothing was done. Tell the user; they can reopen it and start a new chat tab on it.");
                if (app.ActiveUIDocument?.Document is { } active && Same(active, document))
                {
                    return null;
                }

                var previous = app.ActiveUIDocument?.Document is { } before ? Title(before) : null;
                if (!string.IsNullOrEmpty(document.PathName) && !document.IsFamilyDocument)
                {
                    try
                    {
                        app.OpenAndActivateDocument(document.PathName);
                        CopilotLog.Info($"Switched Revit to '{drawing.Title}' for a chat (was '{previous ?? "none"}').");
                        return $"Revit switched to '{drawing.Title}', this chat's model.";
                    }
                    catch (Exception ex)
                    {
                        CopilotLog.Warn($"Could not activate '{drawing.Title}'", ex);
                    }
                }

                return $"'{drawing.Title}' (this chat's model) is not the active model in Revit; the copilot works on it in the background. Ask the user to switch to it to watch.";
            },
            cancellationToken);
    }

    /// <summary>The file name of the model ("House.rvt"), or its title when it was never saved.</summary>
    public static string Title(Document document)
    {
        try
        {
            return string.IsNullOrEmpty(document.PathName) ? document.Title : Path.GetFileName(document.PathName);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return document.Title;
        }
    }

    private static bool IsAlive(Document document)
    {
        try
        {
            return document.IsValidObject;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool Same(Document a, Document b)
    {
        try
        {
            return a.Equals(b);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
