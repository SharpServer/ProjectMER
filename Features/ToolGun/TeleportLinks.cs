using LabApi.Features.Permissions;
using LabApi.Features.Wrappers;
using ProjectMER.Commands.Modifying.Position.SubCommands;
using ProjectMER.Features.Objects;
using ProjectMER.Features.Serializable;

namespace ProjectMER.Features.ToolGun;

internal static class TeleportLinks
{
	internal static MapEditorObject? Source(IReadOnlyList<MapEditorObject> selection) =>
		selection.Count == 1 && selection[0].Base is SerializableTeleport ? selection[0] : null;

	// Runtime lookup uses a bare ID across all loaded maps, including repeated room instances.
	private static bool IsUnique(MapEditorObject obj) =>
		SelectionPosition.IsLive(obj) && ReferenceEquals(obj.Map.FindElement(obj.Id), obj.Base) &&
		MapUtils.LoadedMaps.Values.Count(map => map.Teleports.ContainsKey(obj.Id)) == 1 &&
		obj.Map.SpawnedObjects.Count(copy => copy != null && copy.Id == obj.Id) == 1;

	internal static string Edit(Player player, MapEditorObject? target, bool both)
	{
		if (target == null || target.Base is not SerializableTeleport to)
			return "Aim at a map teleport";
		if (!player.HasAnyPermission("mpr.toolgun"))
			return "Requires mpr.toolgun";
		if (MapUtils.IsAnyStaggeredLoadInProgress)
			return "Wait for maps to finish loading";

		MapEditorObject? source = Source(ToolGunHandler.GetSelection(player));
		if (!IsUnique(target) || (source != null && !IsUnique(source)))
			return "Missing or ambiguous teleport ID";
		if (source == null || source == target)
		{
			ToolGunHandler.SelectObject(player, source == null ? target : null);
			return source == null ? "Source selected" : "Source cleared";
		}

		SerializableTeleport from = (SerializableTeleport)source.Base;
		if (Grab.IsGrabbing(from) || Grab.IsGrabbing(to))
			return "Release grabbed teleports first";

		bool remove = ShouldRemove(from.Targets, target.Id, to.Targets, source.Id, both);
		List<EditorHistory.State> before = [];
		void Set(MapEditorObject obj, SerializableTeleport data, string id)
		{
			if (data.Targets.Contains(id) == !remove) return;
			before.Add(EditorHistory.Capture(obj));
			if (remove) data.Targets.RemoveAll(value => value == id);
			else data.Targets.Add(id);
		}

		try
		{
			Set(source, from, target.Id);
			if (both) Set(target, to, source.Id);
			EditorHistory.RecordEdit(player, remove ? "unlink" : "link", "mpr.toolgun", before);
		}
		catch (Exception ex)
		{
			foreach (var state in before) EditorHistory.Restore(state);
			Logger.Error(ex);
			return "Link edit failed";
		}

		foreach (var state in before) state.Map.IsDirty = true;
		foreach (var state in before)
		{
			var obj = ReferenceEquals(state.Data, from) ? source : target;
			if (IndicatorObject.TryGetIndicator(obj, out var indicator) && indicator != null)
				IndicatorObject.TrySpawnOrUpdateIndicator(obj);
		}
		return remove ? "Unlinked · mp undo" : "Linked · mp undo";
	}

	internal static bool ShouldRemove(List<string> from, string targetId, List<string> to, string sourceId, bool both) =>
		from.Contains(targetId) && (!both || to.Contains(sourceId));
}
