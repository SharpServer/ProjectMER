using InventorySystem.Items;
using InventorySystem.Items.Firearms;
using InventorySystem.Items.Firearms.Attachments;
using InventorySystem.Items.Firearms.Modules;
using LabApi.Features.Wrappers;
using ProjectMER.Features.Enums;
using ProjectMER.Features.Objects;
using ProjectMER.Features.Serializable;
using ProjectMER.Features.Serializable.Lockers;
using ProjectMER.Features.Serializable.Schematics;

namespace ProjectMER.Features.ToolGun;

public class ToolGunItem
{
	public static Dictionary<ushort, ToolGunItem> ItemDictionary { get; private set; } = [];

	public static Dictionary<ToolGunObjectType, Type> TypesDictionary { get; private set; } = new()
	{
		{ ToolGunObjectType.Primitive, typeof(SerializablePrimitive) },
		{ ToolGunObjectType.Light, typeof(SerializableLight) },
		{ ToolGunObjectType.Door, typeof(SerializableDoor) },
		{ ToolGunObjectType.Workstation, typeof(SerializableWorkstation) },
		{ ToolGunObjectType.ItemSpawnpoint, typeof(SerializableItemSpawnpoint)},
		{ ToolGunObjectType.PlayerSpawnpoint, typeof(SerializablePlayerSpawnpoint) },
		{ ToolGunObjectType.Capybara, typeof(SerializableCapybara) },
		{ ToolGunObjectType.Text, typeof(SerializableText)},
		{ ToolGunObjectType.Schematic, typeof(SerializableSchematic) },
		{ ToolGunObjectType.Scp079Camera, typeof(SerializableScp079Camera) },
		{ ToolGunObjectType.ShootingTarget, typeof(SerializableShootingTarget) },
		{ ToolGunObjectType.Locker, typeof(SerializableLocker) },
		{ ToolGunObjectType.Teleport, typeof(SerializableTeleport) },
		{ ToolGunObjectType.Interactable, typeof(SerializableInteractable) },
		{ ToolGunObjectType.Waypoint, typeof(SerializableWaypoint) },
		{ ToolGunObjectType.CustomTriggerPoint, typeof(SerializableCustomTriggerPoint) },
		{ ToolGunObjectType.ObjectPrefabMarker, typeof(SerializableObjectPrefabMarker) },
		{ ToolGunObjectType.PrefabMarker, typeof(SerializablePrefabMarker) },
		{ ToolGunObjectType.EventInvokeMarker, typeof(SerializableEventInvokeMarker) },
	};

	private ToolGunObjectType _selectedObjectToSpawn;
	public ToolGunObjectType SelectedObjectToSpawn
	{
		get => _selectedObjectToSpawn;
		set
		{
			_selectedObjectToSpawn = value;
			if (TypesDictionary.Count <= (int)_selectedObjectToSpawn)
			{
				_selectedObjectToSpawn = 0;
				return;
			}

			if (_selectedObjectToSpawn < 0)
			{
				_selectedObjectToSpawn = (ToolGunObjectType)(TypesDictionary.Count - 1);
				return;
			}
		}
	}

	public static bool TryAdd(Player player)
	{
		Item? item = player.AddItem(ItemType.GunCOM18);
		if (item == null)
			return false;

		Firearm toolgun = (Firearm)item.Base;
		toolgun.ApplyAttachmentsCode(454, false);
		if (!toolgun.TryGetModules(out MagazineModule magazineModule, out AutomaticActionModule automaticActionModule))
		{
			Logger.Error("Modules not found. This error should never occur.");
			return false;
		}

		magazineModule.AmmoStored = 0;
		magazineModule.ServerResyncData();

		automaticActionModule.Cocked = true;
		automaticActionModule.ServerResync();

		player.AddAmmo(ItemType.Ammo9x19, 1);

		ItemDictionary.Add(toolgun.ItemSerial, new ToolGunItem(toolgun));

		return true;
	}

	public static bool Remove(Player player)
	{
		foreach (ItemBase itemBase in player.Inventory.UserInventory.Items.Values)
		{
			if (ItemDictionary.ContainsKey(itemBase.ItemSerial))
			{
				ItemDictionary.Remove(itemBase.ItemSerial);
				player.RemoveItem(itemBase);
				return true;
			}
		}

		return false;
	}

	public bool CreateMode => Firearm.IsEmittingLight && !AdsModule.AdsTarget;
	public bool DeleteMode => !Firearm.IsEmittingLight && !AdsModule.AdsTarget;
	public bool SelectMode => Firearm.IsEmittingLight && AdsModule.AdsTarget;

	internal bool LinkMode => !Firearm.IsEmittingLight && AdsModule.AdsTarget;
	internal bool BothWays { get; private set; } = true;

	private string _feedback = "";
	private float _feedbackUntil;
	internal string Feedback => UnityEngine.Time.unscaledTime < _feedbackUntil ? _feedback : "";

	private void Notify(string message)
	{
		_feedback = message;
		_feedbackUntil = UnityEngine.Time.unscaledTime + 1.6f;
	}

	internal void Cycle(Player player, int step)
	{
		if (LinkMode)
		{
			if (step < 0)
				BothWays = !BothWays;
			else
				ToolGunHandler.ClearSelection(player);
			Notify(step < 0 ? (BothWays ? "Two-way" : "One-way") : "Selection cleared");
			return;
		}

		if (DeleteMode)
		{
			if (_schematics.Length == 0)
			{
				Notify("No schematics found");
				return;
			}
			int index = Array.IndexOf(_schematics, SchematicName);
			if (index < 0 && step < 0) index = 0;
			SchematicName = _schematics[(index + step + _schematics.Length) % _schematics.Length];
			SelectedObjectToSpawn = ToolGunObjectType.Schematic;
			return;
		}

		if (CreateMode)
		{
			SelectedObjectToSpawn += step;
			return;
		}

		if (!ToolGunHandler.TryGetMapObject(player, out var obj))
		{
			Notify("Aim at an object");
			return;
		}

		if (step < 0)
		{
			foreach (var pair in TypesDictionary)
			{
				if (pair.Value != obj.Base.GetType()) continue;
				SelectedObjectToSpawn = pair.Key;
				if (obj.Base is SerializableSchematic schematic)
					SchematicName = schematic.SchematicName;
				Notify($"Create type: {pair.Key}");
				return;
			}
			Notify("Unsupported type");
			return;
		}

		if (ToolGunHandler.GetSelection(player).Any(item => ReferenceEquals(item.Base, obj.Base)))
			ToolGunHandler.RemoveSelection(player, [obj]);
		else
			ToolGunHandler.SetSelection(player, [obj], append: true);
	}

	// Keep editor choices local. Slafight owns the shared server settings and its join filter.
	private readonly string[] _schematics = MapUtils.GetAvailableSchematicNames()
		.Distinct().OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
	internal string SchematicName { get; private set; } = "";

	internal bool ChooseType(string input, out string response)
	{
		if (Enum.TryParse(input, true, out ToolGunObjectType type) && TypesDictionary.ContainsKey(type))
		{
			SelectedObjectToSpawn = type;
			response = $"Create type: {type}";
			return true;
		}

		string? name = _schematics.FirstOrDefault(value => value.Equals(input, StringComparison.OrdinalIgnoreCase));
		if (name == null)
		{
			response = "Unknown type or schematic. Use mp tg Teleport or mp tg <schematic name>.";
			return false;
		}
		SelectedObjectToSpawn = ToolGunObjectType.Schematic;
		SchematicName = name;
		response = $"Create schematic: {name}";
		return true;
	}

	public void Shot(Player player)
	{
		if (CreateMode)
		{
			if (SelectedObjectToSpawn == ToolGunObjectType.Schematic && string.IsNullOrWhiteSpace(SchematicName))
			{
				Notify("Use mp tg [schematic name]");
				return;
			}
			ToolGunHandler.CreateObject(player, SelectedObjectToSpawn, SchematicName);
			return;
		}

		bool hit = ToolGunHandler.TryGetMapObject(player, out var obj, LinkMode);
		if (LinkMode)
			Notify(TeleportLinks.Edit(player, hit ? obj : null, BothWays));
		else if (SelectMode)
			ToolGunHandler.SelectObject(player, hit ? obj : null);
		else if (hit)
			Notify(ToolGunHandler.DeleteObjects([obj], player) ? "Deleted · mp undo" : "Cannot delete this object");
	}

	private ToolGunItem(Firearm firearm)
	{
		Firearm = firearm;
		SelectedObjectToSpawn = ToolGunObjectType.Primitive;
		if (!firearm.TryGetModule(out AdsModule))
		{
			throw new Exception("Module not found. This error should never occur.");
		}
	}

	private readonly Firearm Firearm;
	private readonly IAdsModule AdsModule;
}
