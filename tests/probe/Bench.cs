using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRageMath;

namespace BlockLimitsProbe;

// The scaling benchmark of SE-2168, run by tests/bench.py on a server of its own.
// With BL_BENCH_OUT set, it grows the world in steps to the block counts in
// BL_BENCH_SIZES and measures at each step what Block Limits costs: its Update per
// tick, a block built, the cross-plugin CanAdd, a grid spawn check and a paste
// check. One JSON line per step goes to BL_BENCH_OUT, then {"done":true}.
internal static class Bench
{
    private static readonly string Out = Environment.GetEnvironmentVariable("BL_BENCH_OUT");
    private static bool Active => !string.IsNullOrEmpty(Out);

    // The builder of every benchmark block, a member of the test faction (world.py)
    private const long Builder = 144115188075870003;

    // A grid is a cube of armor with a slope (counted by a rule) in every tenth
    // cell and a cargo container the builder owns
    private const int Side = 8;
    private const int GridBlocks = Side * Side * Side;
    private const double Spacing = 60;

    private const int UpdateTicks = 1200;
    private const int Builds = 30;
    private const int Calls = 10;

    private static readonly Stopwatch updateWatch = new Stopwatch();
    private static readonly List<double> updateMs = new List<double>();
    private static bool recording;

    private static IEnumerator<int> steps;
    private static int wait;
    private static readonly List<MyCubeGrid> grids = new List<MyCubeGrid>();

    public static void Update()
    {
        if (!Active || MySession.Static?.Ready != true)
            return;

        try
        {
            steps ??= Run().GetEnumerator();
            if (wait > 0)
            {
                wait--;
                return;
            }

            if (steps.MoveNext())
                wait = steps.Current;
        }
        catch (Exception e)
        {
            Write($"{{\"error\":{Json(e.ToString())}}}");
            Write("{\"done\":true}");
            steps = Enumerable.Empty<int>().GetEnumerator();
        }
    }

    // Each yield waits that many ticks
    private static IEnumerable<int> Run()
    {
        PatchPluginUpdate();
        yield return 300;

        string sizes =
            Environment.GetEnvironmentVariable("BL_BENCH_SIZES") ?? "20000,100000,250000";
        foreach (int size in sizes.Split(',').Select(int.Parse))
        {
            Stopwatch spawnWatch = new Stopwatch();
            int spawned = 0;
            while (WorldBlocks() < size)
            {
                for (int i = 0; i < 10 && WorldBlocks() < size; i++)
                {
                    spawnWatch.Start();
                    grids.Add(SpawnGrid(grids.Count));
                    spawnWatch.Stop();
                    spawned++;
                }

                yield return 1;
            }

            yield return 120;

            updateMs.Clear();
            recording = true;
            yield return UpdateTicks;
            recording = false;
            List<double> update = updateMs.ToList();

            List<double> build = new List<double>();
            List<MySlimBlock> built = new List<MySlimBlock>();
            for (int i = 0; i < Builds; i++)
            {
                MyCubeGrid grid = grids[i * grids.Count / Builds];
                Stopwatch watch = Stopwatch.StartNew();
                built.Add(Build(grid, new Vector3I(Side + i / Side, i % Side, 0)));
                build.Add(watch.Elapsed.TotalMilliseconds);
                yield return 1;
            }

            foreach (MySlimBlock block in built.Where(b => b != null))
                block.CubeGrid.RemoveBlock(block, true);
            yield return 10;

            List<double> canAdd = Time(() => CanAdd(grids[grids.Count / 2]));
            List<double> canAddGrid = Time(CanAddGrid);
            List<double> paste = Time(CanPaste);

            Write(
                "{"
                    + $"\"blocks\":{WorldBlocks()},\"grids\":{grids.Count},\"built\":{built.Count(b => b != null)},"
                    + $"\"spawn_ms_per_grid\":{Ms(spawnWatch.Elapsed.TotalMilliseconds / Math.Max(1, spawned))},"
                    + $"\"update_mean_ms\":{Ms(update.Average())},\"update_max_ms\":{Ms(update.Max())},"
                    + $"\"update_ticks\":{update.Count},"
                    + $"\"build_mean_ms\":{Ms(build.Average())},\"build_max_ms\":{Ms(build.Max())},"
                    + $"\"canadd_ms\":{Ms(canAdd.Average())},\"canaddgrid_ms\":{Ms(canAddGrid.Average())},"
                    + $"\"paste_ms\":{Ms(paste.Average())}"
                    + "}"
            );
            yield return 1;
        }

        Write("{\"done\":true}");
    }

    private static List<double> Time(Action action)
    {
        List<double> times = new List<double>();
        for (int i = 0; i < Calls; i++)
        {
            Stopwatch watch = Stopwatch.StartNew();
            action();
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        return times;
    }

    private static int WorldBlocks() => grids.Sum(g => g.BlocksCount);

    // --- Block Limits, by reflection like the probe -------------------------

    private static Assembly BlockLimits =>
        AppDomain
            .CurrentDomain.GetAssemblies()
            .First(a => a.GetType("BlockLimits.PluginApi.Limits") != null);

    private static object Plugin =>
        BlockLimits.GetType("ServerPlugin.Plugin").GetProperty("Instance").GetValue(null);

    private static object Service => Plugin.GetType().GetProperty("Limits").GetValue(Plugin);

    private static void PatchPluginUpdate()
    {
        MethodInfo update = BlockLimits.GetType("ServerPlugin.Plugin").GetMethod("Update");
        new Harmony("BlockLimitsProbe.Bench").Patch(
            update,
            prefix: new HarmonyMethod(typeof(Bench), nameof(UpdatePrefix)),
            postfix: new HarmonyMethod(typeof(Bench), nameof(UpdatePostfix))
        );
    }

    private static void UpdatePrefix() => updateWatch.Restart();

    private static void UpdatePostfix()
    {
        if (recording)
            updateMs.Add(updateWatch.Elapsed.TotalMilliseconds);
    }

    private static void CanAdd(MyCubeGrid grid)
    {
        List<MySlimBlock> blocks = grid.GetBlocks().Take(10).ToList();
        object[] args = { blocks, Builder, null };
        BlockLimits.GetType("BlockLimits.PluginApi.Limits").GetMethod("CanAdd").Invoke(null, args);
    }

    private static void CanAddGrid()
    {
        object[] args = { Builder, MyCubeSize.Large, null };
        Service.GetType().GetMethod("CanAddGrid").Invoke(Service, args);
    }

    private static void CanPaste()
    {
        MyObjectBuilder_CubeGrid grid = GridBuilder(0, Vector3D.Zero);
        object[] args =
        {
            new List<MyObjectBuilder_CubeGrid> { grid },
            null,
            null,
        };
        Service.GetType().GetMethod("CanPaste").Invoke(Service, args);
    }

    // --- The world ----------------------------------------------------------

    private static readonly MethodInfo AddBlock = typeof(MyCubeGrid).GetMethod(
        "AddBlock",
        BindingFlags.NonPublic | BindingFlags.Instance,
        null,
        new[] { typeof(MyObjectBuilder_CubeBlock), typeof(bool) },
        null
    );

    private static readonly MethodInfo NotifyBlockBuilt = typeof(MyCubeGrids).GetMethod(
        "NotifyBlockBuilt",
        BindingFlags.NonPublic | BindingFlags.Static
    );

    /// <summary>A slope next to the grid, the way the game builds one: added, then announced</summary>
    private static MySlimBlock Build(MyCubeGrid grid, Vector3I cell)
    {
        var block = (MySlimBlock)
            AddBlock.Invoke(grid, new object[] { Block("LargeBlockArmorSlope", cell), false });
        if (block != null)
            NotifyBlockBuilt.Invoke(null, new object[] { grid, block });
        return block;
    }

    private static MyCubeGrid SpawnGrid(int index)
    {
        const int row = 10;
        Vector3D position =
            new Vector3D(index % row, index / row % row, index / row / row) * Spacing
            + new Vector3D(2000, 0, 0);
        return (MyCubeGrid)
            MyEntities.CreateFromObjectBuilderAndAdd(
                GridBuilder(MyEntityIdentifier.AllocateId(), position),
                false
            );
    }

    /// <summary>A bench grid; with entity id 0 a blueprint, as pasted</summary>
    private static MyObjectBuilder_CubeGrid GridBuilder(long entityId, Vector3D position)
    {
        List<MyObjectBuilder_CubeBlock> blocks = new List<MyObjectBuilder_CubeBlock>(GridBlocks);
        for (int i = 0; i < GridBlocks; i++)
        {
            Vector3I cell = new Vector3I(i % Side, i / Side % Side, i / Side / Side);
            if (i == 0)
            {
                MyObjectBuilder_CubeBlock cargo = Block(
                    "LargeBlockSmallContainer",
                    cell,
                    typeof(MyObjectBuilder_CargoContainer)
                );
                cargo.EntityId = entityId == 0 ? 0 : MyEntityIdentifier.AllocateId();
                cargo.Owner = Builder;
                cargo.ShareMode = MyOwnershipShareModeEnum.None;
                blocks.Add(cargo);
            }
            else
            {
                blocks.Add(
                    Block(i % 10 == 0 ? "LargeBlockArmorSlope" : "LargeBlockArmorBlock", cell)
                );
            }
        }

        return new MyObjectBuilder_CubeGrid
        {
            EntityId = entityId,
            PersistentFlags =
                MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows,
            PositionAndOrientation = new MyPositionAndOrientation(
                position,
                Vector3.Forward,
                Vector3.Up
            ),
            GridSizeEnum = MyCubeSize.Large,
            IsStatic = true,
            IsUnsupportedStation = true,
            DisplayName = "Bench",
            CubeBlocks = blocks,
        };
    }

    private static MyObjectBuilder_CubeBlock Block(string subtype, Vector3I cell, Type type = null)
    {
        var block = (MyObjectBuilder_CubeBlock)
            MyObjectBuilderSerializer.CreateNewObject(
                new MyDefinitionId(type ?? typeof(MyObjectBuilder_CubeBlock), subtype)
            );
        block.Min = cell;
        block.BlockOrientation = new SerializableBlockOrientation(
            Base6Directions.Direction.Forward,
            Base6Directions.Direction.Up
        );
        block.BuiltBy = Builder;
        return block;
    }

    // --- Output -------------------------------------------------------------

    private static string Ms(double value) =>
        value.ToString("0.0000", CultureInfo.InvariantCulture);

    private static string Json(string text) =>
        "\""
        + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "")
        + "\"";

    private static void Write(string line) => File.AppendAllText(Out, line + Environment.NewLine);
}
