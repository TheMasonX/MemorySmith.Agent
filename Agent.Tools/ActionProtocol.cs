namespace Agent.Tools;

/// <summary>
/// Wire-protocol action names sent to the Node.js/Mineflayer adapter over WebSocket.
///
/// Each tool sets <see cref="Agent.Core.ActionData.Tool"/> to one of these constants
/// in its <c>ExecuteAsync</c> implementation. The WebSocket bridge forwards the value
/// as-is — it no longer lowercases the name (see ADR-010 in Data/Pages/decisions.md).
///
/// This makes the tool the single source of truth for its wire name and eliminates
/// the implicit lowercase-convention dependency.
/// </summary>
public static class ActionProtocol
{
    public const string Consume = "consume";
    public const string EquipArmor = "equipArmor";
    public const string Shelter = "buildShelter";
    /// <summary>Navigate the bot to (x, y, z). Node.js action: <c>move</c>.</summary>
    public const string Move = "move";

    /// <summary>Mine blocks of a given type near the bot. Node.js action: <c>mine</c>.</summary>
    public const string Mine = "mine";

    /// <summary>Place a block at (x, y, z). Node.js action: <c>place</c>.</summary>
    public const string Place = "place";

    /// <summary>Request current bot status (position, health, inventory). Node.js action: <c>status</c>.</summary>
    public const string Status = "status";

    /// <summary>Walk in a random nearby direction. Node.js action: <c>wander</c>.</summary>
    public const string Wander = "wander";

    /// <summary>Send a chat message in-game. Node.js action: <c>chat</c>.</summary>
    public const string Chat = "chat";

    /// <summary>Craft an item from inventory materials. Node.js action: <c>craft</c>.</summary>
    public const string Craft = "craft";

    /// <summary>Smelt an item in a nearby furnace. Node.js action: <c>smelt</c>.</summary>
    public const string Smelt = "smelt";

    /// <summary>Scan for a flat, buildable area near the bot. Node.js action: <c>findFlatArea</c>.</summary>
    public const string FindFlatArea = "findFlatArea";

    /// <summary>Sprint 40 P0-B: Find the nearest reachable block of a given type.
    /// Returns position + pathfinding distance. Node.js action: <c>findReachableBlock</c>.</summary>
    public const string FindReachableBlock = "findReachableBlock";

    /// <summary>Sprint 55 Wave B: Query blocks at a position or within a bounding box.
    /// Returns block names and types. Node.js action: <c>queryBlocks</c>.</summary>
    public const string QueryBlocks = "queryBlocks";

    /// <summary>Sprint 55 Wave B: Query nearby entities (mobs, players, items).
    /// Returns entity types, positions, and health. Node.js action: <c>queryEntities</c>.</summary>
    public const string QueryEntities = "queryEntities";

    /// <summary>Spatial block scan: lists nearest matching blocks with a harvest verdict
    /// so an explicit mine can target one of them. Node.js action: <c>scanBlocks</c>.</summary>
    public const string ScanBlocks = "scanBlocks";

    /// <summary>Read-only cube scan around the bot. Node.js action: <c>scanArea</c>.</summary>
    public const string ScanArea = "scanArea";

    /// <summary>Tosses items from the bot's inventory onto the ground. Node.js action: <c>dropItem</c>.</summary>
    public const string DropItem = "dropItem";

    /// <summary>Walks to a dropped item and waits for it to be collected. Node.js action: <c>pickUpItem</c>.</summary>
    public const string PickUpItem = "pickUpItem";
}
