using System.Text;
using LabApi.Features.Wrappers;
using NorthwoodLib.Pools;
using ProjectMER.Commands.Modifying.Position.SubCommands;
using ProjectMER.Features.Enums;
using ProjectMER.Features.Extensions;
using ProjectMER.Features.Objects;
using ProjectMER.Features.Serializable;
using ProjectMER.Features.Serializable.Schematics;

namespace ProjectMER.Features.ToolGun;

public static class ToolGunUI
{
	public static string GetHintHUD(Player player) => GetHintHUD(player, ToolGunHandler.GetSelection(player));

	internal static string GetHintHUD(Player player, IReadOnlyList<MapEditorObject> selected)
	{
		StringBuilder sb = StringBuilderPool.Shared.Rent();

		sb.Append("<font=\"LiberationSans SDF\">");

		IReadOnlyList<MapEditorObject> grabbed = Grab.GetGrabbedObjects(player);
		bool equipped = player.CurrentItem.IsToolGun(out ToolGunItem toolGun);
		if (grabbed.Count > 1)
		{
			AppendGroup(sb, grabbed, grabbing: true);
		}
		else if (selected.Count > 1)
		{
			AppendGroup(sb, selected, grabbing: false);
		}
		else if (selected.Count == 1 && !(equipped && toolGun.LinkMode))
		{
			MapEditorObject mapEditorObject = selected[0];
			sb.Append($"<size=50%>MapName: {MapUtils.GetColoredMapName(mapEditorObject.MapName)}</size>");
			sb.AppendLine();
			sb.Append($"<size=50%>ID: {MapUtils.GetColoredString(mapEditorObject.Id)}</size>");
			sb.AppendLine();

			object instance = mapEditorObject.Base;
			foreach (string property in instance.GetType().GetProperties().ToList().GetColoredProperties(instance))
			{
				sb.Append($"<size=50%>");
				sb.Append(property);
				sb.Append("</size>");
				sb.AppendLine();
			}
		}

		if (!equipped)
		{
			sb.Append("</font>");
			return StringBuilderPool.Shared.ToStringReturn(sb);
		}

		sb.Append($"<size=50%>");
		sb.Append(GetToolGunModeString(player, toolGun, selected));
		if (toolGun.Feedback.Length > 0)
			sb.Append("\n<color=#66D9FF>").Append(toolGun.Feedback).Append("</color>");
		sb.Append("</size>");

		sb.AppendLine();


		sb.Append($"<size=50%>");
		sb.Append($"{player.Position:F3}");
		sb.Append("</size>");

		sb.AppendLine();

		sb.Append($"<size=50%>");
		sb.Append(GetRoomString(player));
		sb.Append("</size>");
		sb.Append("</font>");

		return StringBuilderPool.Shared.ToStringReturn(sb);
	}

	private static void AppendGroup(StringBuilder sb, IReadOnlyList<MapEditorObject> objects, bool grabbing)
	{
		const int previewCount = 3;
		sb.Append("<size=50%><color=#66D9FF><b>").Append(grabbing ? "GRABBING" : "SELECTED")
			.Append(" · ").Append(objects.Count).Append(" OBJECTS</b></color>\n");
		sb.Append(string.Join(", ", objects.Take(previewCount).Select(GetShortObjectName)));
		if (objects.Count > previewCount)
			sb.Append("  <color=#B3B3B3>+").Append(objects.Count - previewCount).Append(" more</color>");
		sb.Append("\n<color=#B3B3B3>").Append(grabbing ? "mer pos grab · release" : "mer select list · show all")
			.Append("</color></size>\n");
	}

	private static string GetShortObjectName(MapEditorObject obj)
	{
		if (obj == null) return "Removed";

		string name = obj.Base switch
		{
			SerializableSchematic schematic when !string.IsNullOrWhiteSpace(schematic.SchematicName) => schematic.SchematicName,
			SerializableItemSpawnpoint pickup when !string.IsNullOrWhiteSpace(pickup.Item) => pickup.Item,
			SerializableDoor door => $"{door.DoorType} Door",
			SerializableTeleport => "Teleport",
			_ => obj.Base.GetType().Name.Replace("Serializable", string.Empty),
		};
		name = Safe(name);
		const int nameLimit = 20;
		return name.Length > nameLimit ? name.Substring(0, nameLimit - 1) + "…" : name;
	}

	private static string GetToolGunModeString(Player player, ToolGunItem toolGun, IReadOnlyList<MapEditorObject> selected)
	{
		if (toolGun.CreateMode)
		{
			var type = toolGun.SelectedObjectToSpawn;
			string label = type == ToolGunObjectType.Schematic
				? toolGun.SchematicName.Length > 0 ? Safe(toolGun.SchematicName) : "mp tg [schematic name]"
				: type.ToString();
			return $"<color=#70E398>CREATE</color>  {label}  [{(int)type + 1}/{ToolGunItem.TypesDictionary.Count}]\nR / Drop · prev / next   |   Aim · select";
		}

		bool hit = ToolGunHandler.TryGetMapObject(player, out var obj, toolGun.LinkMode);
		if (toolGun.LinkMode)
			return LinkHint(TeleportLinks.Source(selected), hit ? obj : null, toolGun.BothWays);

		string target = hit ? $"{GetShortObjectName(obj)}  #{Safe(obj.Id)}" : "—";
		if (toolGun.DeleteMode)
			return $"<color=#FF7777>DELETE</color>  {target}\nAim · links   |   R / Drop · schematic {Safe(toolGun.SchematicName)}";

		return $"<color=#FFDA70>SELECT</color>  {target}\nDrop · add/remove   |   R · pick type   |   Light off · links";
	}

	private static string Safe(string text) =>
		text.Replace('<', '‹').Replace('>', '›').Replace('\n', ' ').Replace('\r', ' ');

	private static string LinkHint(MapEditorObject? source, MapEditorObject? target, bool both)
	{
		string mode = both ? "TWO-WAY" : "ONE-WAY";
		string header = $"<color=#66D9FF>TELEPORT · {mode}</color>   R · direction   |   Drop · clear";
		if (source == null)
			return header + "\nSelect source · " + (target != null && target.Base is SerializableTeleport ? Safe(target.Id) : "Aim at a teleport");

		var from = (SerializableTeleport)source.Base;
		string info = $"{Safe(source.Id)} · {from.Targets.Count} outgoing";
		if (target == null || target.Base is not SerializableTeleport to)
			return $"{header}\n{info} · Aim at destination";
		if (target == source)
			return $"{header}\n{info} · Clear source";

		bool remove = TeleportLinks.ShouldRemove(from.Targets, target.Id, to.Targets, source.Id, both);
		string action = remove ? "<color=#FF9977>UNLINK</color>" : "<color=#70E398>LINK</color>";
		string current = (from.Targets.Contains(target.Id), to.Targets.Contains(source.Id)) switch
		{
			(true, true) => "↔",
			(true, false) => "→",
			(false, true) => "←",
			_ => " / ",
		};
		return $"{header}\n{Safe(source.Id)}  {current}  {Safe(target.Id)}   |   {action}";
	}

	private static string GetRoomString(Player player)
	{
		UnityEngine.Vector3 pos = ToolGunHandler.TryGetCamera(player, out UnityEngine.Transform? cam) && cam != null
			? cam.position
			: player.Position;
		Room room = RoomExtensions.GetRoomAtPosition(pos);
		var roomType = room.FindRoomType();
		List<Room> list = ListPool<Room>.Shared.Rent(Room.List.Where(x => x.Base != null && x.FindRoomType() == roomType));

		string roomString;
		if (list.Count == 1)
		{
			roomString = room.GetRoomStringId();
		}
		else
		{
			roomString = $"{room.GetRoomStringId()} ({list.IndexOf(room)}) ({list.Count})";
		}

		ListPool<Room>.Shared.Return(list);
		return roomString;
	}
}
