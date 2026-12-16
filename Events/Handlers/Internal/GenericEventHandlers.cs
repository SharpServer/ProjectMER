using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Events.CustomHandlers;
using MEC;
using ProjectMER.Commands.Modifying.Position.SubCommands;
using ProjectMER.Features;
using ProjectMER.Features.DisplayKit;
using ProjectMER.Features.Objects;
using ProjectMER.Features.Serializable;
using ProjectMER.Features.ToolGun;

namespace ProjectMER.Events.Handlers.Internal;

public class GenericEventsHandler : CustomEventsHandler
{
	public override void OnServerWaitingForPlayers()
	{
		// 前ラウンドの内部状態を破棄してから、新しい世代を開始する。
		// WaitingForPlayers is also reached after forced/admin restarts where RoundRestarted
		// may not have run cleanly. The server tears down scene objects; only stop pending work
		// and forget references here so already-destroyed Unity objects are never destroyed twice.
		ResetRoundState();

		PrefabManager.RegisterPrefabs();

		ToolGunItem.ItemDictionary.Clear();
		PickupEventsHandler.ButtonPickups.Clear();
		PickupEventsHandler.PickupUsesLeft.Clear();
		PickupEventsHandler.CustomItemPickupUses.Clear();

		PrimitiveOptimizationManager.Start();
		CullingManager.Start();
	}

	public override void OnServerRoundEnded(RoundEndedEventArgs ev)
	{
		// RoundEnded はリスタート前の終了画面期間に発火し、この間もシーン実体・プレイヤー・
		// テレポーターは稼働し続ける。ここで MapUtils / CullingManager / PrimitiveOptimizationManager
		// を止めるとテレポート先カスタム部屋の描画やマップ参照が途切れるため、
		// 破棄は実際のシーン teardown 直前である OnServerRoundRestarted（およびフォールバックの
		// OnServerWaitingForPlayers）で行う。
	}

	public override void OnServerRoundRestarted()
	{
		// RoundRestart.ServerRestartRound() の先頭（シーン teardown および Mirror の netId
		// カウンタリセット前）で呼ばれる。シーン実体はサーバーのラウンド teardown が破棄する
		// ため、ProjectMER はバックグラウンド処理・参照・キャッシュだけを解放する。
		ResetRoundState();
	}

	public override void OnServerShutdown()
	{
		ProjectMER.Singleton.Reloads.Stop();
		ClearEditorState();
		CullingManager.Stop();
		PrimitiveOptimizationManager.Stop();
		TeleportHelper.ResetRoundState();
		TeleportObject.PruneDestroyedInstances();
		SchematicTeleportObject.PruneDestroyedInstances();
		TeleporterVoice.PruneDestroyedEndpoints();
		DisplayKitLayoutManager.Stop();
	}

	public override void OnPlayerLeft(PlayerLeftEventArgs ev)
	{
		Grab.Stop(ev.Player);
		ToolGunHandler.ClearSelection(ev.Player);
		EditorHistory.Forget(ev.Player);
		TeleportHelper.ForgetPlayer(ev.Player?.ReferenceHub);
		DisplayKitLayoutManager.ForgetPlayer(ev.Player?.ReferenceHub);
	}

	private static void ResetRoundState()
	{
		DisplayKitLayoutManager.ResetRoundState();
		CullingManager.ResetRoundState();
		ClearEditorState();
		ProjectMER.Singleton.Reloads.ResetRound();
		MapUtils.ResetRoundState();
		PrimitiveTransformSync.Clear();
		PrimitiveOptimizationManager.Stop();
		TeleportHelper.ResetRoundState();
		TeleportObject.PruneDestroyedInstances();
		SchematicTeleportObject.PruneDestroyedInstances();
		TeleporterVoice.PruneDestroyedEndpoints();
	}

	internal static void ClearEditorState()
	{
		Grab.StopAll();
		ToolGunHandler.ClearSelections();
		EditorHistory.Clear();
	}

	public override void OnPlayerSpawning(PlayerSpawningEventArgs ev)
	{
		if (!ev.UseSpawnPoint)
			return;

		List<MapEditorObject> list = [];
		foreach (MapSchematic map in MapUtils.LoadedMaps.Values)
		{
			foreach (KeyValuePair<string, SerializablePlayerSpawnpoint> spawnpoint in map.PlayerSpawnpoints)
			{
				if (!spawnpoint.Value.Roles.Contains(ev.Role.RoleTypeId))
					continue;

				list.AddRange(map.SpawnedObjects.Where(x => x.Id == spawnpoint.Key));
			}
		}

		if (list.Count == 0)
			return;

		MapEditorObject randomElement = list[UnityEngine.Random.Range(0, list.Count)];

		ev.SpawnLocation = randomElement.transform.position;
		Timing.CallDelayed(0.05f, () =>
		{
			try
			{
				ev.Player.LookRotation = randomElement.transform.eulerAngles;
			}
			catch (Exception e)
			{
				Logger.Error(e);
			}
		});
	}

	public override void OnPlayerChangedSpectator(PlayerChangedSpectatorEventArgs ev)
	{
		CullingManager.RequestPlayerRescan(ev.Player);
	}

	public override void OnPlayerInteractingShootingTarget(PlayerInteractingShootingTargetEventArgs ev)
	{
		if (ev.ShootingTarget.GameObject.TryGetComponent(out MapEditorObject _))
			ev.IsAllowed = false;
	}
}
