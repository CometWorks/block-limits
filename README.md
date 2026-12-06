# BlockLimits

BlockLimits is a Space Engineers dedicated server plugin for Magnetar. It is a PluginSDK rewrite of the old Torch BlockLimiter plugin.

This port provides:

- Magnetar/PluginSDK server configuration
- Block limit rules by player, faction, and grid
- Optional vanilla block type limit import
- Grid size limits
- Grid count limits per player
- `!blocklimit` server commands
- Cross-plugin API: `BlockLimits.PluginApi.Limits.CanAdd(...)`

Nexus synchronization from the Torch plugin is intentionally not included.

## Configuring rules in Quasar

In Quasar's plugin configuration editor, each rule's `BlockList` has a search box. Type part of
a block's name, type id, subtype id, pair name or mod name, and the running server lists the
matching blocks of the world it loaded, vanilla and modded. Click one to add it to the list:

- a **block type** (`Reactor`) matches every block of that type, modded ones included;
- a **pair name** (`LargeReactor`) matches the small and large grid variants of one block;
- a **subtype** (`LargeBlockLargeGenerator`) matches that one block.

`SearchType` still decides which of the three a rule compares against (`Auto` tries them
all). You can type values by hand as before. The search needs a Magnetar whose PluginSdk
has config lookups (`[Lookup]`), and it answers once the world has loaded.

## What is checked

- **Building a block** with the cube builder or by welding a projection. A block over a
  limit is removed as soon as it is built.
- **Pasting** a grid, or pasting blocks onto a grid, by a player: clipboard paste,
  admin paste or a Remote API paste. All pasted blocks count toward the limits
  together, and a paste over any limit fails as a whole.
- **Merging** two grids with merge blocks, or two stations that touch. A merge that
  would take the merged grid over a grid rule or a grid size limit is refused: the
  grids stay apart, and merge blocks switch off so they don't keep trying.
- **Starting a new grid** with the cube builder, and pasting one, against
  `MaxSmallGridsPerPlayer` and `MaxLargeGridsPerPlayer`. A grid counts for its big
  owners, or for the players who built most of it while it has no owner. A grid with
  its rotor, hinge and piston subgrids counts as one. A grid split or an ownership
  change may take a player over the limit; they can't start or paste another grid
  until they are back under it.

The player gets the deny message in chat (`DenyMessage`; `{LIMIT}` names the rule, or
`Grid size`, `Small grids per player`, `Large grids per player`). Admins are limited
like everyone else: use a rule's `Exceptions` for players, factions or grids a rule
should leave alone.

Grids the server or another plugin spawns (prefabs, respawn ships, NPCs, a
projector's "spawn projection", grid restores) are not checked. A plugin that spawns
grids for a player should ask `BlockLimits.PluginApi.Limits.CanAdd` first.

## Commands

- `!blocklimit enable [true|false]`
- `!blocklimit update`
- `!blocklimit mylimit`
- `!blocklimit limits`
- `!blocklimit pairnames [blockType]`

## Build

Build with:

```bash
dotnet build BlockLimits.sln -c Release
```

The plugin version lives in `Version.Build.props`. Bump the version there.

`Directory.Build.props` auto-detects the Dedicated Server (`Dedicated64`) and the Magnetar
installation holding `PluginSdk.dll` (`Magnetar`). To override them, put your local paths into
`Directory.Build.props.user`, which is not committed. Running `setup.py` writes that file for you.

## Development

Load the working copy through a Magnetar development folder: start Magnetar with `-sources` and
add the repository with the Sources button. Magnetar then compiles the plugin from source.

Builds deploy nothing by default. To copy the build into Magnetar's `Local` plugin folder, set
`MagnetarData` to the Magnetar config folder (the one holding `Local`, `Sources` and `Profiles`)
in `Directory.Build.props.user`, or pass it to a single build:

```bash
dotnet build BlockLimits.sln -p:MagnetarData=$HOME/.config/Magnetar/Magnetar
```

## Tests

`tests/` holds an in-game test suite. It starts a Magnetar server with this working copy
of the plugin, joins it with two headless game clients and drives them through the
[Remote plugin](https://github.com/CometWorks/remote): player A is an administrator,
player B has no rights. The players place blocks the way the cube builder does, run the
chat commands and read the replies, and the tests check the results on the server.
It runs on Linux only.

What it covers:

- Rules by player, faction and grid, matched by type, subtype, pair name or any of
  them, with block groups, grid types, exceptions (player, grid, faction), NPC blocks,
  a zero limit and the denial message (`test_rules.py`)
- The grid size limits (`test_grid_size.py`)
- The grid count limits per player: a new grid from the cube builder and a pasted
  grid, for an administrator and for a player without rights; a split and an
  ownership change over the limit (`test_grid_size.py`)
- Grids merging with merge blocks or as touching stations, the merge messages'
  10 seconds, splitting, pasted (with the game's "paste failed" notice and the paste
  spinner), pasted onto a grid and welded from a projection (`test_grids.py`)
- The `!blocklimit` commands, their permissions and bad input (`test_commands.py`)
- `BlockLimits.PluginApi.Limits.CanAdd` (`test_api.py`)
- Importing the vanilla block type limits (`test_vanilla.py`)
- The config editor's block search (`test_lookup.py`)
- The config and the counts across a server restart, and a broken config file
  (`test_restart.py`)

The test world is the game's Empty World with the test players, a faction and a row of
pads to build on, written fresh for every run. `tests/probe` is a test-only server
plugin the server loads next to Block Limits: it calls the cross-plugin API, reads the
plugin's counts, reads whether a block is switched on, puts components into a
player's inventory and puts a new config into the running plugin, so the tests don't
need a restart for each config.

### Running

You need the Space Engineers client and Dedicated Server from Steam, Magnetar and
Pulsar installed, [uv](https://docs.astral.sh/uv/), and working copies of
[Remote](https://github.com/CometWorks/remote) (with `character/build-grid` and
`blueprints/paste-to-grid`) and
[DirectTransport](https://github.com/CometWorks/direct-transport). The rig takes the
ports, client ids and folders from a test slot of the `se` workspace
(`testing/parallel-test-work`), and waits for free memory before each process it starts.

```bash
uv run pytest
```

The grid tests also run in a survival world, where player A has creative tools on and
player B builds with materials (B is a space master there, so the rig can move it to
the pads). The welding test is skipped there:

```bash
BL_SURVIVAL=1 uv run pytest tests/test_grids.py tests/test_grid_size.py
```

The server and the clients download their hub plugins from GitHub. Where GitHub's API
rate limits you, export `PULSAR_GITHUB_TOKEN`; Pulsar and Magnetar read it.

A full run takes about 35 minutes, the survival run about 13, most of it the server and clients starting.
`tests/rig.py` lists the environment variables that point the rig at other
installations and working copies. To keep the server and clients running between
runs while you work on a test:

```bash
uv run python tests/session.py start
BL_ATTACH=1 BL_KEEP=1 uv run pytest tests/test_rules.py
uv run python tests/session.py stop
```

### Benchmark

`tests/bench.py` measures how the plugin's costs change as the world grows. It starts
one server and no clients, under the workspace's `run-bench.sh`, so nothing else of
Space Engineers 1 runs on the machine meanwhile. The probe adds static grids of 512
blocks until the world reaches each size, then times the plugin's update per tick, a
block built, `CanAdd`, the grid count check and a paste check. `--check` fails when one
of them grows more than three times from the smallest world to the largest and ends
above 1 ms.

```bash
uv run python tests/bench.py --sizes 20000,100000,250000 --check
```

It takes about 5 minutes.

Functionality is inspired by and reimplements the original Torch plugin
BlockLimiter by N1Ran: https://github.com/N1Ran/BlockLimiter
