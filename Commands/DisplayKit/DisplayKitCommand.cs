using System;
using System.Collections.Generic;
using System.Text;
using CommandSystem;
using LabApi.Features.Permissions;
using LabApi.Features.Wrappers;
using ProjectMER.Features.DisplayKit;
using ProjectMER.Features.Extensions;

namespace ProjectMER.Commands.DisplayKit;

/// <summary>
/// ProjectMER の DisplayKit レイアウト（<c>.dkui.json</c>）を一覧表示・読込・ホットリロード・解除するコマンドです。
/// </summary>
public sealed class DisplayKitCommand : ICommand
{
	public string Command => "displaykit";

	public string[] Aliases => ["dk", "ui"];

	public string Description => "Loads, reloads, or unloads ProjectMER DisplayKit UI layouts (.dkui.json).";

	private const string Usage =
		"Usage:\n" +
		"  mer dk list                  - DisplayKits フォルダ内の .dkui.json 一覧\n" +
		"  mer dk load <name> [slot]    - 指定レイアウトを自分にマウント\n" +
		"  mer dk reload [name]         - マウント中のレイアウトをディスクから再読込\n" +
		"  mer dk unload [slot|all]     - マウント解除\n" +
		"  mer dk status                - 現在マウント中のスロット一覧";

	public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
	{
		if (!sender.HasAnyPermission($"mpr.{Command}", "mpr.load"))
		{
			response = "You don't have permission to execute this command.";
			return false;
		}

		if (arguments.Count == 0)
		{
			response = Usage;
			return true;
		}

		string sub = arguments.At(0).ToLowerInvariant();
		if (sub == "list")
		{
			IReadOnlyList<string> names = DisplayKitLayoutManager.ListLayoutNames();
			if (names.Count == 0)
			{
				response = $"DisplayKit レイアウトが見つかりません ({DisplayKitLayoutManager.DisplayKitsDir})";
				return true;
			}

			var sb = new StringBuilder();
			sb.AppendLine($"DisplayKit レイアウト ({names.Count}) [{DisplayKitLayoutManager.DisplayKitsDir}]:");
			foreach (string name in names)
				sb.AppendLine("  - " + name);
			response = sb.ToString().TrimEnd();
			return true;
		}

		if (!sender.TryResolvePlayer(out Player? player) || player?.ReferenceHub == null)
		{
			response = "This subcommand must be executed by an in-game player.";
			return false;
		}

		switch (sub)
		{
			case "load":
			{
				if (arguments.Count < 2)
				{
					response = "Usage: mer dk load <name> [slot]";
					return false;
				}

				string name = arguments.At(1);
				string? slot = arguments.Count >= 3 ? arguments.At(2) : null;
				DisplayKitLayoutInstance? inst = DisplayKitLayoutManager.MountFileForPlayer(
					player.ReferenceHub,
					name,
					out string? error,
					slot);
				if (inst == null)
				{
					response = error ?? "レイアウトのマウントに失敗しました。";
					return false;
				}

				response = $"DisplayKit レイアウト '{name}' をスロット '{inst.SlotId}' に表示しました。";
				return true;
			}

			case "reload":
			{
				string? filter = arguments.Count >= 2 ? arguments.At(1) : null;
				int count = DisplayKitLayoutManager.ReloadForPlayer(player.ReferenceHub, filter, out List<string> errors);
				var sb = new StringBuilder();
				sb.Append($"DisplayKit レイアウトを {count} 件リロードしました。");
				foreach (string err in errors)
					sb.AppendLine().Append("  [ERR] ").Append(err);
				response = sb.ToString();
				return errors.Count == 0;
			}

			case "unload":
			case "clear":
			{
				string target = arguments.Count >= 2 ? arguments.At(1) : "all";
				if (string.Equals(target, "all", StringComparison.OrdinalIgnoreCase))
				{
					int removed = DisplayKitLayoutManager.ClearPlayer(player.ReferenceHub);
					response = $"DisplayKit レイアウトを {removed} 件解除しました。";
					return true;
				}

				bool ok = DisplayKitLayoutManager.UnmountForPlayer(player.ReferenceHub, target) ||
				          DisplayKitLayoutManager.UnmountForPlayer(player.ReferenceHub, "dkui:" + target);
				response = ok
					? $"DisplayKit スロット '{target}' を解除しました。"
					: $"スロット '{target}' は表示されていません。";
				return ok;
			}

			case "status":
			{
				IReadOnlyList<string> slots = DisplayKitLayoutManager.GetPlayerSlotIds(player.ReferenceHub);
				if (slots.Count == 0)
				{
					response = "現在表示中の ProjectMER DisplayKit スロットはありません。";
					return true;
				}

				var sb = new StringBuilder();
				sb.AppendLine($"表示中の ProjectMER DisplayKit スロット ({slots.Count}):");
				foreach (string s in slots)
					sb.AppendLine("  - " + s);
				response = sb.ToString().TrimEnd();
				return true;
			}

			default:
				response = Usage;
				return false;
		}
	}
}
