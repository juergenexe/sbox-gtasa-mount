# GTA San Andreas mount for s&box

An s&box game mount for **your own installed copy** of Grand Theft Auto: San Andreas. It gives you:

- every vehicle, ped, weapon and world object as a model, with the game's textures
- ped skeletons and **the game's animations**
- spawnable **NPCs** that walk, talk, get hurt and die like San Andreas peds
- every **sound and voice line** from the game's sound banks
- **the map** as playable scenes, with the game's own collision and water

This project contains no Rockstar content. It only contains readers for the game's file formats. Everything is
read from your install the moment it is used, the same way Facepunch's own mounts work for other games.

## Requirements

- s&box (editor) with game mounts enabled.
- **GTA: San Andreas on Steam (app 12120), installed.** That is the classic PC version. The *Definitive
  Edition* uses a different engine and file formats and is not supported.
- A disc or retail copy is not detected automatically, because the mount asks Steam where the game is.

## Install

### Play it in the editor (simplest)

1. Start the s&box editor (`sbox-dev` in your s&box install folder) and open `gtasa_mount/gtasa_mount.sbproj`.
2. In the Asset Browser, turn on the **Grand Theft Auto: San Andreas** mount.
3. Press **Play**. The project starts Sandbox with the mount loaded.

### Put it in the normal game (unofficial)

s&box ships its built-in mounts as compiled packages in `<s&box>/mounts/<Name>/`. This mount can go there too:

1. Open the project in the editor once, so it compiles the code and the shader.
2. Run `./install-to-game.sh`. It finds your s&box install and copies the compiled package into `mounts/GtaSa`.
3. Start s&box normally and turn on the mount in its mount settings.

This isn't an official way to install mounts. A Steam update or "verify files" removes it, and then you
need to run the script again.

## What you get

| Path | Contents |
| --- | --- |
| `mount://gtasa/maps/san_andreas.scene` | The whole state, ready to play on. Spawn point on Grove Street. |
| `mount://gtasa/maps/los_santos`, `san_fierro`, `las_venturas`, `countryside` | One region each. These load much faster. |
| `entities/npcs/gtasa_<ped>.prefab` | One NPC per pedestrian type, in the Sandbox spawn menu |
| `entities/vehicles/gtasa_<car>.prefab` | Every road car, drivable, in the spawn menu's Entities tab |
| `entities/weapons/gtasa_<weapon>.prefab` | GTA's guns and melee weapons, in the Weapons tab |
| `mount://gtasa/vehicles/<name>.vmdl` | Every car, bike, boat, plane and helicopter |
| `mount://gtasa/peds/<name>.vmdl` | Ped models, skinned to their skeleton |
| `mount://gtasa/weapons/...`, `objects/<ide file>/...` | Weapons and map objects |
| `mount://gtasa/anims/<ifp>/<anim>.anim` | **Every animation in the game** (`ped.ifp` and all of `anim.img`), for your own animation graphs |
| `mount://gtasa/peds/<ped>/skeleton.skel`, `npc.ag` | Each ped's skeleton and NPC animation graph |
| `mount://gtasa/sounds/<package>/bank_###/##.vsnd` | Every sound from `audio/SFX`: speech (`spc_*`), pain, footsteps, general effects |

### NPCs

- **Animations:** each ped uses its own walk style from the game (`animgrp.dat`). Idle, walk, run and sprint
  blend by speed, and getting killed plays the game's `KO_shot_front` death animation.
- **Movement speed** is measured from the animations, so their feet don't slide.
- **Behaviour:** they wander and talk now and then when a player is close. They run when they're hurt, hear
  gunfire or have a gun pointed at them (tools like the physgun don't count). Walk into one and it steps aside
  and says something. Stand near one and it may turn to look at you. They stay on the pavement instead of
  jumping gaps or dropping off ledges.
- **Hits and death:** each ped has flesh hitboxes and a ragdoll built on its skeleton, so shots bleed, headshots
  count, and the dead fall as ragdolls. Being thrown or slammed into something hurts them.
- **Voices** come from the game's pedestrian speech (`SPC_GA`) and pain (`PAIN_A`) banks. Every ped type always
  gets the same voice, and the voice matches the ped's gender. See *Limits* for how that's decided.

### Map

- Every object from the text `.ipl` files and the binary stream `.ipl` files in `gta3.img` is placed.
  Low-detail stand-ins are skipped, and objects that only show at certain hours are shown as at noon.
- Objects are merged into 500 m chunks, with one model and one static collider per chunk, so the scene stays
  light enough to run.
- **Collision is the game's own** (`.col` meshes, boxes and spheres), so you can walk through bushes and
  stand on roofs, like in the game.
- Includes water from `water.dat`, a sun, sky and ambient light, and a spawn point for each map.

### Models and textures

- **Textures** come from the right `.txd`, through the game's own lookup (.ide → `txdp` parents → `vehicle.txd`).
  All PC texture formats are decoded.
- **Transparency** is a hard cut-out for fences and leaves and blended for glass and smoke. Objects the game
  draws double-sided stay double-sided.
- **Vehicles:** damaged and low-detail parts are hidden. The wheel is copied onto all four corners, and the
  placeholder paint becomes a red/white paint job with real light colours. Change these in
  `GtaMaterials.Tint` in `ModelGeometry.cs`.

### Cars

- Press **Use** to get in. Inside Sandbox each car is one of Sandbox's own `FourWheelVehicle`s with its chase
  camera, on a rigged copy of the GTA model. Mass, top speed, power, drive type and grip come from
  `handling.cfg`. Elsewhere the mount falls back to a simpler car of its own.
- **Sounds are the game's own**, from the `GENRL` bank each car uses in San Andreas:
  - engine idle, a rev sweep for each gear, cruise and throttle-off sounds
  - horn on **Attack1**, and a siren on emergency vehicles that **Attack2** toggles
  - tyre squeal, crashes, the door and the starter
- GTA peds can drive them too, sitting in the game's car pose.

### Radio

- Every car has the game's radio: all 11 stations, from Playback FM to WCTR, read straight from `audio/streams`.
  Only the driver hears it, as in San Andreas.
- **Reload (R)** tunes to the next station. Past the last one the radio is off. The station name shows at the
  top of the screen.
- Tuning in lands in the middle of a song. After that, songs play with their DJ intros and outros, and station
  chatter and the game's adverts play between them.
- The track that's playing is decrypted into the game's data folder (`gtasa_radio/`) and deleted when it ends.

## Limits

- **Which voice belongs to which ped** is stored inside the game's `.exe`, not in any data file, so the mount
  can't look it up. It estimates each speech bank's pitch to tell male voices from female ones, then gives
  each ped type a fixed voice of the right gender. The voice will fit, but it's usually not the exact one
  that ped type uses in the game.
- Bikes, boats, planes and helicopters are models only, not drivable. No traffic or ped spawning across the
  map, no interiors, no day/night cycle.
- Which engine bank each car uses is also in the `.exe`; the mount uses a community-made list of it.
- The player model (CJ) is assembled from clothing at runtime by the game, so CJ isn't a ped prefab.
  His body parts are in `player/...`.
- Loading `san_andreas.scene` takes a while the first time, because the whole map is built and merged.

## Status

Work in progress. It compiles and runs. The map, NPCs, cars and car sounds have been tested in the editor
and the game. Weapons are in the spawn menu, but how they sit in the hand hasn't been checked yet.

## Files

```
gtasa_mount.sbproj             s&box project (Type: mount)
Assets/shaders/gtasa.shader    texture × material colour × optional baked light, cut-out or blended
Code/GtaSaMount.cs             finds the install, indexes everything, registers all resources
Code/ModelGeometry.cs          .dff → pieces with materials, skin weights, frame transforms (models + map)
Code/GtaModelLoader.cs         pieces → s&box Model (meshes, bones, collision)
Code/Animation.cs              ped rig, .ifp sampling, skeleton / clip / animation graph loaders
Code/Npc.cs                    GtaPed NPC component and the NPC prefab loader
Code/Sounds.cs                 sound loader and voice casting
Code/Vehicles.cs               handling.cfg, car prefabs (Sandbox car or GtaVehicle fallback)
Code/RiggedVehicle.cs          car model with wheel bones for Sandbox's car
Code/VehicleAudio.cs           which GENRL banks each car uses, and the car sound component
Code/Weapons.cs                GTA weapons on the engine's BaseCombatWeapon
Code/PedPhysics.cs             ped ragdolls and hitboxes, built on the skeleton
Code/Radio.cs                  radio stations from audio/streams, and the car radio component
Code/MapScene.cs               map scenes: chunked world, collision, water, lighting, spawn
Code/GtaConvert.cs             GTA space (metres, Y forward) → s&box space (inches, X forward)
install-to-game.sh             copies the compiled mount into the game's mounts folder
Code/Formats/                  file readers: .img, RenderWare chunks, .txd, .dff, .ide, animgrp.dat,
                               .ifp, SFX banks, .ipl, .col, water.dat
```
