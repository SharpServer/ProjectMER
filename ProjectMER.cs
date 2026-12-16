global using Logger = LabApi.Features.Console.Logger;
using System.IO;
using HarmonyLib;
using LabApi.Events.CustomHandlers;
using LabApi.Features.Wrappers;
using LabApi.Loader.Features.Paths;
using LabApi.Loader.Features.Plugins;
using ProjectMER.Configs;
using ProjectMER.Events.Handlers.Internal;
using ProjectMER.Features;
using ProjectMER.Features.DisplayKit;
using ProjectMER.Features.Extensions;
using ProjectMER.Features.Objects;

namespace ProjectMER;

public class ProjectMER : Plugin<Config>
{
	private Harmony _harmony;
	internal MapReloadService Reloads { get; } = new();

	public static ProjectMER Singleton { get; private set; }

	/// <summary>
	/// Gets the MapEditorReborn parent folder path.
	/// </summary>
	public static string PluginDir { get; private set; }

	/// <summary>
	/// Gets the folder path that is unique to the current server port.
	/// </summary>
	public static string PortDir { get; private set; }

	/// <summary>
	/// Gets the folder path in which the maps are stored.
	/// </summary>
	public static string MapsDir { get; private set; }

	/// <summary>
	/// Gets the folder path in which the schematics are stored.
	/// </summary>
	public static string SchematicsDir { get; private set; }

	/// <summary>
	/// Gets the folder path in which DisplayKit UI layouts (.dkui.json) are stored.
	/// </summary>
	public static string DisplayKitsDir { get; private set; }

	public GenericEventsHandler GenericEventsHandler { get; } = new();

	public ToolGunEventsHandler ToolGunEventsHandler { get; } = new();

	public ActionOnEventHandlers AcionOnEventHandlers { get; } = new();

	public PickupEventsHandler PickupEventsHandler { get; } = new();

	public LockerEventsHandler LockerEventsHandler { get; } = new();

	public override void Enable()
	{
		Singleton = this;
		_harmony = new Harmony($"michal78900.mapEditorReborn-{DateTime.Now.Ticks}");
		_harmony.PatchAll();

		PluginDir = Path.Combine(PathManager.Configs.FullName, "ProjectMER");
		PortDir = Path.Combine(PluginDir, Server.Port.ToString());
		MapsDir = Path.Combine(PortDir, "Maps");
		SchematicsDir = Path.Combine(PortDir, "Schematics");
		DisplayKitsDir = Path.Combine(PortDir, "DisplayKits");

		if (!Directory.Exists(PluginDir))
		{
			Logger.Warn("Plugin directory does not exist. Creating...");
			Directory.CreateDirectory(PluginDir);
		}

		if (!Directory.Exists(PortDir))
		{
			Logger.Warn("Port directory does not exist. Creating...");
			Directory.CreateDirectory(PortDir);
		}

		MigrateLegacyDirectory(Path.Combine(PluginDir, "Maps"), MapsDir);
		MigrateLegacyDirectory(Path.Combine(PluginDir, "Schematics"), SchematicsDir);

		if (!Directory.Exists(MapsDir))
		{
			Logger.Warn("Maps directory does not exist. Creating...");
			Directory.CreateDirectory(MapsDir);
		}

		if (!Directory.Exists(SchematicsDir))
		{
			Logger.Warn("Schematics directory does not exist. Creating...");
			Directory.CreateDirectory(SchematicsDir);
		}

		if (!Directory.Exists(DisplayKitsDir))
		{
			Directory.CreateDirectory(DisplayKitsDir);
		}

		CustomHandlersManager.RegisterEventsHandler(GenericEventsHandler);
		CustomHandlersManager.RegisterEventsHandler(ToolGunEventsHandler);
		CustomHandlersManager.RegisterEventsHandler(AcionOnEventHandlers);
		CustomHandlersManager.RegisterEventsHandler(PickupEventsHandler);
		CustomHandlersManager.RegisterEventsHandler(LockerEventsHandler);
		PrimitiveTransformSync.StartSync();
		PrimitiveOptimizationManager.Start();
		CullingManager.Start();
		TeleporterVoice.Start();
		DisplayKitLayoutManager.Start();

		Reloads.Start(Config!.EnableFileSystemWatcher);
	}

	private static void MigrateLegacyDirectory(string legacyDir, string newDir)
	{
		if (!Directory.Exists(legacyDir) || Directory.Exists(newDir))
			return;

		try
		{
			Logger.Warn($"Migrating legacy directory '{legacyDir}' to '{newDir}'...");
			Directory.Move(legacyDir, newDir);
		}
		catch (Exception e)
		{
			Logger.Error($"Failed to migrate '{legacyDir}' to '{newDir}': {e.Message}");
		}
	}

	public override void Disable()
	{
		Reloads.Stop();
		DisplayKitLayoutManager.Stop();
		Events.Handlers.Internal.GenericEventsHandler.ClearEditorState();
		TeleporterVoice.Stop();
		CullingManager.Stop();
		// Plugin hot-unload is rare, but surviving schematics must remain valid after our
		// client-only IDs disappear. Restore native objects even if this is a one-time burst.
		PrimitiveOptimizationManager.Stop(restoreNative: true);
		PrimitiveTransformSync.StopSync();
		_harmony.UnpatchAll();

		CustomHandlersManager.UnregisterEventsHandler(GenericEventsHandler);
		CustomHandlersManager.UnregisterEventsHandler(ToolGunEventsHandler);
		CustomHandlersManager.UnregisterEventsHandler(AcionOnEventHandlers);
		CustomHandlersManager.UnregisterEventsHandler(PickupEventsHandler);
		CustomHandlersManager.UnregisterEventsHandler(LockerEventsHandler);

		Singleton = null!;
	}

	public override string Name => "ProjectMER";

	public override string Description => "MER LabAPI";

	public override string Author => "Michal78900";

	public override Version Version => new Version(2025, 11, 2, 1);

	public override Version RequiredApiVersion => new Version(2, 0, 0, 0);
}
