using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using PluginSdk.Commands;
using PluginSdk.Config;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ObjectBuilders;
using VRage.Plugins;

namespace BlockLimitsProbe;

// Test hooks of the Block Limits suite: the cross-plugin API, the plugin's own
// counts, and its config swapped at runtime. Reaches Block Limits by reflection,
// so it needs no build dependency on it.
public class Probe : IPlugin
{
    public void Init(object gameInstance) =>
        ServerCommands.Register(Assembly.GetExecutingAssembly(), typeof(ProbeCommands));

    public void Update() => Bench.Update();

    public void Dispose() { }
}

[CommandRoot("blprobe", "BlockLimitsProbe", "Block Limits test hooks")]
public sealed class ProbeCommands : CommandModule
{
    private static Assembly BlockLimits =>
        AppDomain
            .CurrentDomain.GetAssemblies()
            .First(a => a.GetType("BlockLimits.PluginApi.Limits") != null);

    private static object Plugin =>
        BlockLimits.GetType("ServerPlugin.Plugin").GetProperty("Instance").GetValue(null);

    private static object Service => Plugin.GetType().GetProperty("Limits").GetValue(Plugin);

    [Command("reload", "Loads BlockLimits.cfg into the running plugin.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Reload()
    {
        object live = Plugin.GetType().GetProperty("PluginConfig").GetValue(Plugin);
        Type type = live.GetType();
        string path = Path.Combine(MyFileSystem.UserDataPath, "BlockLimits.cfg");
        object loaded = typeof(ConfigStorage)
            .GetMethod(nameof(ConfigStorage.LoadXml))
            .MakeGenericMethod(type)
            .Invoke(null, new object[] { path });

        foreach (
            PropertyInfo property in type.GetProperties(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )
        )
        {
            if (property.CanRead && property.CanWrite)
                property.SetValue(live, property.GetValue(loaded));
        }

        Service.GetType().GetMethod("Recalculate").Invoke(Service, null);
        return "Probe: config reloaded";
    }

    [Command("lookup", "The config editor's block search, the way the Quasar agent runs it.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Lookup(string query)
    {
        Type config = Plugin.GetType().GetProperty("PluginConfig").PropertyType;
        IReadOnlyList<LookupItem> items = ConfigLookups.Query(config, "blocks", query, ConfigLookups.MaxLimit);
        return "Probe lookup: " + string.Join(" ", items.Select(item => item.Value));
    }

    [Command("report", "BuildLimitReport of any identity.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Report(long identityId) =>
        "Probe report: "
        + Service
            .GetType()
            .GetMethod("BuildLimitReport")
            .Invoke(Service, new object[] { identityId });

    [Command("canadd", "Limits.CanAdd with the blocks of a grid, or of one subtype on it.")]
    [Permission(MyPromoteLevel.Admin)]
    public string CanAdd(long gridId, long identityId, string subtype = null)
    {
        if (!(MyEntities.GetEntityById(gridId) is MyCubeGrid grid))
            return "Probe canadd: no grid";

        List<MySlimBlock> blocks = grid.GetBlocks()
            .Where(b => subtype == null || b.BlockDefinition.Id.SubtypeName == subtype)
            .ToList();
        object[] args = { blocks, identityId, null };
        bool allowed = (bool)
            BlockLimits
                .GetType("BlockLimits.PluginApi.Limits")
                .GetMethod("CanAdd")
                .Invoke(null, args);
        int denied = ((IList)args[2]).Count;
        return $"Probe canadd: allowed={allowed} denied={denied} total={blocks.Count}";
    }

    [Command("blocks", "Block count of a grid on the server, by subtype.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Blocks(long gridId)
    {
        if (!(MyEntities.GetEntityById(gridId) is MyCubeGrid grid) || grid.MarkedForClose)
            return "Probe blocks: no grid";

        IEnumerable<string> subtypes = grid.GetBlocks()
            .GroupBy(b => b.BlockDefinition.Id.SubtypeName)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Key}={g.Count()}");
        return $"Probe blocks: total={grid.BlocksCount} " + string.Join(" ", subtypes);
    }

    [Command("grids", "The plugin's small and large grid counts of an identity.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Grids(long identityId)
    {
        int Count(MyCubeSize size) =>
            (int)
                Service
                    .GetType()
                    .GetMethod("GridCount")
                    .Invoke(Service, new object[] { identityId, size });

        return $"Probe grids: small={Count(MyCubeSize.Small)} large={Count(MyCubeSize.Large)}";
    }

    [Command(
        "projection",
        "The projected blocks of a projector, in its grid's cells, and whether they can be built."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Projection(long projectorId)
    {
        if (!(MyEntities.GetEntityById(projectorId) is MyProjectorBase projector))
            return "Probe projection: no projector";

        MyCubeGrid projected = projector.ProjectedGrid;
        if (projected == null)
            return "Probe projection: none";

        IEnumerable<string> blocks = projected
            .GetBlocks()
            .Select(b =>
                $"{projector.CubeGrid.WorldToGridInteger(projected.GridIntegerToWorld(b.Position))}:{projector.CanBuild(b, true)}"
            );
        return "Probe projection: " + string.Join(" ", blocks);
    }

    [Command("tool", "The detector sphere of a ship tool, in its grid's cells.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Tool(long toolId)
    {
        if (!(MyEntities.GetEntityById(toolId) is MyShipToolBase tool))
            return "Probe tool: no tool";

        var center = VRageMath.Vector3D.Transform(
            tool.DetectorSphere.Center,
            tool.CubeGrid.WorldMatrix
        );
        var cell = (center - tool.CubeGrid.PositionComp.GetPosition()) / tool.CubeGrid.GridSize;
        return $"Probe tool: center={cell.X:F2},{cell.Y:F2},{cell.Z:F2} radius={tool.DetectorSphere.Radius / tool.CubeGrid.GridSize:F2} "
            + $"enabled={tool.Enabled} functional={tool.IsFunctional} working={tool.IsWorking} "
            + $"powered={tool.ResourceSink?.IsPoweredByType(MyResourceDistributorComponent.ElectricityId)}";
    }

    [Command(
        "transfer",
        "Moves a grid's blocks built by one player to another, as giving the grid away does."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public string Transfer(long gridId, long from, long to)
    {
        if (!(MyEntities.GetEntityById(gridId) is MyCubeGrid grid))
            return "Probe transfer: no grid";

        int count = grid.FindBlocksBuiltByID(from).Count;
        grid.TransferBlocksBuiltByID(from, to);
        return $"Probe transfer: {count}";
    }

    [Command("enabled", "Whether a functional block is switched on, on the server.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Enabled(long blockId) =>
        MyEntities.GetEntityById(blockId) is MyFunctionalBlock block
            ? $"Probe enabled: {block.Enabled}"
            : "Probe enabled: no block";

    [Command("give", "Puts components into a player's character inventory.")]
    [Permission(MyPromoteLevel.Admin)]
    public string Give(long identityId, string subtype, int amount)
    {
        MyIdentity identity = MySession.Static.Players.TryGetIdentity(identityId);
        if (identity?.Character == null)
            return "Probe give: no character";

        var id = new MyDefinitionId(typeof(MyObjectBuilder_Component), subtype);
        var item = (MyObjectBuilder_PhysicalObject)MyObjectBuilderSerializer.CreateNewObject(id);
        identity.Character.GetInventory().AddItems(amount, item);
        return $"Probe give: {amount} {subtype}";
    }
}
