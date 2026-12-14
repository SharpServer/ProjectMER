using CommandSystem;
using LabApi.Features.Wrappers;
using RemoteAdmin;

namespace ProjectMER.Features.Extensions;

/// <summary>
/// <see cref="ICommandSender"/> から実行者 <see cref="Player"/> を安全に解決する拡張メソッドです。
/// <see cref="PlayerCommandSender"/> は <c>ReferenceHub</c> を直接参照し、
/// <c>UserId</c> キャッシュや Dummy・Host の衝突を回避します。
/// </summary>
public static class CommandSenderExtensions
{
	public static bool TryResolvePlayer(this ICommandSender? sender, out Player? player)
	{
		if (sender is PlayerCommandSender pcs && pcs.ReferenceHub != null)
		{
			player = Player.Get(pcs.ReferenceHub);
			if (player != null && !player.IsDestroyed && player.ReferenceHub != null)
				return true;
		}

		if (Player.TryGet(sender, out player) && player != null && !player.IsDestroyed && player.ReferenceHub != null)
			return true;

		player = null;
		return false;
	}
}
