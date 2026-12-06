using System;
using System.IO;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using PluginSdk.Commands;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using ServerPlugin.Commands;
using Shared.Config;
using Shared.Logging;
using Shared.Patches;
using Shared.Plugin;
using VRage.FileSystem;
using VRage.Game;
using VRage.Plugins;

// Define assembly version when compiled by Magnetar
#if !LOCAL_BUILD
using System.Reflection;

[assembly: AssemblyVersion("1.1.3.0")]
[assembly: AssemblyFileVersion("1.1.3.0")]
#endif

namespace ServerPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin, ICommonPlugin
{
    public const string Name = "BlockLimits";
    public static Plugin Instance { get; private set; }

    public long Tick { get; private set; }
    public BlockLimitService Limits { get; private set; }
    private static bool failed;

    public IPluginLogger Log => Logger;
    private static readonly IPluginLogger Logger = new PluginLogger(Name);

    public PluginConfig PluginConfig => config?.Data;
    public IPluginConfig Config => PluginConfig;
    private PersistentConfig<PluginConfig> config;
    private static readonly string ConfigFileName = $"{Name}.cfg";

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public void Init(object gameInstance)
    {
#if DEBUG
        // Allow the debugger some time to connect once the plugin assembly is loaded
        Thread.Sleep(100);
#endif

        Instance = this;

        Log.Info("Loading");

        var configPath = Path.Combine(MyFileSystem.UserDataPath, ConfigFileName);
        config = PersistentConfig<PluginConfig>.Load(Log, configPath);

        var gameVersion = MyFinalBuildConstants.APP_VERSION_STRING.ToString();
        Common.SetPlugin(this, gameVersion, MyFileSystem.UserDataPath);

        Limits = new BlockLimitService();
        ServerCommands.Register(Assembly.GetExecutingAssembly(), typeof(BlockLimitCommands));
        MyCubeGrids.BlockBuilt += OnBlockBuilt;
        BlockDefinitionLookup.Register();

        if (!PatchHelpers.HarmonyPatchAll(Log, new Harmony(Name)))
        {
            failed = true;
            return;
        }

        Log.Debug("Successfully loaded");
    }

    public void Dispose()
    {
        try
        {
            // TODO: Save state and close resources here, called when the game exists (not guaranteed!)
            // IMPORTANT: Do NOT call harmony.UnpatchAll() here! It may break other plugins.
            MyCubeGrids.BlockBuilt -= OnBlockBuilt;
            BlockDefinitionLookup.Unregister();
            Limits?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Critical(ex, "Dispose failed");
        }

        Limits = null;
        Instance = null;
    }

    public void Update()
    {
        if (failed)
            return;
        
#if DEBUG
        CustomUpdate();
        Tick++;
#else        
        try
        {
            CustomUpdate();
            Tick++;
        }
        catch (Exception e)
        {
            Log.Critical(e, "Update failed");
            failed = true;
        }
#endif       
    }

    private void CustomUpdate()
    {
        PatchHelpers.PatchUpdates();

        // The config editor's block search; a failure there must not stop the limits
        try
        {
            BlockDefinitionLookup.Update();
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to list the block definitions for the config editor's search");
        }

        // Grids added and blocks changed get counted here as well, so a check
        // after a world load or a big paste doesn't wait for all of it
        if (Tick % 60 == 0 && Config?.Enabled == true)
            Limits?.Update();
    }

    private void OnBlockBuilt(MyCubeGrid grid, MySlimBlock block)
    {
        if (Config?.Enabled != true || grid == null || block == null)
            return;

        long identityId = block.BuiltBy != 0 ? block.BuiltBy : block.OwnerId;
        if (Limits.CanKeep(block, identityId, out string limitName))
            return;

        Log.Info("Removing block over limit '{0}': {1} on {2}", limitName, block.BlockDefinition.BlockPairName, grid.DisplayName);
        Notify(identityId, new Denial(limitName, 1, new[] { BlockLimitService.BlockName(block.BlockDefinition) }));
        grid.RemoveBlock(block);
    }

    /// <summary>Sends the deny message to a player</summary>
    public void Notify(long identityId, Denial denial)
    {
        if (identityId == 0 || denial == null)
            return;

        try
        {
            string message = string.IsNullOrWhiteSpace(Config?.DenyMessage)
                ? "Limit reached: {BC} blocks denied. BlockNames: {BL}"
                : Config.DenyMessage;

            message = message
                .Replace("{BC}", denial.Count.ToString())
                .Replace("{BL}", string.Join(", ", denial.Blocks))
                .Replace("{LIMIT}", denial.LimitName ?? "Block limit");

            MyVisualScriptLogicProvider.SendChatMessage(message, Name, identityId);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to send block limit denial message");
        }
    }
}
