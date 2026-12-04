using RevitCopilot.Core.Accuracy;

namespace RevitCopilot.Plugin.Tools.Accuracy;

/// <summary>A straight wall of the checked level: its centreline in plan coordinates (inches) and thickness.</summary>
/// <param name="Id">Element id text.</param>
/// <param name="A">Centreline start.</param>
/// <param name="B">Centreline end.</param>
/// <param name="Thickness">Wall width (inches).</param>
/// <param name="TypeName">Wall type name.</param>
/// <param name="Basic">True for a basic wall (not curtain or stacked).</param>
internal sealed record ModelWall(string Id, Pt A, Pt B, double Thickness, string TypeName, bool Basic)
{
    /// <summary>Centreline length.</summary>
    public double Length => A.DistanceTo(B);

    /// <summary>Unit direction A -&gt; B.</summary>
    public Pt Direction => (B - A).Unit();

    /// <summary>Distance from <paramref name="p"/> to the centreline segment.</summary>
    public double Distance(Pt p) => Polygon.SegmentDistance(p, A, B);
}

/// <summary>A door's swing arc read from the family's plan symbol (plan coordinates, inches).</summary>
/// <param name="Hinge">Arc centre (the hinge).</param>
/// <param name="Middle">Middle of the arc (inside the room the leaf swings into).</param>
/// <param name="Radius">Arc radius (leaf width).</param>
internal sealed record ModelSwing(Pt Hinge, Pt Middle, double Radius);

/// <summary>A door, window or wall opening of the checked level (plan coordinates, inches).</summary>
/// <param name="Id">Element id text.</param>
/// <param name="Kind">door, window or opening (a wall opening without a family).</param>
/// <param name="HostId">Host wall id text, if any.</param>
/// <param name="Center">Insertion point (centre of the opening).</param>
/// <param name="Width">Width, when it could be read.</param>
/// <param name="Height">Height, when it could be read.</param>
/// <param name="Sill">Sill height above the level, when it could be read.</param>
/// <param name="TypeName">"Family: Type".</param>
/// <param name="Swing">The swing arc, when the family draws one in the level's floor plan.</param>
internal sealed record ModelOpening(string Id, string Kind, string? HostId, Pt Center, double? Width, double? Height, double? Sill, string TypeName, ModelSwing? Swing);

/// <summary>A placed room of the checked level (plan coordinates, inches).</summary>
/// <param name="Id">Element id text.</param>
/// <param name="Name">Room name.</param>
/// <param name="Number">Room number.</param>
/// <param name="Location">Room point.</param>
/// <param name="Area">Area (square inches); 0 = not enclosed.</param>
/// <param name="Clear">Bounding box of the room's boundary at the finish faces, null when not enclosed.</param>
internal sealed record ModelRoom(string Id, string Name, string Number, Pt Location, double Area, Box? Clear);

/// <summary>A stair starting on the checked level (plan coordinates, inches).</summary>
/// <param name="Id">Element id text.</param>
/// <param name="Box">Plan bounding box.</param>
/// <param name="Risers">Actual number of risers (null for old sketch stairs).</param>
/// <param name="Riser">Actual riser height.</param>
/// <param name="Tread">Actual tread depth.</param>
/// <param name="Height">Total rise.</param>
/// <param name="TopLevel">Top level name.</param>
internal sealed record ModelStair(string Id, Box? Box, int? Risers, double? Riser, double? Tread, double? Height, string? TopLevel);

/// <summary>What check_model read from one level of the Revit model (no Revit types; inches, plan coordinates).</summary>
internal sealed class ModelSnapshot
{
    /// <summary>The checked level's name.</summary>
    public required string LevelName { get; init; }

    /// <summary>The checked level's id text.</summary>
    public required string LevelId { get; init; }

    /// <summary>The plan floor compared with the level.</summary>
    public required PlanFloor Floor { get; init; }

    /// <summary>How the level / floor pair was chosen ("named like the floor", "storey 2" ...).</summary>
    public required string Pairing { get; init; }

    /// <summary>Project point (inches) of the plan's plot corner 0,0.</summary>
    public required Pt Origin { get; init; }

    /// <summary>The next storey level above (for the floor-to-floor height), or null.</summary>
    public string? NextLevelName { get; init; }

    /// <summary>Floor-to-floor height to <see cref="NextLevelName"/> (inches), or null.</summary>
    public double? FloorHeight { get; init; }

    /// <summary>True when a floor plan of the level exists (door swings can be read).</summary>
    public bool HasPlanView { get; init; }

    /// <summary>Straight walls.</summary>
    public List<ModelWall> Walls { get; } = [];

    /// <summary>Ids of curved walls (not checked).</summary>
    public List<string> CurvedWalls { get; } = [];

    /// <summary>Doors, windows and wall openings.</summary>
    public List<ModelOpening> Openings { get; } = [];

    /// <summary>Placed rooms.</summary>
    public List<ModelRoom> Rooms { get; } = [];

    /// <summary>Rooms of the level that are not placed.</summary>
    public int UnplacedRooms { get; set; }

    /// <summary>Stairs whose base is this level.</summary>
    public List<ModelStair> Stairs { get; } = [];

    /// <summary>Things that could not be read.</summary>
    public List<string> Notes { get; } = [];
}
