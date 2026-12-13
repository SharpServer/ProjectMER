using CommandSystem;
using LabApi.Features.Permissions;

namespace ProjectMER.Commands.Map;

public class Watch : ICommand
{
	public string Command => "watch";
	public string[] Aliases => [];
	public string Description => "mer watch [status|on [minutes]|off] - watch loaded maps and direct schematics for 1-120 minutes (default 10).";

	public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
	{
		if (!sender.HasAnyPermission("mpr.watch"))
		{
			response = "Required permission: mpr.watch";
			return false;
		}

		var service = ProjectMER.Singleton.Reloads;
		switch (arguments.Count == 0 ? "status" : arguments.At(0).ToLowerInvariant())
		{
			case "status" when arguments.Count <= 1:
				break;
			case "off" when arguments.Count == 1:
				service.StopWatching();
				break;
			case "on" when arguments.Count <= 2:
				int minutes = 10;
				if (arguments.Count == 2 && (!int.TryParse(arguments.At(1), out minutes) || minutes is < 1 or > 120))
				{
					response = Description;
					return false;
				}

				if (!service.StartWatching(minutes))
				{
					response = "Could not start file watching. Check the server log.";
					return false;
				}
				break;
			default:
				response = Description;
				return false;
		}

		response = service.Status;
		return true;
	}
}
