using CommandSystem;
using LabApi.Features.Permissions;

namespace ProjectMER.Commands.Map;

public class Reload : ICommand
{
	public string Command => "reload";
	public string[] Aliases => [];
	public string Description => "mer reload all - queue all loaded maps except Untitled and unsaved edits.";

	public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
	{
		if (!sender.HasAnyPermission("mpr.reload"))
		{
			response = "Required permission: mpr.reload";
			return false;
		}

		if (arguments.Count != 1 || !arguments.At(0).Equals("all", StringComparison.OrdinalIgnoreCase))
		{
			response = Description;
			return false;
		}

		return ProjectMER.Singleton.Reloads.QueueAll(out response);
	}
}
