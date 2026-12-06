using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Shared.Config;
using VRage.Game;
using VRage.Game.Entity;

namespace ServerPlugin;

/// <summary>
/// Counts the blocks the limit rules match, by player and by grid, and checks new
/// blocks, pastes, merges and grids against the limits.
///
/// The counts follow the world as it changes instead of counting it again for every
/// check: each grid keeps the set of its blocks that some rule matches, its block events
/// keep the set current, and a grid that changed counts its own set again before the
/// next check. A check costs the same in a world of a thousand blocks as in one of a
/// million.
/// </summary>
public sealed class BlockLimitService
{
    private readonly object sync = new object();

    // The rules as last read from the config, and what the counts were made for:
    // the blocks and grids the rules match
    private List<LimitRule> rules = new List<LimitRule>();
    private string countedRules;
    private readonly Dictionary<MyCubeBlockDefinition, int[]> rulesOfDefinition =
        new Dictionary<MyCubeBlockDefinition, int[]>();

    private MySession session;
    private readonly HashSet<MyCubeGrid> added = new HashSet<MyCubeGrid>();
    private readonly Dictionary<MyCubeGrid, GridCounts> grids =
        new Dictionary<MyCubeGrid, GridCounts>();
    private readonly HashSet<GridCounts> changed = new HashSet<GridCounts>();

    // Totals of all grids: (rule index, builder) and (rule index, grid entity id).
    // A faction's count is the sum of its members' counts.
    private readonly Dictionary<(int, long), int> playerCounts = new Dictionary<(int, long), int>();
    private readonly Dictionary<(int, long), int> gridCounts = new Dictionary<(int, long), int>();

    // While a check counts blocks that are not in the world yet: what to take back
    private List<(Dictionary<(int, long), int> Counts, (int, long) Key, int Amount)> trial;

    private readonly Dictionary<long, int> smallGridsByPlayer = new Dictionary<long, int>();
    private readonly Dictionary<long, int> largeGridsByPlayer = new Dictionary<long, int>();

    public BlockLimitService()
    {
        MyEntities.OnEntityAdd += OnEntityAdd;
        MyEntities.OnEntityRemove += OnEntityRemove;
    }

    public void Dispose()
    {
        MyEntities.OnEntityAdd -= OnEntityAdd;
        MyEntities.OnEntityRemove -= OnEntityRemove;
        lock (sync)
        {
            foreach (GridCounts counts in grids.Values)
                Unsubscribe(counts);
            grids.Clear();
        }
    }

    public bool Enabled => Plugin.Instance?.Config?.Enabled == true;

    /// <summary>Counts every block of the world again</summary>
    public void Recalculate()
    {
        lock (sync)
        {
            countedRules = null;
            Sync();
        }
    }

    /// <summary>
    /// Takes in the grids added and the blocks changed since the last call, and a
    /// change of the rules. Called now and then, so this work doesn't wait for a check.
    /// </summary>
    public void Update()
    {
        lock (sync)
            Sync();
    }

    /// <summary>
    /// Whether a block just built may stay: the limits as they were before it, with
    /// the block added
    /// </summary>
    public bool CanKeep(MySlimBlock block, long identityId, out string limitName)
    {
        limitName = null;
        if (!Enabled || block?.CubeGrid == null)
            return true;

        lock (sync)
        {
            Sync();
            trial = new List<(Dictionary<(int, long), int>, (int, long), int)>();
            try
            {
                if (grids.ContainsKey(block.CubeGrid))
                    CountBlock(GridInfo.Of(block.CubeGrid), block, -1);
                return CanAddBlock(
                    GridInfo.Of(block.CubeGrid),
                    block.BlockDefinition,
                    identityId,
                    1,
                    out limitName
                );
            }
            finally
            {
                EndTrial();
            }
        }
    }

    public bool CanAdd(
        List<MySlimBlock> blocks,
        long identityId,
        out List<MySlimBlock> deniedBlocks
    )
    {
        deniedBlocks = new List<MySlimBlock>();
        if (!Enabled || blocks == null || blocks.Count == 0)
            return true;

        lock (sync)
        {
            Sync();
            trial = new List<(Dictionary<(int, long), int>, (int, long), int)>();
            try
            {
                // Each allowed block holds its place in the player's and faction's
                // counts, so the blocks asked about count toward the limits together
                foreach (MySlimBlock block in blocks)
                {
                    if (block == null || block.IsDestroyed || block.CubeGrid == null)
                        continue;

                    GridInfo grid = GridInfo.Of(block.CubeGrid);
                    if (!CanAddBlock(grid, block.BlockDefinition, identityId, 1, out _))
                        deniedBlocks.Add(block);
                    else
                        Count(grid, block.BlockDefinition, identityId, false, 1, countGrid: false);
                }
            }
            finally
            {
                EndTrial();
            }
        }

        return deniedBlocks.Count == 0;
    }

    /// <summary>
    /// Whether the blocks of a paste may come into the world: new grids, or blocks pasted
    /// onto the target grid. The whole paste counts toward the limits together, the way
    /// the blocks will be counted once pasted.
    /// </summary>
    public bool CanPaste(
        List<MyObjectBuilder_CubeGrid> pasted,
        MyCubeGrid target,
        out Denial denial
    )
    {
        denial = null;
        if (!Enabled || pasted == null || pasted.Count == 0)
            return true;

        IPluginConfig config = Plugin.Instance.Config;
        lock (sync)
        {
            Sync();
            if (target == null && !CanAddPastedGrid(pasted, config, out denial))
                return false;

            trial = new List<(Dictionary<(int, long), int>, (int, long), int)>();
            try
            {
                int blockCount = pasted.Sum(g => g.CubeBlocks?.Count ?? 0);
                string limitName = null;
                List<string> denied = new List<string>();
                for (int i = 0; i < pasted.Count; i++)
                {
                    // A new grid has no entity id yet, it counts under a made up one
                    GridInfo grid =
                        target != null
                            ? new GridInfo(
                                target.EntityId,
                                target.GridSizeEnum,
                                target.IsStatic,
                                target.BlocksCount + blockCount
                            )
                            : new GridInfo(
                                -1 - i,
                                pasted[i].GridSizeEnum,
                                pasted[i].IsStatic,
                                pasted[i].CubeBlocks?.Count ?? 0
                            );

                    foreach (
                        MyObjectBuilder_CubeBlock block in pasted[i].CubeBlocks
                            ?? new List<MyObjectBuilder_CubeBlock>()
                    )
                    {
                        if (
                            !MyDefinitionManager.Static.TryGetCubeBlockDefinition(
                                new MyDefinitionId(block.TypeId, block.SubtypeId),
                                out MyCubeBlockDefinition definition
                            )
                        )
                            continue;

                        long identityId = block.BuiltBy != 0 ? block.BuiltBy : block.Owner;
                        if (CanAddBlock(grid, definition, identityId, 1, out string name))
                        {
                            Count(
                                grid,
                                definition,
                                identityId,
                                IsNpc(block.BuiltBy) || IsNpc(block.Owner),
                                1
                            );
                            continue;
                        }

                        limitName ??= name;
                        denied.Add(BlockName(definition));
                    }
                }

                if (denied.Count == 0)
                    return true;

                denial = new Denial(limitName, denied.Count, denied.Distinct());
                return false;
            }
            finally
            {
                EndTrial();
            }
        }
    }

    /// <summary>
    /// Whether two grids may merge. A merge is refused when it adds blocks to a grid that
    /// ends up over a grid limit; player and faction counts don't change on a merge.
    /// </summary>
    public bool CanMerge(MyCubeGrid grid, MyCubeGrid other, out Denial denial)
    {
        denial = null;
        if (!Enabled || grid == null || other == null)
            return true;

        IPluginConfig config = Plugin.Instance.Config;
        GridInfo merged = new GridInfo(
            grid.EntityId,
            grid.GridSizeEnum,
            grid.IsStatic || other.IsStatic,
            grid.BlocksCount + other.BlocksCount
        );
        if (IsGridSizeViolation(merged, config))
        {
            MyCubeGrid smaller = grid.BlocksCount < other.BlocksCount ? grid : other;
            denial = new Denial("Grid size", smaller.BlocksCount, new[] { smaller.DisplayName });
            return false;
        }

        lock (sync)
        {
            Sync();
            for (int i = 0; i < rules.Count; i++)
            {
                LimitRule rule = rules[i];
                if (
                    !rule.LimitGrids
                    || IsExcepted(rule, grid.EntityId)
                    || IsExcepted(rule, other.EntityId)
                    || !GridMatches(rule, merged)
                )
                    continue;

                List<MySlimBlock> mine = MatchingBlocks(i, grid);
                List<MySlimBlock> theirs = MatchingBlocks(i, other);
                int total = mine.Count + theirs.Count;
                if (mine.Count == 0 || theirs.Count == 0 || total <= rule.Limit)
                    continue;

                IEnumerable<string> names = mine.Concat(theirs)
                    .Select(block => BlockName(block.BlockDefinition))
                    .Distinct();
                denial = new Denial(RuleName(rule), total - rule.Limit, names);
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether the player may start one more grid of this size</summary>
    public bool CanAddGrid(long identityId, MyCubeSize size, out string limitName)
    {
        limitName = null;
        if (!Enabled || identityId == 0)
            return true;

        lock (sync)
        {
            Sync();
            return !IsOverGridCount(identityId, size, Plugin.Instance.Config, out limitName);
        }
    }

    /// <summary>How many grids of this size count for the player</summary>
    public int GridCount(long identityId, MyCubeSize size)
    {
        lock (sync)
        {
            Sync();
            CountGrids();
            Dictionary<long, int> counts =
                size == MyCubeSize.Small ? smallGridsByPlayer : largeGridsByPlayer;
            return counts.TryGetValue(identityId, out int count) ? count : 0;
        }
    }

    private bool CanAddBlock(
        GridInfo? grid,
        MyCubeBlockDefinition definition,
        long identityId,
        int amount,
        out string limitName
    )
    {
        limitName = null;
        if (!Enabled || definition == null)
            return true;

        IPluginConfig config = Plugin.Instance.Config;

        if (grid != null && IsGridSizeViolation(grid.Value, config))
        {
            limitName = "Grid size";
            return false;
        }

        MyFaction faction =
            identityId > 0 ? MySession.Static.Factions.GetPlayerFaction(identityId) : null;
        bool npc = IsNpc(identityId);
        foreach (int i in RulesOf(definition))
        {
            LimitRule rule = rules[i];
            if (
                IsExcepted(rule, identityId)
                || IsExcepted(rule, grid?.EntityId ?? 0)
                || IsExcepted(rule, faction?.FactionId ?? 0)
                || (rule.IgnoreNpcs && npc)
            )
                continue;

            if (!GridMatches(rule, grid))
                continue;

            string name = RuleName(rule);
            if (rule.Limit == 0 && (rule.LimitPlayers || rule.LimitFaction || rule.LimitGrids))
            {
                limitName = name;
                return false;
            }

            if (
                rule.LimitGrids
                && grid != null
                && Get(gridCounts, i, grid.Value.EntityId) + amount > rule.Limit
            )
            {
                limitName = name;
                return false;
            }

            if (
                rule.LimitPlayers
                && identityId > 0
                && Get(playerCounts, i, identityId) + amount > rule.Limit
            )
            {
                limitName = name;
                return false;
            }

            if (
                rule.LimitFaction
                && faction != null
                && FactionCount(i, faction) + amount > rule.Limit
            )
            {
                limitName = name;
                return false;
            }
        }

        return true;
    }

    public string BuildLimitReport(long identityId)
    {
        List<string> lines = new List<string>();
        lock (sync)
        {
            Sync();
            MyFaction faction = MySession.Static.Factions.GetPlayerFaction(identityId);
            for (int i = 0; i < rules.Count; i++)
            {
                LimitRule rule = rules[i];
                if (rule.Limit <= 0)
                    continue;

                string name = RuleName(rule);
                if (rule.LimitPlayers)
                    lines.Add($"{name}: player {Get(playerCounts, i, identityId)}/{rule.Limit}");

                if (rule.LimitFaction && faction != null)
                    lines.Add($"{name}: faction {FactionCount(i, faction)}/{rule.Limit}");
            }
        }

        return lines.Count == 0
            ? "You have no block within set limit"
            : string.Join(Environment.NewLine, lines);
    }

    public string BuildLimitsList()
    {
        IPluginConfig config = Plugin.Instance.Config;
        List<string> lines = new List<string>();

        if (config.MaxBlockSizeShips > 0)
            lines.Add($"Ship Size Limit = {config.MaxBlockSizeShips} blocks");
        if (config.MaxBlockSizeStations > 0)
            lines.Add($"Station Size Limit = {config.MaxBlockSizeStations} blocks");
        if (config.MaxBlocksLargeGrid > 0)
            lines.Add($"Large Grid Size Limit = {config.MaxBlocksLargeGrid} blocks");
        if (config.MaxBlocksSmallGrid > 0)
            lines.Add($"Small Grid Size Limit = {config.MaxBlocksSmallGrid} blocks");
        if (config.MaxSmallGridsPerPlayer > 0)
            lines.Add($"Small Grids Limit = {config.MaxSmallGridsPerPlayer} per player");
        if (config.MaxLargeGridsPerPlayer > 0)
            lines.Add($"Large Grids Limit = {config.MaxLargeGridsPerPlayer} per player");

        foreach (LimitRule rule in AllRules(config).Where(rule => rule.BlockList?.Count > 0))
        {
            string name = string.IsNullOrWhiteSpace(rule.Name) ? "No Name" : rule.Name;
            lines.Add("");
            lines.Add(name);
            lines.Add("Blocks: " + string.Join(", ", rule.BlockList));
            lines.Add($"GridType: {rule.GridType}");
            lines.Add($"Limit: {rule.Limit}");
            lines.Add($"PlayerLimit: {rule.LimitPlayers}");
            lines.Add($"FactionLimit: {rule.LimitFaction}");
            lines.Add($"GridLimit: {rule.LimitGrids}");
        }

        return lines.Count == 0 ? "No block limits found" : string.Join(Environment.NewLine, lines);
    }

    // --- Following the world --------------------------------------------------

    /// <summary>
    /// A grid's blocks that some rule matches, and what it adds to the totals. Its
    /// own counts are kept apart, so it can take them back when it counts again or
    /// leaves the world.
    /// </summary>
    private sealed class GridCounts
    {
        public readonly MyCubeGrid Grid;
        public readonly long EntityId;
        public readonly HashSet<MySlimBlock> Limited = new HashSet<MySlimBlock>();
        public readonly Dictionary<(int, long), int> Players = new Dictionary<(int, long), int>();
        public readonly Dictionary<(int, long), int> Rules = new Dictionary<(int, long), int>();

        // The players who built the most of its blocks, null until asked for
        public List<long> Builders;

        public Action<MySlimBlock> BlockAdded;
        public Action<MySlimBlock> BlockRemoved;
        public Action<MyCubeGrid> Changed;
        public Action<bool> StaticChanged;
        public Action<MyCubeGrid, MyCubeGrid> Moved;

        public GridCounts(MyCubeGrid grid)
        {
            Grid = grid;
            EntityId = grid.EntityId;
        }
    }

    private void OnEntityAdd(MyEntity entity)
    {
        if (entity is MyCubeGrid grid)
            lock (sync)
                added.Add(grid);
    }

    private void OnEntityRemove(MyEntity entity)
    {
        if (!(entity is MyCubeGrid grid))
            return;

        lock (sync)
        {
            added.Remove(grid);
            if (grids.TryGetValue(grid, out GridCounts counts))
                Untrack(counts);
        }
    }

    /// <summary>Brings the counts up to date, see the class summary</summary>
    private void Sync()
    {
        if (MySession.Static == null)
            return;

        rules = AllRules(Plugin.Instance.Config).ToList();
        string counting = CountingKey(rules);
        if (session != MySession.Static || counting != countedRules)
            CountAll(counting);

        if (added.Count != 0)
        {
            foreach (MyCubeGrid grid in added.ToList())
            {
                if (!grid.Closed && !grids.ContainsKey(grid))
                    Track(grid);
            }

            added.Clear();
        }

        if (changed.Count != 0)
        {
            foreach (GridCounts counts in changed)
                CountGrid(counts);
            changed.Clear();
        }
    }

    /// <summary>Starts over: every grid of the world, every block</summary>
    private void CountAll(string counting)
    {
        foreach (GridCounts counts in grids.Values)
            Unsubscribe(counts);
        grids.Clear();
        changed.Clear();
        added.Clear();
        playerCounts.Clear();
        gridCounts.Clear();
        rulesOfDefinition.Clear();
        session = MySession.Static;
        countedRules = counting;

        foreach (MyCubeGrid grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        {
            if (!grid.Closed)
                Track(grid);
        }
    }

    private void Track(MyCubeGrid grid)
    {
        GridCounts counts = new GridCounts(grid);
        counts.BlockAdded = block => OnBlockAdded(counts, block);
        counts.BlockRemoved = block => OnBlockRemoved(counts, block);
        counts.Changed = _ => MarkChanged(counts);
        counts.StaticChanged = _ => MarkChanged(counts);
        counts.Moved = (_, _) => FindLimited(counts);

        grid.OnBlockAdded += counts.BlockAdded;
        grid.OnBlockRemoved += counts.BlockRemoved;
        grid.OnBlockOwnershipChanged += counts.Changed;
        grid.OnIsStaticChanged += counts.StaticChanged;
        grid.OnGridSplit += counts.Moved;
        grid.OnGridMerge += counts.Moved;

        grids[grid] = counts;
        FindLimited(counts);
    }

    private void Untrack(GridCounts counts)
    {
        Unsubscribe(counts);
        grids.Remove(counts.Grid);
        changed.Remove(counts);
        Take(counts);
    }

    private static void Unsubscribe(GridCounts counts)
    {
        MyCubeGrid grid = counts.Grid;
        grid.OnBlockAdded -= counts.BlockAdded;
        grid.OnBlockRemoved -= counts.BlockRemoved;
        grid.OnBlockOwnershipChanged -= counts.Changed;
        grid.OnIsStaticChanged -= counts.StaticChanged;
        grid.OnGridSplit -= counts.Moved;
        grid.OnGridMerge -= counts.Moved;
    }

    private void OnBlockAdded(GridCounts counts, MySlimBlock block)
    {
        lock (sync)
        {
            counts.Builders = null;
            if (RulesOf(block.BlockDefinition).Length != 0 && counts.Limited.Add(block))
                changed.Add(counts);
        }
    }

    private void OnBlockRemoved(GridCounts counts, MySlimBlock block)
    {
        lock (sync)
        {
            counts.Builders = null;
            if (counts.Limited.Remove(block))
                changed.Add(counts);
        }
    }

    /// <summary>The builder, owner or grid type of the blocks changed, count them again</summary>
    public void MarkChanged(MyCubeGrid grid)
    {
        lock (sync)
        {
            if (grids.TryGetValue(grid, out GridCounts counts))
                MarkChanged(counts);
        }
    }

    private void MarkChanged(GridCounts counts)
    {
        lock (sync)
        {
            counts.Builders = null;
            changed.Add(counts);
        }
    }

    /// <summary>Looks through all blocks of the grid for the ones a rule matches</summary>
    private void FindLimited(GridCounts counts)
    {
        lock (sync)
        {
            counts.Limited.Clear();
            counts.Builders = null;
            foreach (MySlimBlock block in counts.Grid.GetBlocks())
            {
                if (RulesOf(block.BlockDefinition).Length != 0)
                    counts.Limited.Add(block);
            }

            changed.Add(counts);
        }
    }

    /// <summary>Counts the grid's limited blocks again, in place of its last count</summary>
    private void CountGrid(GridCounts counts)
    {
        Take(counts);
        MyCubeGrid grid = counts.Grid;
        if (!IsRealGrid(grid))
            return;

        GridInfo info = GridInfo.Of(grid);
        foreach (MySlimBlock block in counts.Limited)
        {
            if (block.IsDestroyed || block.BlockDefinition == null)
                continue;

            bool? npc = null;
            foreach (int i in RulesOf(block.BlockDefinition))
            {
                LimitRule rule = rules[i];
                if (!GridMatches(rule, info))
                    continue;
                if (rule.IgnoreNpcs && (npc ??= IsNpc(block.BuiltBy) || IsNpc(block.OwnerId)))
                    continue;

                Add(counts.Rules, i, counts.EntityId, 1);
                Add(counts.Players, i, block.BuiltBy, 1);
            }
        }

        foreach (KeyValuePair<(int, long), int> item in counts.Rules)
            Add(gridCounts, item.Key, item.Value);
        foreach (KeyValuePair<(int, long), int> item in counts.Players)
            Add(playerCounts, item.Key, item.Value);
    }

    /// <summary>Takes the grid's counts out of the totals</summary>
    private void Take(GridCounts counts)
    {
        foreach (KeyValuePair<(int, long), int> item in counts.Rules)
            Add(gridCounts, item.Key, -item.Value);
        foreach (KeyValuePair<(int, long), int> item in counts.Players)
            Add(playerCounts, item.Key, -item.Value);
        counts.Rules.Clear();
        counts.Players.Clear();
    }

    private List<MySlimBlock> MatchingBlocks(int rule, MyCubeGrid grid)
    {
        IEnumerable<MySlimBlock> blocks = grids.TryGetValue(grid, out GridCounts counts)
            ? counts.Limited
            : grid.GetBlocks();
        LimitRule limit = rules[rule];
        return blocks
            .Where(block =>
                block?.BlockDefinition != null
                && !block.IsDestroyed
                && RulesOf(block.BlockDefinition).Contains(rule)
                && !(limit.IgnoreNpcs && (IsNpc(block.BuiltBy) || IsNpc(block.OwnerId)))
            )
            .ToList();
    }

    // --- Counting -------------------------------------------------------------

    private void CountBlock(GridInfo grid, MySlimBlock block, int amount)
    {
        if (
            block == null
            || block.IsDestroyed
            || block.BlockDefinition == null
            || !IsRealGrid(block.CubeGrid)
        )
            return;

        Count(
            grid,
            block.BlockDefinition,
            block.BuiltBy,
            IsNpc(block.BuiltBy) || IsNpc(block.OwnerId),
            amount
        );
    }

    private void Count(
        GridInfo grid,
        MyCubeBlockDefinition definition,
        long builtBy,
        bool npc,
        int amount,
        bool countGrid = true
    )
    {
        foreach (int i in RulesOf(definition))
        {
            LimitRule rule = rules[i];
            if (!GridMatches(rule, grid) || (rule.IgnoreNpcs && npc))
                continue;

            if (countGrid)
                Add(gridCounts, i, grid.EntityId, amount);

            Add(playerCounts, i, builtBy, amount);
        }
    }

    private void Add(Dictionary<(int, long), int> counts, int rule, long id, int amount)
    {
        if (id != 0)
            Add(counts, (rule, id), amount);
    }

    private void Add(Dictionary<(int, long), int> counts, (int, long) key, int amount)
    {
        int count = (counts.TryGetValue(key, out int old) ? old : 0) + amount;
        if (count == 0)
            counts.Remove(key);
        else
            counts[key] = count;

        trial?.Add((counts, key, amount));
    }

    private void EndTrial()
    {
        var undo = trial;
        trial = null;
        for (int i = undo.Count - 1; i >= 0; i--)
            Add(undo[i].Counts, undo[i].Key, -undo[i].Amount);
    }

    private static int Get(Dictionary<(int, long), int> counts, int rule, long id) =>
        id != 0 && counts.TryGetValue((rule, id), out int count) ? count : 0;

    private int FactionCount(int rule, MyFaction faction)
    {
        int count = 0;
        foreach (long member in faction.Members.Keys)
            count += Get(playerCounts, rule, member);
        return count;
    }

    /// <summary>The indexes of the rules matching a block type</summary>
    private int[] RulesOf(MyCubeBlockDefinition definition)
    {
        if (definition == null)
            return Array.Empty<int>();

        if (!rulesOfDefinition.TryGetValue(definition, out int[] matching))
        {
            matching = Enumerable
                .Range(0, rules.Count)
                .Where(i => RuleMatches(rules[i], definition))
                .ToArray();
            rulesOfDefinition[definition] = matching;
        }

        return matching;
    }

    /// <summary>What of the rules the counts depend on: the blocks and grids they match</summary>
    private static string CountingKey(List<LimitRule> rules)
    {
        StringBuilder key = new StringBuilder();
        foreach (LimitRule rule in rules)
        {
            key.Append(rule.SearchType)
                .Append('|')
                .Append(rule.GridType)
                .Append('|')
                .Append(rule.IgnoreNpcs)
                .Append('|');
            foreach (string block in rule.BlockList)
                key.Append(block).Append(',');
            key.Append('\n');
        }

        return key.ToString();
    }

    // --- Grids per player -------------------------------------------------------

    /// <summary>
    /// Counts the grids of each player. A grid and its rotor, hinge and piston subgrids
    /// count as one grid, the one with the most blocks.
    /// </summary>
    private void CountGrids()
    {
        smallGridsByPlayer.Clear();
        largeGridsByPlayer.Clear();
        foreach (GridCounts counts in grids.Values)
        {
            MyCubeGrid grid = counts.Grid;
            if (!IsRealGrid(grid) || !IsMainGridOfGroup(grid))
                continue;

            Dictionary<long, int> target =
                grid.GridSizeEnum == MyCubeSize.Small ? smallGridsByPlayer : largeGridsByPlayer;
            foreach (
                long owner in GridPlayers(
                    grid.BigOwners,
                    () =>
                        counts.Builders ??= Biggest(grid.GetBlocks().Select(block => block.BuiltBy))
                )
            )
                target[owner] = target.TryGetValue(owner, out int count) ? count + 1 : 1;
        }
    }

    /// <summary>
    /// The players a grid counts for: its big owners, or the players who built the most of
    /// its blocks when it has no owner
    /// </summary>
    private static IEnumerable<long> GridPlayers(
        IEnumerable<long> bigOwners,
        Func<List<long>> builders
    )
    {
        List<long> owners = bigOwners.Where(id => id != 0).Distinct().ToList();
        return owners.Count != 0 ? owners : builders();
    }

    /// <summary>The ids that occur the most often, zero left out</summary>
    private static List<long> Biggest(IEnumerable<long> ids)
    {
        List<IGrouping<long, long>> groups = ids.Where(id => id != 0).GroupBy(id => id).ToList();
        if (groups.Count == 0)
            return new List<long>();

        int most = groups.Max(g => g.Count());
        return groups.Where(g => g.Count() == most).Select(g => g.Key).ToList();
    }

    private static bool IsMainGridOfGroup(MyCubeGrid grid)
    {
        List<MyCubeGrid> group = MyCubeGridGroups.Static?.Mechanical.GetGroupNodes(grid);
        if (group == null)
            return true;

        MyCubeGrid main = grid;
        foreach (MyCubeGrid other in group)
        {
            if (
                IsRealGrid(other)
                && (
                    other.BlocksCount > main.BlocksCount
                    || (other.BlocksCount == main.BlocksCount && other.EntityId < main.EntityId)
                )
            )
                main = other;
        }

        return main == grid;
    }

    /// <summary>
    /// A paste adds one grid, sized as its biggest grid (the others are usually its
    /// subgrids), for each player it counts for
    /// </summary>
    private bool CanAddPastedGrid(
        List<MyObjectBuilder_CubeGrid> pasted,
        IPluginConfig config,
        out Denial denial
    )
    {
        denial = null;
        if (config.MaxSmallGridsPerPlayer <= 0 && config.MaxLargeGridsPerPlayer <= 0)
            return true;

        MyObjectBuilder_CubeGrid main = pasted
            .OrderByDescending(g => g.CubeBlocks?.Count ?? 0)
            .First();
        List<MyObjectBuilder_CubeBlock> blocks =
            main.CubeBlocks ?? new List<MyObjectBuilder_CubeBlock>();
        IEnumerable<long> players = GridPlayers(
            Biggest(blocks.Select(block => block.Owner)),
            () => Biggest(blocks.Select(block => block.BuiltBy))
        );
        CountGrids();
        foreach (long player in players)
        {
            if (
                IsNpc(player)
                || !IsOverGridCount(
                    player,
                    main.GridSizeEnum,
                    config,
                    out string limitName,
                    counted: true
                )
            )
                continue;

            int count = pasted.Sum(g => g.CubeBlocks?.Count ?? 0);
            denial = new Denial(
                limitName,
                count,
                new[] { string.IsNullOrWhiteSpace(main.DisplayName) ? "Grid" : main.DisplayName }
            );
            return false;
        }

        return true;
    }

    private bool IsOverGridCount(
        long identityId,
        MyCubeSize size,
        IPluginConfig config,
        out string limitName,
        bool counted = false
    )
    {
        bool small = size == MyCubeSize.Small;
        int limit = small ? config.MaxSmallGridsPerPlayer : config.MaxLargeGridsPerPlayer;
        limitName = small ? "Small grids per player" : "Large grids per player";
        if (limit <= 0)
            return false;

        if (!counted)
            CountGrids();
        Dictionary<long, int> counts = small ? smallGridsByPlayer : largeGridsByPlayer;
        return (counts.TryGetValue(identityId, out int count) ? count : 0) + 1 > limit;
    }

    // --- Rules ----------------------------------------------------------------

    private static string RuleName(LimitRule rule) =>
        string.IsNullOrWhiteSpace(rule.Name)
            ? string.Join(",", rule.BlockList ?? new List<string>())
            : rule.Name;

    /// <summary>The block's type id without the "MyObjectBuilder_" prefix, as rules name it</summary>
    public static string TypeName(MyCubeBlockDefinition definition) =>
        definition.Id.TypeId.ToString().Substring(16);

    public static string BlockName(MyCubeBlockDefinition definition) =>
        string.IsNullOrWhiteSpace(definition.BlockPairName)
            ? definition.Id.SubtypeName
            : definition.BlockPairName;

    private static bool IsNpc(long identityId) =>
        identityId != 0 && MySession.Static.Players.IdentityIsNpc(identityId);

    private static IEnumerable<LimitRule> AllRules(IPluginConfig config)
    {
        foreach (LimitRule rule in config.Limits ?? new List<LimitRule>())
            yield return Normalize(rule);

        if (
            !config.UseVanillaLimits
            || MySession.Static.BlockLimitsEnabled == MyBlockLimitsEnabledEnum.NONE
        )
            yield break;

        bool faction = MySession.Static.BlockLimitsEnabled == MyBlockLimitsEnabledEnum.PER_FACTION;
        bool player = MySession.Static.BlockLimitsEnabled == MyBlockLimitsEnabledEnum.PER_PLAYER;
        foreach (KeyValuePair<string, short> item in MySession.Static.BlockTypeLimits)
        {
            yield return new LimitRule
            {
                Name = "Vanilla " + item.Key,
                BlockList = new List<string> { item.Key },
                SearchType = BlockListSearchType.BlockPairName,
                Limit = item.Value,
                LimitFaction = faction,
                LimitPlayers = player,
                LimitGrids = false,
                GridType = GridType.AllGrids,
                Exceptions = new List<string>(),
            };
        }
    }

    private static LimitRule Normalize(LimitRule rule)
    {
        rule.BlockList ??= new List<string>();
        rule.Exceptions ??= new List<string>();
        return rule;
    }

    private static bool RuleMatches(LimitRule rule, MyCubeBlockDefinition definition)
    {
        if (rule.BlockList == null || rule.BlockList.Count == 0)
            return false;

        string typeId = TypeName(definition);
        string subtype = definition.Id.SubtypeName;
        string pair = definition.BlockPairName;

        foreach (string raw in rule.BlockList)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string item = raw.Trim();
            if (rule.SearchType is BlockListSearchType.Auto or BlockListSearchType.BlockPairName)
            {
                if (string.Equals(item, pair, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (rule.SearchType is BlockListSearchType.Auto or BlockListSearchType.TypeId)
            {
                if (string.Equals(item, typeId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (rule.SearchType is BlockListSearchType.Auto or BlockListSearchType.SubtypeId)
            {
                if (string.Equals(item, subtype, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    private static bool GridMatches(LimitRule rule, GridInfo? grid) =>
        grid == null || GridMatches(rule, grid.Value);

    private static bool GridMatches(LimitRule rule, GridInfo grid)
    {
        return rule.GridType switch
        {
            GridType.AllGrids => true,
            GridType.SmallGrid => grid.Size == MyCubeSize.Small,
            GridType.LargeGrid => grid.Size == MyCubeSize.Large,
            GridType.Static => grid.IsStatic,
            GridType.Ship => !grid.IsStatic,
            _ => true,
        };
    }

    private static bool IsGridSizeViolation(GridInfo grid, IPluginConfig config)
    {
        if (
            config.MaxBlocksSmallGrid > 0
            && grid.Size == MyCubeSize.Small
            && grid.BlocksCount > config.MaxBlocksSmallGrid
        )
            return true;

        if (
            config.MaxBlocksLargeGrid > 0
            && grid.Size == MyCubeSize.Large
            && grid.BlocksCount > config.MaxBlocksLargeGrid
        )
            return true;

        if (
            config.MaxBlockSizeShips > 0
            && !grid.IsStatic
            && grid.BlocksCount > config.MaxBlockSizeShips
        )
            return true;

        if (
            config.MaxBlockSizeStations > 0
            && grid.IsStatic
            && grid.BlocksCount > config.MaxBlockSizeStations
        )
            return true;

        return false;
    }

    private static bool IsExcepted(LimitRule rule, long id) =>
        id != 0
        && rule.Exceptions != null
        && rule.Exceptions.Any(item =>
            string.Equals(item, id.ToString(), StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>Projections and clipboard previews are not in the world</summary>
    private static bool IsRealGrid(MyCubeGrid grid) =>
        grid != null
        && !grid.MarkedForClose
        && !grid.MarkedAsTrash
        && grid.Projector == null
        && !grid.IsPreview;

    /// <summary>A grid as the limits see it: one in the world, or one about to be pasted or merged</summary>
    private readonly struct GridInfo
    {
        public readonly long EntityId;
        public readonly MyCubeSize Size;
        public readonly bool IsStatic;
        public readonly int BlocksCount;

        public GridInfo(long entityId, MyCubeSize size, bool isStatic, int blocksCount)
        {
            EntityId = entityId;
            Size = size;
            IsStatic = isStatic;
            BlocksCount = blocksCount;
        }

        public static GridInfo Of(MyCubeGrid grid) =>
            new GridInfo(grid.EntityId, grid.GridSizeEnum, grid.IsStatic, grid.BlocksCount);
    }
}
