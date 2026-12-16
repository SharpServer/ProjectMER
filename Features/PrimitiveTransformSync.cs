using AdminToys;
using UnityEngine;

namespace ProjectMER.Features;

/// <summary>
/// スキマティックのネイティブプリミティブについて、Transform → SyncVar の反映を 1 つのループで肩代わりする。
/// </summary>
/// <remarks>
/// 標準の AdminToyBase.LateUpdate は、一度も動かないトイでも毎フレーム全座標を読んで SyncVar と比較する。
/// 数千個の静的な床・壁・空ノードではこれが待機中の主な負荷になるため、コンポーネントを止めて
/// <see cref="Transform.hasChanged"/> が立ったものだけ同じ処理（UpdatePositionServer）を呼ぶ。
/// 親やアニメーターによる移動でも hasChanged は立つので、動くブロックの同期はそのまま維持される。
/// </remarks>
internal sealed class PrimitiveTransformSync : MonoBehaviour
{
    private readonly struct Entry(PrimitiveObjectToy toy)
    {
        public readonly PrimitiveObjectToy Toy = toy;
        public readonly Transform Transform = toy.transform;
    }

    private static readonly List<PrimitiveObjectToy> Joining = [];
    private static readonly List<Entry> Tracked = [];
    private static PrimitiveTransformSync? _instance;

    public static void StartSync()
    {
        if (_instance != null)
            return;

        GameObject host = new("ProjectMER Primitive Transform Sync");
        DontDestroyOnLoad(host);
        _instance = host.AddComponent<PrimitiveTransformSync>();
    }

    /// <summary>プラグイン停止用。生き残っているトイを標準の LateUpdate 同期へ戻す。</summary>
    public static void StopSync()
    {
        foreach (Entry entry in Tracked)
        {
            if (entry.Toy != null)
                entry.Toy.enabled = true;
        }

        Clear();
        if (_instance != null)
            Destroy(_instance.gameObject);
        _instance = null;
    }

    /// <summary>ラウンド境界用。実体の破棄はサーバーのシーン teardown に任せ、参照だけ手放す。</summary>
    public static void Clear()
    {
        Joining.Clear();
        Tracked.Clear();
    }

    public static void Track(PrimitiveObjectToy toy)
    {
        if (_instance != null && toy != null)
            Joining.Add(toy);
    }

    private void LateUpdate()
    {
        AdoptStarted();

        try
        {
            SyncChanged();
        }
        catch (Exception exception) when (exception is NullReferenceException or MissingReferenceException)
        {
            // 毎フレーム全件の生存確認をする代わりに、破棄済みへ触れたときだけまとめて掃除する。
            Tracked.RemoveAll(entry => entry.Toy == null);
            SyncChanged();
        }
    }

    private static void SyncChanged()
    {
        foreach (Entry entry in Tracked)
        {
            // IsStatic の間は標準実装も同期しない。解除されたときに拾えるよう hasChanged は残しておく。
            if (!entry.Transform.hasChanged || entry.Toy.IsStatic)
                continue;

            entry.Transform.hasChanged = false;
            entry.Toy.UpdatePositionServer();
        }
    }

    // Start（メッシュとコライダーの構築）は有効なコンポーネントでしか走らないので、完了を待って引き取る。
    private static void AdoptStarted()
    {
        int kept = 0;
        for (int i = 0; i < Joining.Count; i++)
        {
            PrimitiveObjectToy toy = Joining[i];
            if (toy == null)
                continue;

            if (!toy.didStart)
            {
                Joining[kept++] = toy;
                continue;
            }

            // 最適化側が休眠させた個体（netId なし）は対象外。
            if (!toy.enabled || toy.netId == 0)
                continue;

            toy.enabled = false;
            toy.transform.hasChanged = true;
            Tracked.Add(new Entry(toy));
        }

        Joining.RemoveRange(kept, Joining.Count - kept);
    }
}
