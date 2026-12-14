using System;
using System.Collections.Generic;
using System.IO;
using CentralAuth;
using global::DisplayKit;
using global::DisplayKit.Elements;
using global::DisplayKit.Interfaces;
using ProjectMER.Patches;

namespace ProjectMER.Features.DisplayKit;

/// <summary>
/// ProjectMER の DisplayKit レイアウト（<c>.dkui.json</c>）の読込・保存・配置・ホットリロード・
/// グローバル Canvas の認証後同期を統合管理するサービスです。
/// </summary>
public static class DisplayKitLayoutManager
{
	public const string FileExtension = ".dkui.json";

	private static readonly Dictionary<uint, PlayerLayoutSession> PlayerSessions = new();
	private static readonly Dictionary<string, DisplayKitLayoutInstance> GlobalLayouts = new(StringComparer.Ordinal);
	private static bool _started;

	public static string DisplayKitsDir => ProjectMER.DisplayKitsDir;

	public static void Start()
	{
		if (_started)
			return;

		_started = true;
		PlayerAuthenticationManager.OnInstanceModeChanged += OnInstanceModeChanged;
	}

	public static void Stop()
	{
		if (_started)
		{
			PlayerAuthenticationManager.OnInstanceModeChanged -= OnInstanceModeChanged;
			_started = false;
		}

		ResetRoundState();
	}

	public static void ResetRoundState()
	{
		foreach (PlayerLayoutSession session in new List<PlayerLayoutSession>(PlayerSessions.Values))
			session.DisposeAll();
		PlayerSessions.Clear();

		foreach (DisplayKitLayoutInstance global in new List<DisplayKitLayoutInstance>(GlobalLayouts.Values))
			global.Dispose();
		GlobalLayouts.Clear();
	}

	public static void ForgetPlayer(ReferenceHub? hub)
	{
		if (hub == null || hub.netId == 0)
			return;

		if (!PlayerSessions.TryGetValue(hub.netId, out PlayerLayoutSession session))
			return;

		PlayerSessions.Remove(hub.netId);
		session.DisposeAll();
	}

	public static string ResolvePath(string nameOrPath)
	{
		if (Path.IsPathRooted(nameOrPath))
			return nameOrPath;

		string clean = nameOrPath.Trim();
		if (!clean.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
			clean += FileExtension;

		return Path.Combine(DisplayKitsDir, clean);
	}

	public static IReadOnlyList<string> ListLayoutNames()
	{
		if (string.IsNullOrEmpty(DisplayKitsDir) || !Directory.Exists(DisplayKitsDir))
			return [];

		var names = new List<string>();
		foreach (string file in Directory.GetFiles(DisplayKitsDir, "*" + FileExtension, SearchOption.AllDirectories))
		{
			string rel = file.Substring(DisplayKitsDir.Length)
				.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (rel.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase))
				rel = rel.Substring(0, rel.Length - FileExtension.Length);
			names.Add(rel.Replace('\\', '/'));
		}

		names.Sort(StringComparer.OrdinalIgnoreCase);
		return names;
	}

	public static DisplayKitDocument? LoadDocument(string nameOrPath, out string? error)
	{
		string path = ResolvePath(nameOrPath);
		if (!File.Exists(path))
		{
			error = $"DisplayKit レイアウトが見つかりません: {path}";
			return null;
		}

		try
		{
			DisplayKitDocument? doc = DisplayKitDocument.ParseJson(File.ReadAllBytes(path));
			if (doc == null)
			{
				error = $"DisplayKit JSON の読込結果が空でした: {path}";
				return null;
			}

			error = null;
			return doc;
		}
		catch (Exception ex)
		{
			error = $"DisplayKit JSON の解析に失敗しました ({Path.GetFileName(path)}): {ex.Message}";
			return null;
		}
	}

	public static string SaveDocument(DisplayKitDocument document, string? nameOrPath = null)
	{
		if (!string.IsNullOrEmpty(DisplayKitsDir) && !Directory.Exists(DisplayKitsDir))
			Directory.CreateDirectory(DisplayKitsDir);

		string target = ResolvePath(string.IsNullOrWhiteSpace(nameOrPath) ? document.Name : nameOrPath!);
		string? parent = Path.GetDirectoryName(target);
		if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
			Directory.CreateDirectory(parent);

		File.WriteAllText(target, document.ToPrettyJson());
		return target;
	}

	/// <summary>ファイル名（拡張子省略可）からプレイヤーへレイアウトをマウントします。</summary>
	public static DisplayKitLayoutInstance? MountFileForPlayer(
		ReferenceHub? hub,
		string nameOrPath,
		out string? error,
		string? slotId = null,
		IReadOnlyDictionary<string, string>? placeholders = null)
	{
		DisplayKitDocument? doc = LoadDocument(nameOrPath, out error);
		if (doc == null)
			return null;

		string resolvedSlot = string.IsNullOrWhiteSpace(slotId) ? $"dkui:{nameOrPath}" : slotId!;
		DisplayKitLayoutInstance? instance = MountForPlayer(hub, resolvedSlot, doc, nameOrPath, placeholders);
		if (instance == null)
			error = "対象プレイヤーが DisplayKit 受信可能状態（ReadyClient）ではありません。";

		return instance;
	}

	/// <summary>メモリ上の <see cref="DisplayKitDocument"/> をプレイヤーへマウントします。</summary>
	public static DisplayKitLayoutInstance? MountForPlayer(
		ReferenceHub? hub,
		string slotId,
		DisplayKitDocument document,
		string? sourceName = null,
		IReadOnlyDictionary<string, string>? placeholders = null)
	{
		if (string.IsNullOrWhiteSpace(slotId) || document == null || !DisplayKitSafetyPatch.IsDisplayKitReadyHub(hub))
			return null;

		uint netId = hub!.netId;
		int connectionId = hub.connectionToClient.connectionId;
		if (netId == 0)
			return null;

		PlayerLayoutSession session = GetOrCreateSession(netId, connectionId);
		DisplayCanvas canvas = DisplayCanvas.Create();
		var elementsById = new Dictionary<string, IDisplayElement>(StringComparer.Ordinal);

		try
		{
			DisplayKitNodeApplier.BuildIntoCanvas(canvas, document, elementsById, placeholders);
			session.RemoveSlot(slotId);
			canvas.Spawn(connectionId);

			var instance = new DisplayKitLayoutInstance(
				slotId,
				sourceName,
				canvas,
				elementsById,
				() => session.ForgetSlotReference(slotId, canvas));

			session.Slots[slotId] = new MountedEntry(instance, sourceName, placeholders);
			return instance;
		}
		catch (Exception ex)
		{
			Logger.Error($"[ProjectMER] [DisplayKit] レイアウト '{slotId}' の構築に失敗しました: {ex}");
			DestroyCanvasSafe(canvas);
			return null;
		}
	}

	/// <summary>全 ReadyClient 向けにグローバル DisplayKit レイアウトをマウントします。</summary>
	public static DisplayKitLayoutInstance? MountGlobal(
		string slotId,
		DisplayKitDocument document,
		string? sourceName = null,
		IReadOnlyDictionary<string, string>? placeholders = null)
	{
		if (string.IsNullOrWhiteSpace(slotId) || document == null)
			return null;

		DisplayCanvas canvas = DisplayCanvas.Create();
		var elementsById = new Dictionary<string, IDisplayElement>(StringComparer.Ordinal);

		try
		{
			DisplayKitNodeApplier.BuildIntoCanvas(canvas, document, elementsById, placeholders);
			if (GlobalLayouts.TryGetValue(slotId, out DisplayKitLayoutInstance existing))
			{
				GlobalLayouts.Remove(slotId);
				existing.Dispose();
			}

			canvas.Spawn();
			var instance = new DisplayKitLayoutInstance(
				slotId,
				sourceName,
				canvas,
				elementsById,
				() =>
				{
					if (GlobalLayouts.TryGetValue(slotId, out DisplayKitLayoutInstance current) && ReferenceEquals(current.Canvas, canvas))
						GlobalLayouts.Remove(slotId);
				});

			GlobalLayouts[slotId] = instance;
			return instance;
		}
		catch (Exception ex)
		{
			Logger.Error($"[ProjectMER] [DisplayKit] グローバルレイアウト '{slotId}' の構築に失敗しました: {ex}");
			DestroyCanvasSafe(canvas);
			return null;
		}
	}

	public static bool UnmountForPlayer(ReferenceHub? hub, string slotId)
	{
		if (hub == null || hub.netId == 0 || string.IsNullOrWhiteSpace(slotId))
			return false;

		return PlayerSessions.TryGetValue(hub.netId, out PlayerLayoutSession session) &&
		       session.RemoveSlot(slotId);
	}

	public static int ClearPlayer(ReferenceHub? hub)
	{
		if (hub == null || hub.netId == 0)
			return 0;

		if (!PlayerSessions.TryGetValue(hub.netId, out PlayerLayoutSession session))
			return 0;

		int count = session.Slots.Count;
		PlayerSessions.Remove(hub.netId);
		session.DisposeAll();
		return count;
	}

	public static IReadOnlyList<string> GetPlayerSlotIds(ReferenceHub? hub)
	{
		if (hub == null || hub.netId == 0 || !PlayerSessions.TryGetValue(hub.netId, out PlayerLayoutSession session))
			return [];

		return [.. session.Slots.Keys];
	}

	/// <summary>対象プレイヤーがマウント中のファイル由来レイアウトをディスクから再読込して差し替えます。</summary>
	public static int ReloadForPlayer(ReferenceHub? hub, string? filterName, out List<string> errors)
	{
		errors = [];
		if (hub == null || hub.netId == 0 || !PlayerSessions.TryGetValue(hub.netId, out PlayerLayoutSession session))
			return 0;

		int reloaded = 0;
		var snapshot = new List<KeyValuePair<string, MountedEntry>>(session.Slots);
		foreach (KeyValuePair<string, MountedEntry> pair in snapshot)
		{
			string? src = pair.Value.SourceName;
			if (string.IsNullOrWhiteSpace(src))
				continue;

			if (!string.IsNullOrWhiteSpace(filterName) &&
			    !string.Equals(src, filterName, StringComparison.OrdinalIgnoreCase) &&
			    !string.Equals(pair.Key, filterName, StringComparison.OrdinalIgnoreCase))
				continue;

			DisplayKitDocument? doc = LoadDocument(src!, out string? err);
			if (doc == null)
			{
				if (!string.IsNullOrEmpty(err))
					errors.Add(err!);
				continue;
			}

			if (MountForPlayer(hub, pair.Key, doc, src, pair.Value.Placeholders) != null)
				reloaded++;
		}

		return reloaded;
	}

	internal static void DestroyCanvasSafe(DisplayCanvas? canvas)
	{
		if (canvas == null)
			return;

		try
		{
			canvas.Destroy();
		}
		catch (Exception ex)
		{
			Logger.Debug($"[ProjectMER] [DisplayKit] Canvas 破棄時の例外を無視しました: {ex.Message}");
		}
	}

	private static void OnInstanceModeChanged(ReferenceHub hub, ClientInstanceMode mode)
	{
		if (mode != ClientInstanceMode.ReadyClient || !DisplayKitSafetyPatch.IsDisplayKitReadyHub(hub))
			return;

		int connId = hub.connectionToClient.connectionId;
		foreach (DisplayCanvas canvas in new List<DisplayCanvas>(DisplayKitManager.ServerCanvases.Values))
		{
			if (canvas != null && canvas.IsGloballySpawned && !canvas.Observers.ContainsKey(connId))
				canvas.Spawn(connId);
		}
	}

	private static PlayerLayoutSession GetOrCreateSession(uint netId, int connectionId)
	{
		if (PlayerSessions.TryGetValue(netId, out PlayerLayoutSession existing))
		{
			if (existing.ConnectionId == connectionId)
				return existing;

			existing.DisposeAll();
			PlayerSessions.Remove(netId);
		}

		var created = new PlayerLayoutSession(connectionId);
		PlayerSessions[netId] = created;
		return created;
	}

	private readonly struct MountedEntry
	{
		public MountedEntry(DisplayKitLayoutInstance instance, string? sourceName, IReadOnlyDictionary<string, string>? placeholders)
		{
			Instance = instance;
			SourceName = sourceName;
			Placeholders = placeholders;
		}

		public DisplayKitLayoutInstance Instance { get; }
		public string? SourceName { get; }
		public IReadOnlyDictionary<string, string>? Placeholders { get; }
	}

	private sealed class PlayerLayoutSession
	{
		public PlayerLayoutSession(int connectionId) => ConnectionId = connectionId;

		public int ConnectionId { get; }
		public Dictionary<string, MountedEntry> Slots { get; } = new(StringComparer.Ordinal);

		public bool RemoveSlot(string slotId)
		{
			if (!Slots.TryGetValue(slotId, out MountedEntry entry))
				return false;

			Slots.Remove(slotId);
			entry.Instance.Dispose();
			return true;
		}

		public void ForgetSlotReference(string slotId, DisplayCanvas canvas)
		{
			if (Slots.TryGetValue(slotId, out MountedEntry entry) && ReferenceEquals(entry.Instance.Canvas, canvas))
				Slots.Remove(slotId);
		}

		public void DisposeAll()
		{
			foreach (MountedEntry entry in new List<MountedEntry>(Slots.Values))
				entry.Instance.Dispose();

			Slots.Clear();
		}
	}
}
