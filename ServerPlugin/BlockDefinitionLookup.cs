using System;
using System.Collections.Generic;
using System.Linq;
using ConfigLookups = PluginSdk.Config.ConfigLookups;
using LookupItem = PluginSdk.Config.LookupItem;
using Sandbox.Definitions;
using Sandbox.Game.World;
using Shared.Config;
using VRage.Game;

namespace ServerPlugin;

/// <summary>
/// Answers the config editor's search on <see cref="LimitRule.BlockList"/>
/// (<c>[Lookup("blocks")]</c>) with the cube block definitions the world loaded,
/// vanilla and modded. Each match is a value a rule can hold: a block type id
/// (matches every block of that type), a block pair name (the small and large grid
/// variants of one block) or a subtype id (one block).
/// </summary>
public static class BlockDefinitionLookup
{
    public const string Source = "blocks";

    /// <summary>What kind of block name a match is; also its order among equal matches.</summary>
    public enum Kind
    {
        TypeId,
        BlockPairName,
        SubtypeId,
    }

    /// <summary>One value a rule can hold, with the text a search looks through.</summary>
    public sealed class Entry
    {
        public Kind Kind;
        public string Value;
        public string Caption;
        public string Detail;

        // Lower-case text searched besides the value: display names, type, pair, mods
        public string Text;
    }

    // Replaced whole on the game thread and read by searches off it
    private static volatile Entry[] entries;
    private static MySession snapshotSession;

    public static void Register() => ConfigLookups.Register<PluginConfig>(Source, Search);

    public static void Unregister()
    {
        ConfigLookups.Unregister(typeof(PluginConfig), Source);
        entries = null;
        snapshotSession = null;
    }

    /// <summary>
    /// Takes the definitions of a newly loaded world. Called every tick on the game
    /// thread; it does work only when the session changes, which is when mods can change.
    /// </summary>
    public static void Update()
    {
        MySession session = MySession.Static;
        if (session == snapshotSession || session is { Ready: false })
            return;

        snapshotSession = session;
        entries = session == null || MyDefinitionManager.Static == null
            ? null
            : Snapshot(MyDefinitionManager.Static.GetAllDefinitions().OfType<MyCubeBlockDefinition>());
    }

    private static IEnumerable<LookupItem> Search(string query, int limit)
    {
        Entry[] snapshot = entries
            ?? throw new InvalidOperationException("Block definitions are not loaded yet. Try again once the world has loaded.");
        return Search(snapshot, query, limit).Select(e => new LookupItem(e.Value, e.Caption, e.Detail));
    }

    /// <summary>
    /// The entries matching every word of <paramref name="query"/>, best first: the
    /// value itself equal to, starting with or containing the query, then the other
    /// text; among those type ids before pair names before subtype ids.
    /// </summary>
    public static IEnumerable<Entry> Search(IReadOnlyList<Entry> snapshot, string query, int limit)
    {
        string[] words = (query ?? "").ToLowerInvariant()
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        string whole = string.Join(" ", words);

        return snapshot
            .Where(e => words.All(w => e.Value.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0 || e.Text.Contains(w)))
            .Select(e => (Entry: e, Rank: Rank(e, whole)))
            .OrderBy(m => m.Rank)
            .ThenBy(m => m.Entry.Kind)
            .ThenBy(m => m.Entry.Value.Length)
            .ThenBy(m => m.Entry.Value, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, limit))
            .Select(m => m.Entry);
    }

    private static int Rank(Entry entry, string query)
    {
        if (query.Length == 0)
            return 0;
        if (string.Equals(entry.Value, query, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (entry.Value.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 1;
        if (entry.Value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            return 2;
        if (entry.Caption.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            return 3;
        return 4;
    }

    /// <summary>Builds the entries of the given definitions. Runs on the game thread.</summary>
    public static Entry[] Snapshot(IEnumerable<MyCubeBlockDefinition> definitions)
    {
        var blocks = definitions
            .Where(d => d != null)
            .Select(d => new Block(d))
            .ToList();

        var result = new List<Entry>();

        foreach (IGrouping<string, Block> type in blocks.GroupBy(b => b.TypeId, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(new Entry
            {
                Kind = Kind.TypeId,
                Value = type.Key,
                Caption = $"{type.Key} (block type)",
                Detail = $"Every {type.Key} block: {Count(type)} · {Mods(type)}",
                Text = Text(type, includeSubtypes: false),
            });
        }

        foreach (IGrouping<string, Block> pair in blocks
                     .Where(b => !string.IsNullOrWhiteSpace(b.PairName))
                     .GroupBy(b => b.PairName, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(new Entry
            {
                Kind = Kind.BlockPairName,
                Value = pair.Key,
                Caption = $"{Names(pair)} (pair name)",
                Detail = $"{pair.First().TypeId} · {Sizes(pair)} · {Mods(pair)}",
                Text = Text(pair, includeSubtypes: true),
            });
        }

        foreach (IGrouping<string, Block> subtype in blocks
                     .Where(b => !string.IsNullOrWhiteSpace(b.SubtypeId))
                     .GroupBy(b => b.SubtypeId, StringComparer.OrdinalIgnoreCase))
        {
            Block first = subtype.First();
            result.Add(new Entry
            {
                Kind = Kind.SubtypeId,
                Value = subtype.Key,
                Caption = $"{Names(subtype)} (subtype)",
                Detail = $"{string.Join(", ", subtype.Select(b => b.TypeId).Distinct())} · {Sizes(subtype)} · pair {first.PairName} · {Mods(subtype)}",
                Text = Text(subtype, includeSubtypes: false),
            });
        }

        return result.ToArray();
    }

    private static string Count(IEnumerable<Block> blocks) =>
        blocks.Count() is var n && n == 1 ? "1 block" : $"{n} blocks";

    private static string Names(IEnumerable<Block> blocks) =>
        Limit(blocks.Select(b => b.DisplayName).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList(), 3)
        is var names && names.Length > 0 ? names : blocks.First().SubtypeId;

    private static string Sizes(IEnumerable<Block> blocks) =>
        string.Join(" + ", blocks.Select(b => b.Size).Distinct().OrderBy(s => s).Select(s => s == MyCubeSize.Large ? "large grid" : "small grid"));

    private static string Mods(IEnumerable<Block> blocks) =>
        Limit(blocks.Select(b => b.Mod).Distinct().OrderBy(m => m == "Vanilla" ? "" : m).ToList(), 2);

    private static string Limit(List<string> values, int shown) =>
        values.Count <= shown
            ? string.Join(", ", values)
            : $"{string.Join(", ", values.Take(shown))} and {values.Count - shown} more";

    private static string Text(IEnumerable<Block> blocks, bool includeSubtypes) =>
        string.Join(" ", blocks.SelectMany(b => new[]
        {
            b.DisplayName, b.TypeId, b.PairName, b.Mod, includeSubtypes ? b.SubtypeId : null,
        }).Where(s => !string.IsNullOrEmpty(s)).Distinct()).ToLowerInvariant();

    private readonly struct Block
    {
        public readonly string TypeId;
        public readonly string SubtypeId;
        public readonly string PairName;
        public readonly string DisplayName;
        public readonly string Mod;
        public readonly MyCubeSize Size;

        public Block(MyCubeBlockDefinition definition)
        {
            // Same names RuleMatches compares against
            TypeId = BlockLimitService.TypeName(definition);
            SubtypeId = definition.Id.SubtypeName ?? "";
            PairName = definition.BlockPairName ?? "";
            DisplayName = definition.DisplayNameText ?? "";
            Mod = definition.Context == null || definition.Context.IsBaseGame
                ? "Vanilla"
                : string.IsNullOrWhiteSpace(definition.Context.ModName) ? definition.Context.ModId : definition.Context.ModName;
            Size = definition.CubeSize;
        }
    }
}
