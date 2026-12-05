# Changelog

## 1.0.0

First release.

- Craft at a station with ingredients from nearby storage, playing alone or as host or guest in co-op.
- Build from the construction menu with materials from nearby storage, playing alone or in co-op.
- Ingredients that storage would supply are lit in the crafting and construction panels and in the recipes pinned to the HUD.
- Rockets: the ingredients the backpack lacks are fetched from storage, and the game then builds the rocket.
- Incubator and genetic manipulator: a click on a recipe in the "Show DNA recipes" list puts its ingredients into the machine and starts it, and the ingredients in that list are lit from storage.
- Genetic extractor: a click on an item in its list puts one such item into the extractor.
- Lockers, storage crates and item-producing machines count as storage.
- Two settings: `Enabled` and `RangeMeters`.
- Clears the game's leftover "placing a building" state when a world is entered. Without that, a player who lost the connection with a blueprint in hand came back to crafting stations and containers that ignored clicks.
- Each part of the mod switches itself off without affecting the others when it cannot work, for example after a game update.
