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
