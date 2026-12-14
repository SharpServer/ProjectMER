using System;
using CentralAuth;
using DisplayKit.Elements;
using DisplayKit.Enums;
using HarmonyLib;
using Mirror;

namespace ProjectMER.Patches;

/// <summary>
/// バニラ <see cref="DisplayCanvas"/> のネットワーク送信経路へ <see cref="ClientInstanceMode.ReadyClient"/>・
/// Host・Dummy NPC ガードを差し込み、グローバル <c>Spawn()</c> や非認証ハブ参加時の例外・誤送信を防ぎます。
/// </summary>
[HarmonyPatch(typeof(DisplayCanvas))]
public static class DisplayKitSafetyPatch
{
	/// <summary>この Hub が DisplayKit メッセージを安全に受信できる実クライアントか判定します。</summary>
	public static bool IsDisplayKitReadyHub(ReferenceHub? hub)
	{
		if (hub == null || hub.isLocalPlayer || hub.IsDummy)
			return false;

		if (hub.Mode != ClientInstanceMode.ReadyClient)
			return false;

		return hub.connectionToClient is { isReady: true };
	}

	/// <summary>この Mirror 接続が DisplayKit メッセージを受信可能な実クライアントか判定します。</summary>
	public static bool IsDisplayKitReadyConnection(NetworkConnectionToClient? connection)
	{
		if (connection == null || !connection.isReady || connection.identity == null)
			return false;

		return ReferenceHub.TryGetHub(connection.identity.gameObject, out ReferenceHub hub) &&
		       IsDisplayKitReadyHub(hub);
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(DisplayCanvas.OnPlayerAdded), typeof(ReferenceHub))]
	private static bool OnPlayerAddedPrefix(ReferenceHub hub)
	{
		// バニラは Host / Dummy / 未認証 Hub にも hub.connectionToClient.connectionId を無条件参照するため遮断する。
		// 認証完了（ReadyClient）後の同期は DisplayKitLayoutManager.OnInstanceModeChanged が安全に引き継ぐ。
		return IsDisplayKitReadyHub(hub);
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(DisplayCanvas.Spawn), typeof(ReferenceHub))]
	private static bool SpawnHubPrefix(ReferenceHub hub)
	{
		return IsDisplayKitReadyHub(hub);
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(DisplayCanvas.Show), typeof(ReferenceHub))]
	private static bool ShowHubPrefix(ReferenceHub hub, ref bool __result)
	{
		if (IsDisplayKitReadyHub(hub))
			return true;

		__result = false;
		return false;
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(DisplayCanvas.Hide), typeof(ReferenceHub))]
	private static bool HideHubPrefix(ReferenceHub hub, ref bool __result)
	{
		if (IsDisplayKitReadyHub(hub))
			return true;

		__result = false;
		return false;
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(DisplayCanvas.SpawnToObservers))]
	private static void SpawnToObserversPrefix(
		ref Func<NetworkConnectionToClient, bool>? validate,
		ref bool toAll)
	{
		if (validate == null)
		{
			if (toAll)
			{
				validate = IsDisplayKitReadyConnection;
				toAll = false;
			}

			return;
		}

		Func<NetworkConnectionToClient, bool> original = validate;
		validate = conn => IsDisplayKitReadyConnection(conn) && original(conn);
	}

	[HarmonyPrefix]
	[HarmonyPatch(nameof(DisplayCanvas.SendToObservers))]
	private static void SendToObserversPrefix(
		ref Func<(NetworkConnectionToClient, ObserverStatus), bool>? validate,
		ref bool toAll)
	{
		if (validate == null)
		{
			if (toAll)
			{
				validate = state => IsDisplayKitReadyConnection(state.Item1);
				toAll = false;
			}

			return;
		}

		Func<(NetworkConnectionToClient, ObserverStatus), bool> original = validate;
		validate = state => IsDisplayKitReadyConnection(state.Item1) && original(state);
	}
}
