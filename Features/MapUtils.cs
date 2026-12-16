using MEC;
using ProjectMER.Features.Objects;
using ProjectMER.Features.Serializable;
using ProjectMER.Features.Serializable.Schematics;
using ProjectMER.Features.ToolGun;
using Utf8Json;
using YamlDotNet.Core;

namespace ProjectMER.Features;

public static class MapUtils
{
	public const string UntitledMapName = "Untitled";

	/// <summary>分散ロードの1フレームあたり処理時間バジェット（ミリ秒）。</summary>
	public const float DefaultLoadFrameBudgetMs = 8f;

	/// <summary>プレイヤーが 1 人も接続していないときの 1 フレームあたりバジェット（ミリ秒）。</summary>
	private const float UnattendedLoadFrameBudgetMs = 50f;

	/// <summary>アイドルモード中（既定 1 fps）の 1 フレームあたりバジェット（ミリ秒）。</summary>
	private const float IdleLoadFrameBudgetMs = 500f;

	private static int _attendanceFrame = -1;
	private static bool _isUnattended;

	private static readonly Dictionary<string, CoroutineHandle> StaggeredLoads = [];

	internal sealed class SchematicDataLoadResult
	{
		public SchematicDataLoadResult(SchematicObjectDataList? data, Exception? error, string? directoryPath = null)
		{
			Data = data;
			Error = error;
			DirectoryPath = directoryPath;
		}

		public SchematicObjectDataList? Data { get; }

		public Exception? Error { get; }

		public string? DirectoryPath { get; }
	}

	public static MapSchematic UntitledMap => LoadedMaps.GetOrAdd(UntitledMapName, () => new(UntitledMapName));

	public static Dictionary<string, MapSchematic> LoadedMaps { get; private set; } = [];

	/// <summary>True while one or more map schematics are still being loaded across frames.</summary>
	internal static bool IsAnyStaggeredLoadInProgress => StaggeredLoads.Count > 0;

	/// <summary>カクつきを感じるプレイヤーが 1 人もいないか（フレームごとに 1 回だけ判定する）。</summary>
	internal static bool IsUnattended
	{
		get
		{
			int frame = UnityEngine.Time.frameCount;
			if (_attendanceFrame != frame)
			{
				_attendanceFrame = frame;
				_isUnattended = !ReferenceHub.AllHubs.Any(hub =>
					hub != null && hub.Mode == CentralAuth.ClientInstanceMode.ReadyClient);
			}

			return _isUnattended;
		}
	}

	/// <summary>
	/// 現在のフレームで使ってよいロード時間。プレイヤーがいない間は大きく取り、
	/// アイドルモードの 1 fps に引きずられてロードが何分にも伸びるのを防ぐ。
	/// </summary>
	internal static float GetLoadFrameBudgetMs(float configuredMs)
	{
		if (!IsUnattended)
			return configuredMs;

		return Math.Max(configuredMs, IdleMode.IdleModeActive ? IdleLoadFrameBudgetMs : UnattendedLoadFrameBudgetMs);
	}

	public static void SaveMap(string mapName)
	{
		if (mapName == UntitledMapName)
			throw new InvalidOperationException("This map name is reserved for internal use!");

		bool isLoaded = LoadedMaps.TryGetValue(mapName, out MapSchematic map);
		if (isLoaded) // Map is already loaded
		{
			map.Merge(UntitledMap);
		}
		else if (TryGetMapData(mapName, out map)) // Map isn't loaded but map file exists
		{
			map.Merge(UntitledMap);
		}
		else // Map isn't loaded and map file doesn't exist
		{
			map = new MapSchematic(mapName).Merge(UntitledMap);
		}

		string path = Path.Combine(ProjectMER.MapsDir, $"{mapName}.yml");
		File.WriteAllText(path, YamlParser.Serializer.Serialize(map));
		map.IsDirty = false;

		MapSchematic untitledMap = UntitledMap;
		foreach (MapEditorObject mapEditorObject in untitledMap.SpawnedObjects)
		{
			mapEditorObject.MoveToMap(mapName);
			map.SpawnedObjects.Add(mapEditorObject);
		}

		untitledMap.SpawnedObjects.Clear();
		LoadedMaps.Remove(UntitledMapName);

		if (!isLoaded)
			LoadedMaps.Add(mapName, map);
		EditorHistory.RebaseMap(untitledMap, map);
	}

	public static void LoadMap(string mapName)
	{
		MapSchematic map = GetMapData(mapName);
		UnloadMap(mapName);
		map.Reload(GetPrioritySchematicNames());

		LoadedMaps.Add(mapName, map);
	}

	/// <summary>
	/// マップを複数フレームへ分散してロードする（1フレームの処理時間ストールを避ける）。
	/// ロード開始時点で <see cref="LoadedMaps"/> に登録され、SpawnedObjects は徐々に増える。
	/// <see cref="Configs.Config.PrioritySchematics"/> に指定したスキマティックは他より先に処理される。
	/// </summary>
	public static CoroutineHandle LoadMapStaggered(string mapName, float frameBudgetMs = DefaultLoadFrameBudgetMs)
	{
		return LoadMapStaggered(mapName, GetMapData(mapName), frameBudgetMs);
	}

	internal static CoroutineHandle LoadMapStaggered(string mapName, MapSchematic map, float frameBudgetMs)
	{
		UnloadMap(mapName);
		LoadedMaps.Add(mapName, map);

		CoroutineHandle handle = Timing.RunCoroutine(RunStaggeredLoad(mapName, map, frameBudgetMs));
		// MEC can finish a small map before RunCoroutine returns.
		if (handle.IsRunning)
			StaggeredLoads[mapName] = handle;
		return handle;
	}

	private static IEnumerator<float> RunStaggeredLoad(string mapName, MapSchematic map, float frameBudgetMs)
	{
		IEnumerator<float> reload = map.ReloadStaggered(frameBudgetMs, GetPrioritySchematicNames());
		try
		{
			while (true)
			{
				// ロード中にアンロード / 別ロードへ差し替えられたら中断する
				if (!LoadedMaps.TryGetValue(mapName, out MapSchematic current) || current != map)
					yield break;

				if (!reload.MoveNext())
					break;

				yield return reload.Current;
			}
		}
		finally
		{
			if (LoadedMaps.TryGetValue(mapName, out var current) && current == map)
				StaggeredLoads.Remove(mapName);
			reload.Dispose();
		}
		Logger.Debug($"Staggered load of map {mapName} completed ({map.SpawnedObjects.Count} objects).");
	}

	private static List<string> GetPrioritySchematicNames()
		=> ProjectMER.Singleton?.Config?.PrioritySchematics ?? [];

	/// <summary>
	/// Clears map bookkeeping at a round boundary without destroying scene objects.
	/// The server owns the scene teardown during a round restart; ProjectMER only
	/// needs to stop pending work and forget references from the previous round.
	/// </summary>
	public static void ResetRoundState()
	{
		foreach (CoroutineHandle staggeredHandle in StaggeredLoads.Values.ToArray())
		{
			if (staggeredHandle.IsRunning)
				Timing.KillCoroutines(staggeredHandle);
		}

		StaggeredLoads.Clear();

		foreach (MapSchematic map in LoadedMaps.Values)
			map.SpawnedObjects.Clear();

		LoadedMaps.Clear();
	}

	public static bool UnloadMap(string mapName)
	{
		if (StaggeredLoads.TryGetValue(mapName, out CoroutineHandle staggeredHandle))
		{
			Timing.KillCoroutines(staggeredHandle);
			StaggeredLoads.Remove(mapName);
		}

		if (!LoadedMaps.TryGetValue(mapName, out MapSchematic? unloadedMap))
			return false;

		foreach (MapEditorObject mapEditorObject in unloadedMap.SpawnedObjects)
		{
			if (mapEditorObject != null)
				mapEditorObject.Destroy();
		}

		LoadedMaps.Remove(mapName);
		EditorHistory.ForgetMap(unloadedMap);
		ToolGunHandler.RefreshSelections();
		return true;
	}

	public static bool TryGetMapData(string mapName, out MapSchematic mapSchematic)
	{
		try
		{
			mapSchematic = GetMapData(mapName);
			return true;
		}
		catch (Exception)
		{
			mapSchematic = null!;
			return false;
		}
	}

	public static MapSchematic GetMapData(string mapName)
	{
		MapSchematic map;

		string path = Path.Combine(ProjectMER.MapsDir, $"{mapName}.yml");
		if (!File.Exists(path))
		{
			string error = $"Failed to load map data: File {mapName}.yml does not exist!";
			throw new FileNotFoundException(error);
		}

		try
		{
			map = YamlParser.Deserializer.Deserialize<MapSchematic>(File.ReadAllText(path));
			map.Name = mapName;
		}
		catch (YamlException e)
		{
			string error = $"Failed to load map data: File {mapName}.yml has YAML errors!\n{e.ToString().Split('\n')[0]}";
			throw new YamlException(error);
		}

		return map;
	}

	public static bool TryGetSchematicDataByName(string schematicName, out SchematicObjectDataList data)
	{
		try
		{
			data = GetSchematicDataByName(schematicName);
			return true;
		}
		catch (Exception)
		{
			data = null!;
			return false;
		}
	}

	public static SchematicObjectDataList GetSchematicDataByName(string schematicName)
	{
		SchematicObjectDataList data;
		string schematicDirPath = Path.Combine(ProjectMER.SchematicsDir, schematicName);
		string schematicJsonPath = Path.Combine(schematicDirPath, $"{schematicName}.json");
		string misplacedSchematicJsonPath = schematicDirPath + ".json";

		if (!Directory.Exists(schematicDirPath))
		{
			// Some users may throw a single JSON file into Schematics folder, this automatically creates and moved the file to the correct schematic directory.
			if (File.Exists(misplacedSchematicJsonPath))
			{
				Directory.CreateDirectory(schematicDirPath);
				File.Move(misplacedSchematicJsonPath, schematicJsonPath);
				return GetSchematicDataByName(schematicName);
			}

			string error = $"Failed to load schematic data: Directory {schematicName} does not exist!";
			Logger.Error(error);
			throw new DirectoryNotFoundException(error);
		}

		if (!File.Exists(schematicJsonPath))
		{
			// Same as above but with the folder existing and file not being there for some reason.
			if (File.Exists(misplacedSchematicJsonPath))
			{
				File.Move(misplacedSchematicJsonPath, schematicJsonPath);
				return GetSchematicDataByName(schematicName);
			}

			string error = $"Failed to load schematic data: File {schematicName}.json does not exist!";
			Logger.Error(error);
			throw new FileNotFoundException(error);
		}

		try
		{
			data = SchematicDataLoader.Load(schematicJsonPath);
			data.Path = schematicDirPath;
		}
		catch (JsonParsingException e)
		{
			string error = $"Failed to load schematic data: File {schematicName}.json has JSON errors!\n{e.ToString().Split('\n')[0]}";
			Logger.Error(error);
			throw new JsonParsingException(error);
		}

		return data;
	}

	/// <summary>
	/// Reads and deserializes schematic data for the staggered spawn path without blocking the main thread.
	/// Path validation and any file relocation remain on the calling thread; only the JSON read and parse are
	/// executed by the worker task.
	/// </summary>
	internal static Task<SchematicDataLoadResult> LoadSchematicDataForStaggeredAsync(string schematicName)
	{
		string schematicDirPath;
		string schematicJsonPath;
		string misplacedSchematicJsonPath;

		try
		{
			schematicDirPath = Path.Combine(ProjectMER.SchematicsDir, schematicName);
			schematicJsonPath = Path.Combine(schematicDirPath, $"{schematicName}.json");
			misplacedSchematicJsonPath = schematicDirPath + ".json";

			if (!Directory.Exists(schematicDirPath))
			{
				// Keep the same compatibility behavior as the synchronous loader for a loose JSON file.
				if (File.Exists(misplacedSchematicJsonPath))
				{
					Directory.CreateDirectory(schematicDirPath);
					File.Move(misplacedSchematicJsonPath, schematicJsonPath);
				}
				else
				{
					string error = $"Failed to load schematic data: Directory {schematicName} does not exist!";
					Logger.Error(error);
					return Task.FromResult(new SchematicDataLoadResult(null, null));
				}
			}

			if (!File.Exists(schematicJsonPath))
			{
				// Same compatibility behavior when the directory exists but the JSON is still loose.
				if (File.Exists(misplacedSchematicJsonPath))
				{
					File.Move(misplacedSchematicJsonPath, schematicJsonPath);
				}
				else
				{
					string error = $"Failed to load schematic data: File {schematicName}.json does not exist!";
					Logger.Error(error);
					return Task.FromResult(new SchematicDataLoadResult(null, null));
				}
			}
		}
		catch (Exception)
		{
			// TryGetSchematicDataByName suppresses filesystem errors; preserve that behavior for staggered loads.
			return Task.FromResult(new SchematicDataLoadResult(null, null));
		}

		return Task.Run(() =>
		{
			try
			{
				// Do not move Unity/Mirror access into this task. These are the only expensive operations that run
				// away from the main thread for the staggered spawn path.
				SchematicObjectDataList data = SchematicDataLoader.Load(schematicJsonPath);
				return new SchematicDataLoadResult(data, null, schematicDirPath);
			}
			catch (Exception error)
			{
				// Return the error so the MEC coroutine can observe/log it on the main thread. This also avoids an
				// unobserved fault if the map is unloaded while the worker is still parsing.
				return new SchematicDataLoadResult(null, error);
			}
		});
	}

	/// <summary>解析済みスキマティック JSON のキャッシュを破棄する。</summary>
	public static void ClearSchematicDataCache() => SchematicDataLoader.Clear();

	public static string[] GetAvailableSchematicNames() => Directory.GetFiles(ProjectMER.SchematicsDir, "*.json", SearchOption.AllDirectories).Select(Path.GetFileNameWithoutExtension).Where(x => !x.Contains('-')).ToArray();

	public static string GetColoredMapName(string mapName)
	{
		if (mapName == UntitledMapName)
			return $"<color=grey><b><i>{UntitledMapName}</i></b></color>";

		bool isDirty = false;
		if (LoadedMaps.TryGetValue(mapName, out MapSchematic mapSchematic))
			isDirty = mapSchematic.IsDirty;

		return isDirty ? $"<i>{GetColoredString(mapName)}</i>" : GetColoredString(mapName);
	}

	public static string GetColoredString(string s)
	{
		uint value = Math.Min(((uint)s.GetHashCode()) / 255, 16777215);
		string colorHex = value.ToString("X6");
		return $"<color=#{colorHex}><b>{s}</b></color>";
	}
}
