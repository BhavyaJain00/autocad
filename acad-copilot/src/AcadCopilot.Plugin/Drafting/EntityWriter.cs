using System.Globalization;
using AcadCopilot.Core.Diagnostics;
using AcadCopilot.Core.Drafting;
using AcadCopilot.Core.Tools;
using AcadCopilot.Plugin.Acad;
using AcadCopilot.Plugin.Inspect;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AcadRuntime = Autodesk.AutoCAD.Runtime;

namespace AcadCopilot.Plugin.Drafting;

/// <summary>What a draw_entities call created.</summary>
/// <param name="ItemIds">The entity of each item, in item order.</param>
/// <param name="LayersCreated">Names of the layers that were created.</param>
/// <param name="LayersUsed">Names of the layers the new objects are on.</param>
/// <param name="CountsByType">Number of objects per DXF type (LINE, LWPOLYLINE, TEXT, DIMENSION ...).</param>
/// <param name="Extents">World XY extents of the new objects, or null when none could be measured.</param>
/// <param name="OneUndoStep">True when the call is one undo step the undo tool can take back.</param>
/// <param name="Warnings">Notes for the AI (paper space, UCS, hidden layers, undo).</param>
internal sealed record DrawnEntities(
    IReadOnlyList<ObjectId> ItemIds,
    IReadOnlyList<string> LayersCreated,
    IReadOnlyList<string> LayersUsed,
    IReadOnlyDictionary<string, int> CountsByType,
    PlanBox? Extents,
    bool OneUndoStep,
    IReadOnlyList<string> Warnings);

/// <summary>
/// The AutoCAD side of draw_entities: creates the checked items of a <see cref="DrawEntitiesRequest"/> directly in model
/// space through the database API, all or nothing. Main thread only (inside the dispatcher).
/// <para><b>One undo step.</b> Everything happens under ONE document lock taken with a command name
/// (<see cref="UndoName"/>), in ONE transaction: AutoCAD records the lock as one command for undo, so AutoCAD's U (and
/// the undo tool, which types U and checks that it removed these objects) takes the whole call back. The call is
/// registered in <see cref="DraftingHistory"/> like a run_commands call; its own changes happen inside
/// <see cref="DraftingHistory.Suspend"/>, held across the commit and the release of the lock, so they never count as
/// foreign changes. (ToolContext.WriteAsync cannot be used for this: the suspension must cover the commit, which happens
/// after the write callback returns.)</para>
/// <para><b>All or nothing.</b> First everything the drawing must provide is resolved without changing anything (layers
/// to create, loaded linetypes, text styles, blocks and their attribute tags); any problem stops the call. Then the
/// layers and objects are created; if AutoCAD refuses any item, the transaction is aborted and nothing is left behind.</para>
/// </summary>
internal static class EntityWriter
{
    /// <summary>The command name of the document lock, shown by AutoCAD for this undo step.</summary>
    public const string UndoName = "AICOPILOT_DRAW";

    private const int MaxNamesListed = 25;

    /// <summary>
    /// Creates <paramref name="request"/>'s items in <paramref name="document"/>'s model space as one undo step, shows them
    /// when "Follow the AI's drawing" is on, and records the call for the undo tool. Main thread.
    /// </summary>
    /// <exception cref="ToolException">Something the AI can fix (a missing block, style or linetype, an item AutoCAD
    /// refused); nothing was drawn.</exception>
    /// <exception cref="AcadBusyException">The drawing could not be locked.</exception>
    public static DrawnEntities Draw(Document document, DrawEntitiesRequest request, AcadDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (document.IsReadOnly)
        {
            throw new ToolException($"The drawing '{System.IO.Path.GetFileName(document.Name)}' is open read-only; it cannot be changed. Nothing was drawn.");
        }

        var database = document.Database;
        var warnings = new List<string>();
        var undoctl = AcadInput.GetInt("UNDOCTL");
        var oneUndoStep = true;
        if ((undoctl & 1) == 0)
        {
            oneUndoStep = false;
            warnings.Add("UNDO is turned off in AutoCAD (UNDOCTL 0), so this call cannot be undone.");
        }
        else if ((undoctl & 2) != 0)
        {
            oneUndoStep = false;
            warnings.Add("UNDO is limited to one step in AutoCAD (UNDO Control One), so the undo tool cannot take this call back.");
        }
        else if ((undoctl & 8) != 0)
        {
            oneUndoStep = false;
            warnings.Add("An UNDO group is open in AutoCAD, so this call joined it and the undo tool cannot take it back on its own.");
        }

        if (!database.TileMode)
        {
            warnings.Add("A layout tab is active: the objects were added to model space (they show on this layout only through a viewport).");
        }

        if (AcadInput.GetInt("WORLDUCS") == 0)
        {
            warnings.Add("The current UCS is not the World UCS: draw_entities points are World coordinates, while run_commands types in the current UCS.");
        }

        // Check what the drawing must provide before locking: a call refused here leaves no (empty) undo step behind.
        Check(document, request);
        DraftingHistory.Instance.Watch(document);
        using var ownChanges = DraftingHistory.Instance.Suspend();
        Written written;
        using (LockForUndo(document))
        {
            using var transaction = database.TransactionManager.StartTransaction();
            written = Write(database, transaction, request, warnings);
            transaction.Commit();
        }

        var entityIds = written.ItemIds;
        if (entityIds.Count > 0 && ViewFollow.IsEnabled() && ViewFollow.FrameCreated(document, entityIds, dispatcher) is { } framed)
        {
            CopilotLog.Info($"draw_entities '{request.Title}': {framed}.");
        }

        if (oneUndoStep && entityIds.Count > 0)
        {
            DraftingHistory.Instance.Add(new RunRecord
            {
                Database = database.UnmanagedObject,
                Title = request.Title,
                ForeignChangesAtEnd = DraftingHistory.Instance.ForeignChanges(database),
                Created = [.. entityIds, .. written.LayerIds],
                OneUndoStep = true,
            });
        }

        return new DrawnEntities(entityIds, written.LayersCreated, written.LayersUsed, written.CountsByType, written.Extents, oneUndoStep, warnings);
    }

    /// <summary>
    /// Checks, without changing anything, that the drawing has everything <paramref name="request"/> needs (loaded
    /// linetypes, text styles, blocks and their attribute tags). Main thread.
    /// </summary>
    /// <exception cref="ToolException">Every problem found; nothing should be drawn.</exception>
    public static void Check(Document document, DrawEntitiesRequest request)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(request);
        var database = document.Database;
        using var transaction = database.TransactionManager.StartOpenCloseTransaction();
        Resolve(database, transaction, request, []);
        transaction.Commit();
    }

    // Locks the document with a command name, so the changes made under the lock are one named undo step.
    private static DocumentLock LockForUndo(Document document)
    {
        try
        {
            return document.LockDocument(DocumentLockMode.Write, UndoName, UndoName, false);
        }
        catch (AcadRuntime.Exception ex) when (ex.ErrorStatus == AcadRuntime.ErrorStatus.LockViolation)
        {
            throw new AcadBusyException(
                "AutoCAD is busy: the drawing is locked by the active command. Cancel the command (cancel_command) and try again.");
        }
    }

    private sealed record Written(
        IReadOnlyList<ObjectId> ItemIds,
        IReadOnlyList<ObjectId> LayerIds,
        IReadOnlyList<string> LayersCreated,
        IReadOnlyList<string> LayersUsed,
        IReadOnlyDictionary<string, int> CountsByType,
        PlanBox? Extents);

    // Names resolved before anything is created.
    private sealed class Resolved
    {
        public Dictionary<string, ObjectId> Layers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> LayersToCreate { get; } = [];

        public Dictionary<string, ObjectId> Linetypes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, TextStyleTableRecord> Styles { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, BlockTableRecord> Blocks { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, List<AttributeDefinition>> BlockAttributes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public TextStyleTableRecord CurrentStyle { get; set; } = null!;
    }

    private static Written Write(Database database, Transaction transaction, DrawEntitiesRequest request, List<string> warnings)
    {
        var resolved = Resolve(database, transaction, request, warnings);
        var layerIds = new List<ObjectId>();
        var layersCreated = new List<string>();
        foreach (var name in resolved.LayersToCreate)
        {
            var id = CreateLayer(database, transaction, name, warnings);
            resolved.Layers[name] = id;
            layerIds.Add(id);
            layersCreated.Add(StandardLayer.Find(name)?.Name ?? name);
        }

        var space = (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForWrite);
        var ids = new List<ObjectId>(request.Items.Count);
        var hatches = new ObjectIdCollection();
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var layersUsed = new List<string>();
        var boxes = new List<PlanBox>();
        var errors = new List<string>();
        foreach (var item in request.Items)
        {
            try
            {
                var entity = Create(database, transaction, space, item, resolved);
                ids.Add(entity.ObjectId);
                if (item.Kind == DrawKind.Hatch)
                {
                    hatches.Add(entity.ObjectId);
                }

                var type = entity.GetRXClass().DxfName is { Length: > 0 } dxf ? dxf : entity.GetType().Name.ToUpperInvariant();
                counts[type] = counts.TryGetValue(type, out var n) ? n + 1 : 1;
                if (!layersUsed.Contains(entity.Layer, StringComparer.OrdinalIgnoreCase))
                {
                    layersUsed.Add(entity.Layer);
                }

                if (BoxOf(entity) is { } box)
                {
                    boxes.Add(box);
                }
            }
            catch (Exception ex) when (ex is AcadRuntime.Exception or ArgumentException or InvalidOperationException)
            {
                var status = ex is AcadRuntime.Exception acad ? acad.ErrorStatus.ToString() : ex.GetType().Name;
                errors.Add($"{item.Label}: AutoCAD could not create it ({status}){Hint(item)}.");
            }
        }

        if (errors.Count > 0)
        {
            // Throwing aborts the transaction: nothing of this call stays in the drawing.
            throw new ToolException("Nothing was drawn: " + string.Join(" ", errors.Take(20)) + (errors.Count > 20 ? $" ... and {errors.Count - 20} more." : string.Empty));
        }

        if (hatches.Count > 0)
        {
            // Like HATCH with its draw order "behind": the fills never cover the linework.
            var order = (DrawOrderTable)transaction.GetObject(space.DrawOrderTableId, OpenMode.ForWrite);
            order.MoveToBottom(hatches);
        }

        return new Written(ids, layerIds, layersCreated, layersUsed, counts, ViewFraming.Union(boxes));
    }

    // Everything the drawing must provide, without changing it; throws a ToolException listing every problem.
    private static Resolved Resolve(Database database, Transaction transaction, DrawEntitiesRequest request, List<string> warnings)
    {
        var resolved = new Resolved();
        var problems = new List<string>();

        var layers = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForRead);
        foreach (var name in request.Layers)
        {
            if (!layers.Has(name))
            {
                resolved.LayersToCreate.Add(name);
                continue;
            }

            var id = layers[name];
            resolved.Layers[name] = id;
            var record = (LayerTableRecord)transaction.GetObject(id, OpenMode.ForRead);
            if (record.IsOff || record.IsFrozen)
            {
                warnings.Add($"Layer {record.Name} is {(record.IsFrozen ? "frozen" : "off")}, so its new objects are not visible; turn it on/thaw it with -LAYER if they should show.");
            }
            else if (record.IsLocked)
            {
                warnings.Add($"Layer {record.Name} is locked: its new objects show but commands cannot change them until it is unlocked.");
            }
        }

        var linetypes = (LinetypeTable)transaction.GetObject(database.LinetypeTableId, OpenMode.ForRead);
        foreach (var group in request.Items.Where(i => i.Linetype is not null and not "ByLayer" and not "ByBlock").GroupBy(i => i.Linetype!, StringComparer.OrdinalIgnoreCase))
        {
            if (linetypes.Has(group.Key))
            {
                resolved.Linetypes[group.Key] = linetypes[group.Key];
            }
            else
            {
                problems.Add($"Linetype '{group.Key}' ({Items(group)}) is not loaded; loaded: {Names(linetypes, transaction)}. Load it first with run_commands -LINETYPE [\"L\",\"{group.Key}\",\"\",\"\"], or leave linetype out (ByLayer).");
            }
        }

        var styles = (TextStyleTable)transaction.GetObject(database.TextStyleTableId, OpenMode.ForRead);
        resolved.CurrentStyle = (TextStyleTableRecord)transaction.GetObject(database.Textstyle, OpenMode.ForRead);
        foreach (var group in request.Items.Where(i => i.Style is not null).GroupBy(i => i.Style!, StringComparer.OrdinalIgnoreCase))
        {
            if (styles.Has(group.Key) && transaction.GetObject(styles[group.Key], OpenMode.ForRead) is TextStyleTableRecord { IsShapeFile: false } style)
            {
                resolved.Styles[group.Key] = style;
            }
            else
            {
                problems.Add($"Text style '{group.Key}' ({Items(group)}) does not exist; styles in the drawing: {Names(styles, transaction, skipShapes: true)}. Use one of them or leave style out (current style {resolved.CurrentStyle.Name}).");
            }
        }

        if (request.Items.Any(i => i.Kind is DrawKind.Text or DrawKind.MText && (i.Style is null ? resolved.CurrentStyle : resolved.Styles.GetValueOrDefault(i.Style)) is { Annotative: AnnotativeStates.True }))
        {
            warnings.Add("An annotative text style is used: draw_entities makes plain (not annotative) text at the model-space height given.");
        }

        var blocks = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForRead);
        foreach (var group in request.Items.Where(i => i.Kind == DrawKind.Insert).GroupBy(i => i.BlockName!, StringComparer.OrdinalIgnoreCase))
        {
            if (!blocks.Has(group.Key))
            {
                problems.Add($"Block '{group.Key}' ({Items(group)}) is not defined in this drawing. Load it first: insert_symbol_library for the electrical / plumbing symbols, or -INSERT a drawing file with run_commands; list_entities with type INSERT shows the blocks in use.");
                continue;
            }

            var block = (BlockTableRecord)transaction.GetObject(blocks[group.Key], OpenMode.ForRead);
            if (block.IsLayout || block.IsAnonymous || block.IsFromExternalReference || block.IsFromOverlayReference)
            {
                problems.Add($"Block '{group.Key}' ({Items(group)}) is a layout, anonymous or external-reference block and cannot be inserted here.");
                continue;
            }

            var definitions = new List<AttributeDefinition>();
            if (block.HasAttributeDefinitions)
            {
                foreach (ObjectId id in block)
                {
                    if (transaction.GetObject(id, OpenMode.ForRead) is AttributeDefinition { Constant: false } definition)
                    {
                        definitions.Add(definition);
                    }
                }
            }

            resolved.Blocks[group.Key] = block;
            resolved.BlockAttributes[group.Key] = definitions;
            foreach (var item in group)
            {
                var unknown = item.Attributes.Where(a => !definitions.Any(d => d.Tag.Equals(a.Tag, StringComparison.OrdinalIgnoreCase))).Select(a => a.Tag).ToList();
                if (unknown.Count > 0)
                {
                    var tags = definitions.Count == 0 ? "it has no attributes" : "its tags: " + string.Join(", ", definitions.Select(d => d.Tag).Distinct(StringComparer.OrdinalIgnoreCase));
                    problems.Add($"{item.Label}: block {block.Name} has no attribute {string.Join(", ", unknown)} ({tags}).");
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new ToolException("Nothing was drawn: " + string.Join(" ", problems));
        }

        return resolved;
    }

    private static ObjectId CreateLayer(Database database, Transaction transaction, string name, List<string> warnings)
    {
        try
        {
            SymbolUtilityServices.ValidateSymbolName(name, false);
        }
        catch (AcadRuntime.Exception)
        {
            throw new ToolException($"Nothing was drawn: '{name}' is not a valid layer name.");
        }

        var standard = StandardLayer.Find(name);
        var record = new LayerTableRecord
        {
            Name = standard?.Name ?? name, // "a-wall" becomes the standard A-WALL
            Color = Color.FromColorIndex(ColorMethod.ByAci, standard?.Color ?? 7),
            IsPlottable = true,
        };
        if (standard is not null)
        {
            record.LineWeight = (LineWeight)standard.Lineweight;
            record.Description = standard.Description;
            if (LoadedLinetype(database, transaction, standard.Linetype, warnings) is { } linetype)
            {
                record.LinetypeObjectId = linetype;
            }
        }

        var table = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForWrite);
        var id = table.Add(record);
        transaction.AddNewlyCreatedDBObject(record, true);
        return id;
    }

    // A linetype of a standard layer: loaded from acad.lin when missing (like apply_drawing_template); null = Continuous.
    private static ObjectId? LoadedLinetype(Database database, Transaction transaction, string name, List<string> warnings)
    {
        if (string.Equals(name, "Continuous", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var table = (LinetypeTable)transaction.GetObject(database.LinetypeTableId, OpenMode.ForRead);
        if (!table.Has(name))
        {
            try
            {
                database.LoadLineTypeFile(name, "acad.lin");
            }
            catch (AcadRuntime.Exception ex)
            {
                warnings.Add($"Linetype {name} could not be loaded from acad.lin ({ex.ErrorStatus}); the new layer uses Continuous.");
                return null;
            }

            table = (LinetypeTable)transaction.GetObject(database.LinetypeTableId, OpenMode.ForRead);
        }

        return table.Has(name) ? table[name] : null;
    }

    private static Entity Create(Database database, Transaction transaction, BlockTableRecord space, DrawItem item, Resolved resolved)
    {
        switch (item.Kind)
        {
            case DrawKind.Line:
                return Append(database, transaction, space, item, resolved, new Line(P3(item.Points[0]), P3(item.Points[1])));

            case DrawKind.Polyline or DrawKind.Rectangle:
                var polyline = new Polyline(item.Points.Count);
                for (var i = 0; i < item.Points.Count; i++)
                {
                    polyline.AddVertexAt(i, P2(item.Points[i]), 0, item.Width, item.Width);
                }

                polyline.Closed = item.Closed;
                return Append(database, transaction, space, item, resolved, polyline);

            case DrawKind.Circle:
                return Append(database, transaction, space, item, resolved, new Circle(P3(item.Center), Vector3d.ZAxis, item.Radius));

            case DrawKind.Arc:
                return Append(database, transaction, space, item, resolved, new Arc(P3(item.Center), item.Radius, Radians(item.StartAngle), Radians(item.EndAngle)));

            case DrawKind.Text:
                return CreateText(database, transaction, space, item, resolved);

            case DrawKind.MText:
                var style = StyleOf(item, resolved);
                var mtext = new MText();
                mtext.SetDatabaseDefaults(database);
                mtext.TextStyleId = style.ObjectId;
                mtext.TextHeight = HeightOf(item, style, database);
                mtext.Attachment = (AttachmentPoint)item.Attachment;
                mtext.Location = P3(item.At);
                mtext.Width = item.Width;
                mtext.Rotation = Radians(item.Rotation);
                mtext.Contents = item.Text;
                return Append(database, transaction, space, item, resolved, mtext, defaults: false);

            case DrawKind.Dimension or DrawKind.AlignedDimension:
                return CreateDimension(database, transaction, space, item, resolved);

            case DrawKind.Hatch:
                return CreateHatch(database, transaction, space, item, resolved);

            default:
                return CreateInsert(database, transaction, space, item, resolved);
        }
    }

    private static Entity CreateText(Database database, Transaction transaction, BlockTableRecord space, DrawItem item, Resolved resolved)
    {
        var style = StyleOf(item, resolved);
        var text = new DBText();
        text.SetDatabaseDefaults(database);
        text.TextStyleId = style.ObjectId;
        text.Height = HeightOf(item, style, database);
        text.WidthFactor = style.XScale > 0 ? style.XScale : 1;
        text.Oblique = style.ObliquingAngle;
        text.TextString = item.Text;
        text.Rotation = Radians(item.Rotation);
        text.HorizontalMode = (TextHorizontalMode)item.HorizontalMode;
        text.VerticalMode = (TextVerticalMode)item.VerticalMode;
        var position = P3(item.At);
        text.Position = position;
        var baseLeft = item.HorizontalMode == 0 && item.VerticalMode == 0;
        if (!baseLeft)
        {
            text.AlignmentPoint = position;
        }

        Append(database, transaction, space, item, resolved, text, defaults: false);
        if (!baseLeft)
        {
            // Computes Position from the alignment point now (otherwise only at the next regen).
            text.AdjustAlignment(database);
        }

        return text;
    }

    private static Entity CreateDimension(Database database, Transaction transaction, BlockTableRecord space, DrawItem item, Resolved resolved)
    {
        var from = P3(item.Points[0]);
        var to = P3(item.Points[1]);
        var dimLine = P3(item.DimLine);
        var text = item.Text ?? string.Empty;
        Dimension dimension = item.Kind == DrawKind.AlignedDimension
            ? new AlignedDimension(from, to, dimLine, text, database.Dimstyle)
            : new RotatedDimension(Radians(item.Rotation), from, to, dimLine, text, database.Dimstyle);
        dimension.SetDatabaseDefaults(database);
        dimension.DimensionStyle = database.Dimstyle;
        try
        {
            // Like DIMLINEAR: the current dimension variables (overrides of the current style included) apply.
            using var current = database.GetDimstyleData();
            dimension.SetDimstyleData(current);
        }
        catch (AcadRuntime.Exception ex)
        {
            CopilotLog.Warn("draw_entities: the current dimension variables could not be applied to a dimension", ex);
        }

        Append(database, transaction, space, item, resolved, dimension, defaults: false);
        try
        {
            dimension.RecomputeDimensionBlock(true);
        }
        catch (AcadRuntime.Exception ex)
        {
            CopilotLog.Warn("draw_entities: a dimension block could not be computed now (AutoCAD does it at the next regen)", ex);
        }

        return dimension;
    }

    private static Entity CreateHatch(Database database, Transaction transaction, BlockTableRecord space, DrawItem item, Resolved resolved)
    {
        var hatch = new Hatch();
        hatch.SetDatabaseDefaults(database);
        hatch.Normal = Vector3d.ZAxis;
        hatch.Elevation = 0;
        Append(database, transaction, space, item, resolved, hatch, defaults: false);
        hatch.Associative = false;
        if (!string.Equals(item.Pattern, "SOLID", StringComparison.OrdinalIgnoreCase))
        {
            // Scale and angle must be set before the pattern is (they are baked into its lines).
            hatch.PatternScale = item.Scale;
            hatch.PatternAngle = Radians(item.Angle);
        }

        hatch.SetHatchPattern(HatchPatternType.PreDefined, item.Pattern);
        var vertices = new Point2dCollection();
        var bulges = new DoubleCollection();
        foreach (var point in item.Points)
        {
            vertices.Add(P2(point));
            bulges.Add(0);
        }

        vertices.Add(P2(item.Points[0])); // a polyline loop is closed by repeating its first vertex
        bulges.Add(0);
        hatch.AppendLoop(HatchLoopTypes.External | HatchLoopTypes.Polyline, vertices, bulges);
        hatch.EvaluateHatch(true);
        return hatch;
    }

    private static Entity CreateInsert(Database database, Transaction transaction, BlockTableRecord space, DrawItem item, Resolved resolved)
    {
        var block = resolved.Blocks[item.BlockName!];
        var scale = item.Scale * UnitFactor(block, database);
        var reference = new BlockReference(P3(item.At), block.ObjectId);
        reference.SetDatabaseDefaults(database);
        reference.ScaleFactors = new Scale3d(scale);
        reference.Rotation = Radians(item.Rotation);
        Append(database, transaction, space, item, resolved, reference, defaults: false);
        foreach (var definition in resolved.BlockAttributes[item.BlockName!])
        {
            var attribute = new AttributeReference();
            attribute.SetAttributeFromBlock(definition, reference.BlockTransform);
            if (item.Attributes.FirstOrDefault(a => a.Tag.Equals(definition.Tag, StringComparison.OrdinalIgnoreCase)) is { } value)
            {
                attribute.TextString = value.Value;
            }

            reference.AttributeCollection.AppendAttribute(attribute);
            transaction.AddNewlyCreatedDBObject(attribute, true);
            if (attribute.IsMTextAttribute)
            {
                attribute.UpdateMTextAttribute();
            }
            else if (attribute.Justify != AttachmentPoint.BaseLeft)
            {
                attribute.AdjustAlignment(database);
            }
        }

        return reference;
    }

    // -INSERT scales a block drawn in other units (its INSUNITS) to the drawing's units; so does this.
    private static double UnitFactor(BlockTableRecord block, Database database)
    {
        try
        {
            if (block.Units != UnitsValue.Undefined && database.Insunits != UnitsValue.Undefined && block.Units != database.Insunits)
            {
                var factor = UnitsConverter.GetConversionFactor(block.Units, database.Insunits);
                return factor > 0 && double.IsFinite(factor) ? factor : 1;
            }
        }
        catch (AcadRuntime.Exception)
        {
            // Unknown units: no scaling.
        }

        return 1;
    }

    // Sets the item's layer, colour and linetype, then adds the entity to model space and the transaction.
    private static Entity Append(Database database, Transaction transaction, BlockTableRecord space, DrawItem item, Resolved resolved, Entity entity, bool defaults = true)
    {
        if (defaults)
        {
            entity.SetDatabaseDefaults(database); // current layer, colour, linetype ... like a command would use
        }

        if (item.Layer is { } layer)
        {
            entity.LayerId = resolved.Layers[layer];
        }

        if (item.Color is { } color)
        {
            entity.Color = color.Kind switch
            {
                DrawColorKind.ByLayer => Color.FromColorIndex(ColorMethod.ByLayer, 256),
                DrawColorKind.ByBlock => Color.FromColorIndex(ColorMethod.ByBlock, 0),
                DrawColorKind.Index => Color.FromColorIndex(ColorMethod.ByAci, color.Index),
                _ => Color.FromRgb(color.Rgb.R, color.Rgb.G, color.Rgb.B),
            };
        }

        if (item.Linetype is { } linetype)
        {
            if (linetype is "ByLayer" or "ByBlock")
            {
                entity.Linetype = linetype;
            }
            else
            {
                entity.LinetypeId = resolved.Linetypes[linetype];
            }
        }

        space.AppendEntity(entity);
        transaction.AddNewlyCreatedDBObject(entity, true);
        return entity;
    }

    private static TextStyleTableRecord StyleOf(DrawItem item, Resolved resolved) =>
        item.Style is { } name ? resolved.Styles[name] : resolved.CurrentStyle;

    // The given height, else the style's fixed height, else TEXTSIZE (what TEXT and MTEXT would use).
    private static double HeightOf(DrawItem item, TextStyleTableRecord style, Database database) =>
        item.Height ?? (style.TextSize > 0 ? style.TextSize : database.Textsize > 0 ? database.Textsize : 2.5);

    private static string Hint(DrawItem item) => item.Kind switch
    {
        DrawKind.Hatch => $": check the pattern name '{item.Pattern}' (acad.pat: SOLID, ANSI31, ANSI37, AR-CONC, AR-SAND, EARTH ...) and that the boundary does not cross itself",
        DrawKind.Insert => $": check block {item.BlockName}",
        DrawKind.Text or DrawKind.MText => ": check the text, its height and style",
        _ => string.Empty,
    };

    private static PlanBox? BoxOf(Entity entity)
    {
        try
        {
            return entity.Bounds is { } bounds
                ? PlanBox.FromCorners(bounds.MinPoint.X, bounds.MinPoint.Y, bounds.MaxPoint.X, bounds.MaxPoint.Y)
                : null;
        }
        catch (Exception ex) when (ex is AcadRuntime.Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Items(IEnumerable<DrawItem> items)
    {
        var indexes = items.Select(i => i.Index).ToList();
        var shown = string.Join(", ", indexes.Take(8).Select(i => i.ToString(CultureInfo.InvariantCulture)));
        return (indexes.Count == 1 ? "item " : "items ") + shown + (indexes.Count > 8 ? " ..." : string.Empty);
    }

    private static string Names(SymbolTable table, Transaction transaction, bool skipShapes = false)
    {
        var names = new List<string>();
        foreach (ObjectId id in table)
        {
            if (transaction.GetObject(id, OpenMode.ForRead) is SymbolTableRecord record && !(skipShapes && record is TextStyleTableRecord { IsShapeFile: true }) && record.Name.Length > 0)
            {
                names.Add(record.Name);
            }
        }

        return names.Count == 0
            ? "none"
            : string.Join(", ", names.Take(MaxNamesListed)) + (names.Count > MaxNamesListed ? $" (and {names.Count - MaxNamesListed} more)" : string.Empty);
    }

    private static Point3d P3(DrawPoint point) => new(point.X, point.Y, 0);

    private static Point2d P2(DrawPoint point) => new(point.X, point.Y);

    private static double Radians(double degrees) => degrees * Math.PI / 180;
}
