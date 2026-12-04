using System.Reflection;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.McpBridge;

/// <summary>Glue between <see cref="BridgeToolService"/> and the official MCP C# SDK server.</summary>
public static class BridgeServer
{
    /// <summary>MCP server name reported in serverInfo.</summary>
    public const string ServerName = "revit";

    /// <summary>Instructions sent to MCP clients on initialize.</summary>
    public const string Instructions =
        "Builds and documents the model open in the user's Revit 2027 through the AI Copilot add-in. " +
        "1) Start with get_model_info: units, levels, active view, element counts, open models. Lengths are text with " +
        "units (\"12'6\" feet-inches; bare numbers are inches; \"3500mm\"), points \"x,y\" (x east, y north), levels, " +
        "types and views by name or id. " +
        "2) Build with create_elements (levels, walls by centreline, doors and windows in their walls, floors, roofs, " +
        "rooms, stairs, components, lines, text), edit with modify_elements, set_parameters and create_types. Every call " +
        "is one undo step (all or nothing) and returns the created / changed ids and Revit's warnings. " +
        "3) Document with create_views, add_dimensions, tag_elements, create_sheets, plan_drawing_set and " +
        "create_drawing_set; elevations and sections are views of the model, never drawn by hand. " +
        "4) Check your work like an architect: capture_view returns a picture of any view (PNG), list_elements, " +
        "get_element, list_types and list_views return exact data, validate_plan and check_model compare the model with " +
        "the plan. Look after every major stage and fix what is wrong before continuing. " +
        "5) undo reverts your last calls. Deleting elements, restoring a checkpoint and exporting a PDF ask the user " +
        "first. If tools report that Revit is not reachable, call revit_status. " +
        "6) Learn: recall_knowledge before building and follow the user's rules and style; remember_rule when the user " +
        "corrects you or states a preference, save_recipe after a stage works, save_lesson after fixing a mistake, " +
        "learn_style_from_model on the user's own finished model (local Markdown files the user can edit). " +
        "7) Also: pick_point / get_selection / select_elements (the user's clicks and selection), create_checkpoint / " +
        "restore_checkpoint / get_resume_info (recovery), and the services and presentation tools (see their descriptions).";

    /// <summary>Bridge version (assembly informational version).</summary>
    public static string Version { get; } =
        typeof(BridgeServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    /// <summary>Creates the MCP server options with tools/list and tools/call handlers backed by <paramref name="service"/>.</summary>
    public static McpServerOptions CreateOptions(BridgeToolService service) => new()
    {
        ServerInfo = new Implementation { Name = ServerName, Version = Version },
        ServerInstructions = Instructions,
        Capabilities = new ServerCapabilities { Tools = new ToolsCapability { ListChanged = true } },
        Handlers = new McpServerHandlers
        {
            ListToolsHandler = async (request, cancellationToken) =>
            {
                var tools = await service.ListToolsAsync(cancellationToken).ConfigureAwait(false);
                return new ListToolsResult { Tools = [.. tools.Select(ToMcpTool)] };
            },
            CallToolHandler = async (request, cancellationToken) =>
            {
                var name = request.Params?.Name ?? throw new McpProtocolException("Missing tool name.", McpErrorCode.InvalidParams);
                var arguments = BridgeToolService.ToJsonObject(request.Params.Arguments);
                var result = await service.CallToolAsync(name, arguments, cancellationToken).ConfigureAwait(false);
                return ToMcpResult(result);
            },
        },
    };

    /// <summary>Creates the server on <paramref name="transport"/> and wires tools/list_changed notifications.</summary>
    public static McpServer Create(ITransport transport, BridgeToolService service, RevitLink link)
    {
        var server = McpServer.Create(transport, CreateOptions(service));
        link.ToolsChanged += reason =>
        {
            if (service.IsListStale(reason))
            {
                _ = NotifyToolsChangedAsync(server);
            }
        };
        return server;
    }

    /// <summary>
    /// Maps a bridge result to MCP: one text block (the JSON result without image data) followed by one image block
    /// per image; isError is kept.
    /// </summary>
    public static CallToolResult ToMcpResult(BridgeCallResult result)
    {
        var content = new List<ContentBlock>(1 + result.Images.Count) { new TextContentBlock { Text = result.Text } };
        foreach (var image in result.Images)
        {
            // Data holds the base64 text as UTF-8 bytes (the SDK writes it into the JSON as is); base64 is pure ASCII.
            content.Add(new ImageContentBlock { Data = Encoding.ASCII.GetBytes(image.Base64Data), MimeType = image.MimeType });
        }

        return new CallToolResult { Content = content, IsError = result.IsError };
    }

    /// <summary>Maps a Revit tool definition to an MCP tool.</summary>
    public static Tool ToMcpTool(ToolDefinition definition) => new()
    {
        Name = definition.Name,
        Title = definition.Title,
        Description = definition.Description,
        InputSchema = JsonSerializer.SerializeToElement(definition.InputSchema),
        Annotations = new ToolAnnotations
        {
            Title = definition.Title,
            ReadOnlyHint = definition.Risk == ToolRisk.Read,
            DestructiveHint = definition.Risk == ToolRisk.Destructive,
            OpenWorldHint = false,
        },
    };

    private static async Task NotifyToolsChangedAsync(McpServer server)
    {
        try
        {
            await server.SendNotificationAsync(NotificationMethods.ToolListChangedNotification, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The client may not be initialized yet or already gone.
            CopilotLog.Info("tools/list_changed not sent: " + ex.Message);
        }
    }
}
