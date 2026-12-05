# Craft from Storage for Xbox GamePass for PC

![Craft from Storage for Xbox GamePass for PC](images/cover.jpg)

Version 1.0.0. A BepInEx mod for The Planet Crafter.

> [!WARNING]
> **Only for the Xbox version of The Planet Crafter on PC** (Xbox GamePass for PC or Microsoft Store on Windows). It does **not** work with the Steam version or on Xbox consoles.

## Features

- **Craft and build from storage.** Crafting stations and the construction menu take the ingredients you do not carry from storage within range of you. The range is a setting; the default is 200 meters.
- **Highlighted ingredients.** An ingredient that nearby storage holds is lit like one you carry, in the crafting and construction panels and in the recipes pinned to the HUD.
- **Machines filled with a click.** In the "Show DNA recipes" list of the incubator and the genetic manipulator, click a recipe: its ingredients go into the machine and it starts. In the genetic extractor, click an item in its list: one goes into the extractor.
- **Multiplayer.** Works in co-op on Xbox GamePass for PC, for the host and for guests. See [Co-op](#co-op).

### Good to know

- **Which storage counts.** Lockers and storage crates you built, on the planet you are on. Machines that produce items into their own inventory count too: beehives, water collectors, extractors and the like. Machines that hold what you put into them (growers, recyclers, rockets) do not, and neither do the containers found in the world.
- **Order.** What you carry is used first, then storage from nearest to farthest.
- **Room.** A crafted item needs a free slot in your backpack, and an upgrade of gear you wear needs one for each ingredient that comes from storage. Building needs none.
- **Rockets.** The game builds a rocket on its platform from what is in your backpack. The mod first fetches the ingredients you lack from storage into the backpack, so each of them needs a free slot for a moment. Without room you get the game's inventory-full message.
- **Incubator and genetic manipulator.** The machine has to be empty; otherwise you get the inventory-full message. Which result it works on is decided as when you fill it by hand: where several recipes use the same ingredients, the game draws one of them, so it is not always the one you clicked.
- **Genetic extractor.** One item for each click, from your backpack first and then from storage. Extracting is still done with the extractor's own button.
- **A fault of the game with rockets.** The rocket panel shows an ingredient you are wearing, such as the compass, as available, but the game only builds from the backpack, so the click does nothing. Take the item off first, or keep a spare one in storage.
- **Pinned recipes** are checked every couple of seconds. For a guest in co-op the host is asked, so the icons can be a few seconds behind.
- **Left to the game.** Free-craft mode, and placing an item you carry.

## Requirements

- The Planet Crafter from Xbox PC Game Pass. Tested on game version 2.103.
- BepInEx 6 for IL2CPP games, 64-bit. Tested with builds 6.0.0-be.793 and be.785.

The mod has been tested on its own, with no other mod installed.

## Install

You need two things: **BepInEx**, which loads mods into the game, and **this mod's file**. Allow a few minutes.

### Step 1: Find the game folder

The game is usually here:

```
C:\XboxGames\The Planet Crafter\Content
```

Installed somewhere else? In the Xbox app, right-click the game, then **Manage** > **Files** > **Browse**, and open the `Content` folder.

You are in the right place when you see `Planet Crafter.exe`.

### Step 2: Install BepInEx

*Already have BepInEx for another mod? Go to step 3.*

1. Download **[BepInEx 6.0.0-be.793](https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip)** (IL2CPP, Windows x64).
2. Unpack the zip **into the game folder**.
3. Start the game, wait for the main menu, then quit. This first start is slower than usual.

After unpacking, these sit beside the game's own files. They all belong to BepInEx; leave them where they are.

```
Content
├── BepInEx
├── dotnet
├── .doorstop_version
├── changelog.txt
├── doorstop_config.ini
├── winhttp.dll
└── Planet Crafter.exe      (the game)
```

This is the build the mod was tested with. Other builds are listed on the [BepInEx builds page](https://builds.bepinex.dev/projects/bepinex_be).

### Step 3: Change one BepInEx setting

> [!IMPORTANT]
> Do not skip this step. With the setting left on, the game crashed in testing (error `0x80131506`).

1. Open this file with Notepad:

   ```
   BepInEx\config\BepInEx.cfg
   ```

2. Under `[Logging]`, change `UnityLogListening` from `true` to `false`:

   ```ini
   [Logging]
   UnityLogListening = false
   ```

3. Save the file.

### Step 4: Add the mod

1. Download **`CraftFromStorageXbox-1.0.0.zip`** from the [latest release](https://github.com/drblink182/CraftFromStorageXbox/releases/latest) and unpack it.
2. Copy `CraftFromStorageXbox.dll` into this folder:

   ```
   BepInEx\plugins
   ```

### Step 5: Check that it works

Start the game and load a save. Put an ingredient in a locker, then open a crafting station without carrying it. The recipe's icon for that ingredient is lit, and you can craft.

### If nothing happens

Open `BepInEx\LogOutput.log` in the game folder.

| What you find | What it means | What to do |
| --- | --- | --- |
| There is no such file | BepInEx is not in the game folder | Redo step 2 |
| The file does not mention `Craft from Storage` | The DLL is not in `BepInEx\plugins` | Redo step 4 |
| The file mentions `Craft from Storage` | The mod is loaded | See [If something stops working](#if-something-stops-working) |

### Update or remove

- **Update:** replace `CraftFromStorageXbox.dll` with the new one.
- **Remove:** delete `CraftFromStorageXbox.dll` from `BepInEx\plugins`.

The mod keeps nothing in your save: everything it crafts, builds or moves is an ordinary item or building.

## Settings

`BepInEx\config\CraftFromStorageXbox.cfg` is created the first time the game starts with the mod. A change takes effect at the next start.

| Setting | Default | Effect |
| --- | --- | --- |
| Enabled | true | When false the mod does nothing and the game runs unmodified. |
| RangeMeters | 200 | How far from you storage is searched, in meters. Write decimals with a point. |

That is the whole file.

## Co-op

- **Who needs the mod.** Every player who wants to craft and build from storage, in the same version. A player without it can still join and plays the ordinary game.
- **The host does the work.** A guest's game asks the host, and the host takes the materials and hands over the result. The host does not have to be nearby: storage is searched around the player who is crafting or building.
- **Range.** The host's `RangeMeters` is used for every player.
- **Same planet.** A guest on a different planet from the host plays the ordinary game there.
- **Buildings are paid for when they are placed.** The game places a building first and takes the materials afterwards, and so does the mod. If someone else uses up the materials in the few seconds between a guest picking a blueprint and placing it, the building stands and nobody pays for it.
- **Different versions.** If host and guest run different versions of the mod, both play the ordinary game together and each log says so.
- **A fix for the game itself.** The game ignores clicks on crafting stations and containers while it believes a building is being placed, and it goes on believing that when the connection is lost with a blueprint in hand: after rejoining, stations do nothing until something has been built. The mod clears that leftover state whenever a world is entered.
- **A fault of the game the mod leaves alone.** When a guest joins, the host's limit on pinned recipes becomes that of the guest's pinning chip, so a host with a better chip loses pinned recipes. It happens with the mod switched off as well. Taking the chip off and putting it back on restores the limit.

The co-op parts have been tested with one guest on this version and with two guests on an earlier build. Treat them as experimental.

## If something stops working

The mod never puts messages on the screen. What it has to say is in `BepInEx\LogOutput.log`.

It is made of seven parts that fail separately: lit icons in the panels, lit icons in the pinned recipes, crafting alone, the host's crafting, a guest's requests, building, and filling machines from their lists. A part that cannot work is switched off until the game is restarted, the ordinary game applies there, and the other parts keep running. The log then has a line that begins with the part's name and `is off until the game is restarted`, followed by the reason.

- **After a game update.** The mod runs on any version of the game. At start-up it checks that the game still has everything it uses, and leaves out only the parts that need something that is gone. The icons are the last to go, so they may still show what storage holds while crafting from it is off.
- **While playing.** A part that fails three times within five minutes without having changed anything is switched off. A failure while items were being moved switches the part off at once, after everything has been put back.
- **What it cannot notice.** A game update that changes how something behaves without changing its name. If crafting or building from storage misbehaves after an update, set `Enabled = false` until the mod is updated.

## Reporting a problem

Send `BepInEx\LogOutput.log` from the session in which it happened, and say what you clicked. In co-op, the host's log matters most.

For a more detailed log, create an empty file named `CraftFromStorageXbox.dev.cfg` in `BepInEx\config`, start the game once, quit, open the file and set `DebugLogging = true`. That file also holds settings used in development; each has its description in the file.

## Source

The source is in `CraftFromStorageXbox`. To build it you need the .NET 8 SDK and a folder named `References` beside the project folders, holding copies of two folders from a game installation with BepInEx set up: `BepInEx\core` as `References\core` and `BepInEx\interop` as `References\interop`. Then:

```
dotnet build .\CraftFromStorageXbox\CraftFromStorageXbox.csproj -c Release
```

The result is `CraftFromStorageXbox\bin\Release\net6.0\CraftFromStorageXbox.dll`.

## Licence

Copyright (C) 2026 DrBlink182

This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.

This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU General Public License for more details.

The full text is in the `LICENSE` file that comes with the mod. It is also at <https://www.gnu.org/licenses/>.
