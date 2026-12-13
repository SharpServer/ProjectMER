# Note: This is WIP project of MapEditorReborn for LabAPI. Join discord for more info.

[![MapEditorReborn](https://i.imgur.com/CeemJnt.png)](https://discord.gg/JwAfeSd79u)

<h1 align="center">MapEditorReborn (LabAPI edition)</h1>
<h3 align="center"><a href="https://store.steampowered.com/app/700330/SCP_Secret_Laboratory/">SCP: Secret Laboratory</a> plugin allowing to spawn and modify various objects.</h3>
<div align="center">
    
<img src="https://img.shields.io/github/downloads/Michal78900/MapEditorReborn/total?style=for-the-badge&logo=github" alt="Downloads">
<a href="https://discord.gg/JwAfeSd79u">
    <img src="https://img.shields.io/discord/947849283514814486?style=for-the-badge&logo=discord" alt="Chat on Discord">
</a>    

</div>

# Installation
Put your [`MapEditorReborn.dll`](https://github.com/Michal78900/ProjectMER/releases/latest) file in `LabAPI/plugins/global/`.

Unzip [`Harmony-Fat.2.3.6.0.zip`](https://github.com/pardeike/Harmony/releases/download/v2.3.6.0/Harmony-Fat.2.3.6.0.zip).

Within the unzipped archive, move `net48/0Harmony.dll` to `LabAPI/dependencies/global/`.

Once your plugin loads, it will create a directory at `LabAPI/configs/ProjectMER/<port>` (where `<port>` is the server port, e.g. `7777`). This directory will contain two sub-directories: **Schematics** and **Maps**.

**[Wiki (WIP)](https://github.com/Michal78900/ProjectMER/wiki)**

**[Full MER tutorial](https://docs.google.com/document/d/10V2PnqobeBFb2xTFIHSGmM2KK9_h2wethiVQdcjyhGc/edit?usp=sharing)**

**More support can be found on a [Discord](https://discord.gg/JwAfeSd79u) server**

# Credits
- Plugin made by [Michal78900](https://github.com/Michal78900)
- Original plugin idea and code overhaul by [Killers0992](https://github.com/Killers0992)
- Another code overhaul and documentation by [Nao](https://github.com/NaoUnderscore)
- Testing the plugin by Cegła, The Jukers server staff and others
- RoomType enum and room identification logic derived from [EXILED](https://github.com/ExMod-Team/EXILED) (Licensed under CC BY-SA 3.0)

## Tool Gun (14.2.7)

RA で `mp tg` を実行して取得・返却します。装備中に `mp tg Teleport` で配置する種類を直接選択できます。
`mp tg 名前` でスキマティックも指定できます。一覧は取得時に読み込みます。サーバー設定のドロップダウンは使いません。

| ライト | 構え | クリック | リロード | ドロップ |
|---|---|---|---|---|
| ON | なし | 配置 | 前の種類 | 次の種類 |
| ON | あり | 単体選択、空振りで解除 | 対象から種類とスキマティック名を取得 | 複数選択に追加・除外 |
| OFF | なし | 削除 | 前のスキマティック | 次のスキマティック |
| OFF | あり | テレポーターの始点選択・接続切替 | 双方向／片方向 | 選択解除 |

通常マップのテレポーターを1つ選択済みなら、それが始点です（配置後の自動選択も含む）。
始点がなければAをクリックし、次にBを狙ってHUDの現在の向きと次の操作を確認します。
双方向では両向きが揃っている場合に解除し、それ以外では不足分を追加します。片方向ではA→Bだけを切り替えます。
別の行き先を続けて操作できます。Aを再クリックすると始点を解除します。
変更は1操作ずつ `mp undo` / `mp redo` できます。永続化には変更した各マップを保存してください。
スキマティック内部の転送先や、ロード中・ID重複・同一IDの複数部屋への展開は接続編集の対象外です。

## Remote Admin map updates

| Command | Permission | Effect |
| --- | --- | --- |
| `mer watch on [minutes]` | `mpr.watch` | Watch Maps/*.yml and Schematics JSON exports for 1–120 minutes. Defaults to 10 minutes. |
| `mer watch status` | `mpr.watch` | Show the current mode, remaining time and pending work. |
| `mer watch off` | `mpr.watch` | Stop watching and discard pending automatic updates. |
| `mer reload all` | `mpr.reload` | Queue a one-time refresh of currently loaded maps, even with watching off. |

Temporary watching ends at the round boundary. Commands leave the startup setting
`enable_file_system_watcher` unchanged. That setting still enables YML-only watching
at plugin startup. JSON changes select maps by directly referenced schematic name.
After the last write, allow one second for notifications to settle.

Reloads skip Untitled and maps with unsaved edits. Each map's YAML and direct
schematic JSON are checked before replacement. Check the server log for failures.
Maps rebuild one at a time over multiple frames. Objects can disappear briefly,
so use a test round. Stopping the watcher lets a rebuild already underway finish.
Plugin DLL changes still require a server restart.
