using HarmonyLib;
using Mirror;
using UnityEngine;

namespace ProjectMER.Patches;

/// <summary>
/// 状態同期の走査を「接続数 × 見えている全オブジェクト」から「変化のあったオブジェクトだけ」にする。
/// </summary>
/// <remarks>
/// 標準実装は接続ごとに observing 全件を毎フレーム走査する。マップが数千個のネイティブオブジェクトを
/// 持つと、何も変化していなくても人数に比例した負荷になる。ここではフレームごとに 1 回だけ dirty な
/// オブジェクトを集めて全接続で共有する。送信間隔の判定とシリアライズ（フレーム内キャッシュ込み）は
/// Mirror の SerializeForConnection をそのまま使うので、送られる内容は変わらない。
/// </remarks>
[HarmonyPatch(typeof(NetworkServer), nameof(NetworkServer.BroadcastToConnection))]
internal static class DirtyBroadcastPatch
{
    private static readonly List<NetworkIdentity> Dirty = [];
    private static int _collectedFrame = -1;

    [HarmonyPrefix]
    private static bool Prefix(NetworkConnectionToClient connection)
    {
        if (_collectedFrame != Time.frameCount)
        {
            _collectedFrame = Time.frameCount;
            CollectDirty();
        }

        foreach (NetworkIdentity identity in Dirty)
        {
            if (!connection.observing.Contains(identity))
                continue;

            NetworkWriter? writer = NetworkServer.SerializeForConnection(identity, connection);
            if (writer != null)
                connection.Send(new EntityStateMessage { netId = identity.netId, payload = writer.ToArraySegment() });
        }

        return false;
    }

    private static void CollectDirty()
    {
        Dirty.Clear();
        foreach (NetworkIdentity identity in NetworkServer.spawned.Values)
        {
            // ほぼ全件が「変化なし」で抜けるので、Unity の null 判定は変化があったものにだけ行う。
            NetworkBehaviour[]? behaviours = identity?.NetworkBehaviours;
            if (behaviours == null)
                continue;

            foreach (NetworkBehaviour behaviour in behaviours)
            {
                if ((behaviour.syncVarDirtyBits | behaviour.syncObjectDirtyBits) == 0)
                    continue;

                if (identity != null && identity.observers.Count > 0)
                    Dirty.Add(identity);
                break;
            }
        }
    }
}
