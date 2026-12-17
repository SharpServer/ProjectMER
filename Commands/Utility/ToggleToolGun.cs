using System;
using CommandSystem;
using LabApi.Features.Permissions;
using LabApi.Features.Wrappers;
using ProjectMER.Features.Extensions;
using ProjectMER.Features.ToolGun;

namespace ProjectMER.Commands;

public class ToggleToolGun : ICommand
{
	public string Command => "toolgun";

	public string[] Aliases => ["tg"];

	public string Description => "Tool gun for spawning and editing objects.";

	public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
	{
		if (!sender.HasAnyPermission($"mpr.{Command}"))
		{
			response = $"You don't have permission to execute this command. Required permission: mpr.{Command}";
			return false;
		}

		sender.TryResolvePlayer(out Player? player);
		if (player is null)
		{
			response = "This command can't be run from the server console.";
			return false;
		}

		if (arguments.Count > 0)
		{
			if (player.CurrentItem.IsToolGun(out ToolGunItem tool))
				return tool.ChooseType(string.Join(" ", arguments), out response);
			response = "Equip the Tool Gun first. Use mp tg to toggle it.";
			return false;
		}

		if (ToolGunItem.Remove(player))
		{
			response = "You no longer have a Tool Gun!";
			return true;
		}

		if (ToolGunItem.TryAdd(player))
		{
			response = "Light on: create / aim to select. Light off: delete / aim to link teleports. Quick pick: mp tg Teleport or mp tg [schematic name].";
			return true;
		}

		response = "You have a full inventory!";
		return false;
	}
}
