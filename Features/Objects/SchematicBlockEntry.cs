using ProjectMER.Features.Enums;
using ProjectMER.Features.Extensions;
using ProjectMER.Features.Serializable.Schematics;
using UnityEngine;

namespace ProjectMER.Features.Objects;

/// <summary>
/// ブロック 1 個分の軽量レコード。<see cref="SchematicBlock"/> コンポーネントは要求されたときだけ付ける。
/// </summary>
/// <remarks>
/// Unity はビルドに含まれない（プラグイン製の）MonoBehaviour を AddComponent するたびに内部の
/// MonoScript を 1 件残し、次の AddComponent でその全件を走査する。全ブロックへ付けると
/// 1 個あたりの生成時間がラウンドを重ねるほど伸び（実測 0.15ms → 2.5ms）、他プラグインの
/// AddComponent まで巻き込んでサーバー再起動まで戻らない。
/// </remarks>
internal sealed class SchematicBlockEntry(SchematicObject schematic, SchematicBlockData data, GameObject gameObject)
{
    private SchematicBlock? _component;

    public SchematicBlockData Data { get; } = data;

    public GameObject GameObject { get; } = gameObject;

    public bool IsAlive => GameObject != null;

    public BlockType BlockType => Data.BlockType;

    public bool HasObjectPrefabKey => Data.Properties.GetString(SchematicBlock.ObjectPrefabKeyProperty).Length > 0;

    public bool HasObjectPrefabTag => Data.Properties.GetString(SchematicBlock.ObjectPrefabTagProperty).Length > 0;

    /// <summary>公開 API 用のコンポーネント。初回アクセス時に GameObject へ付与する。</summary>
    public SchematicBlock Component
    {
        get
        {
            if (_component == null)
            {
                _component = GameObject.AddComponent<SchematicBlock>();
                _component.Init(schematic, Data);
            }

            return _component;
        }
    }
}
