# VS Globe 1.1.1 (tested on Vintage Story 1.22.7, 1.22.8 and 1.23.0-pre.4)

New worlds at least 1024 blocks wide wrap from east to west. Existing worlds are never changed.
They also have two poles: walk over the top or bottom and you come out on the other side of the globe.

When you make a new single player world, a screen with a globe asks how big it should be, whether it has time zones, and how much water, warmth, rain and high land there is.
On a server, pick a size with worldWidth and worldLength. True globes, twice as wide as they are high between the poles:
1536 x 1024 (1024 around), 3072 x 2048 (2048 around), 11264 x 7168 (8192 around), 19456 x 11264 (16384 around).

A planet from a picture: the page "Kind of land" makes the land from a height map, for example the Earth that comes with the mod, or your own.
Use a grey PNG or JPG of the whole planet, twice as wide as high, north at the top, white for high and black for low, and put it in `VintagestoryData/ModData/vsglobe/planets`.
On a server, add `"vsglobePlanet": "Earth"` or the name of the file to WorldConfiguration in serverconfig.json before the world is made. The planet is kept in the world, so the picture isn't needed afterwards.
The size slider goes from 1,024 blocks to the biggest map of the game (67 million blocks). The real Earth is 1:1 at 40,075,264 blocks around. On big globes the space between the dots of the picture is filled in with bays and hills (`src/PlanetDetail.cs`).

Realistic land (what every new globe starts with; the page "Kind of land" has the game's own land and the rest): the whole planet is made from the seed. Plates push up mountains, rain wears valleys into them, and there are volcanoes with lava in the crater, island chains that end in atolls, fjords, deltas, canyons with stepped walls, dunes, sea cliffs and dry land behind mountains. A server makes it too if the size is one of the true globes above and no other mod shapes the land. Add `"vsglobePlanet": "Game"` for the game's own land, or `"Realistic land"` to get it anyway, before the world is made. There are also lakes above the sea, rivers that come down from the mountains with waterfalls, glaciers, sinkholes and very big caves. Lakes and rivers need a globe of at most about 18,000 blocks around; on a bigger one the dots of the map are wider than a river, and there only volcanoes have a lake. The places of the story stand on level, dry ground of their own on made planets; in a world made earlier only those that nobody has been near yet. A new world with this land is made 384 blocks high, so that the mountains have room, unless it was asked to be higher or much lower.

Real heights: with the Earth from 40,960 blocks around, the switch "Download real heights while you explore" on the page where you pick the picture is on for new worlds, and the world gets 512 blocks high. Maps of the places you explore are then downloaded from Terrain Tiles on Amazon's servers, so Amazon can see your internet address and which places on the globe you visit. Turn it off if you don't want that; the land is a lot flatter then. Without internet the game works too, with the map in the mod. On a server it is off; add `"vsglobeRealHeights": "true"` next to `"vsglobePlanet": "Earth"` before the world is made.
The computer that runs the world then downloads the heights around each player from Terrain Tiles (a free map service on Amazon's servers), so that service sees which places are asked for. The maps are kept in `VintagestoryData/ModData/vsglobe/heights`. Land made without internet follows the map in the mod and stays like that; the two are blended where they meet. Not used around the poles and on Greenland.

Hills on those planets: mountain ranges and high plains are squeezed to fit below the sky, but what stands out from the land around it keeps its real height for as long as that fits (`Planet.WithRealHills`). Steps in the data, where two measurements meet, are smoothed (`RealHeights.Mend`). Worlds made before 1.0 keep their land.

How it works: the outer strips of the map are live copies of the opposite side. When you walk 4 blocks past
the seam, the client moves you one world width, before the camera is placed, onto identical land. Past a pole the copies are turned half around, and so are you and the sky.

- `src/Globe.cs` the sizes and wrap-around maths
- `src/MirrorSystem.cs` server: copies land, keeps both copies equal
- `src/ExplorerTools.cs`, `src/InstrumentView.cs` compass, sextant and ship's clock. Left out for now: nobody can make them, see `later/README.txt`
- `src/OtherShaders.cs` works together with shader and visual mods. `tools/shmix` puts the shaders of the game, of those mods and of this one together and checks them
- `src/LandScouts.cs`, `src/LandScout.cs` the real land in the globe screen: hidden copies of the game's server measure it, up to 8 at once when another mod shapes the land
- `src/PlanetGlobe.cs` the globe on a stand that shows your own planet (its shapes come from `tools/shapes/make_shapes.py`)
- `src/SettingsScreen.cs` the window with the settings (Shift+M)
- `src/Space.cs` the view from space, with `space.vsh` and `space.fsh`
- `src/Ropes.cs` ropes and leads across borders
- `src/ClientCrossing.cs` client: the crossing itself, and the `.globe` command
- `src/SeamTerrain.cs` world generation: ground joins up at the seam in worlds made before 0.1.6
- `src/RoundMaps.cs` climate, forests, kinds of land, rock and ore wrap around the world
- `src/RoundTerrain.cs` hills run on across the seam (new worlds from 0.1.6)
- `src/RoundWorldGen.cs` caves and ore run on; no buildings, ponds or story places cut by the seam
- `src/GlobeClimate.cs` hot equator, icy top and bottom, and a mild place to start (new worlds from 0.1.7)
- `src/PlanetPicture.cs`, `src/Planet.cs` height maps, and the land made from them
- `src/MadeLand.cs` realistic land: plates, erosion, volcanoes, rivers and the coast, all from the seed
- `src/PlanetShapes.cs` the small shapes on that land: steps in canyons, dunes, cliffs, craters
- `src/HighWater.cs` lakes and rivers above the sea, and the waterfalls between them. A river is a row of pools that stand still, because the game's water does too
- `src/BigCaves.cs` big caves and sinkholes, worked out from the seed for each block
- `src/VolcanoRock.cs` basalt, lava and sealed crater walls. Lesson: never take the highest value of the game's whole RainHeightMap, it can hold nonsense
- `src/RealHeights.cs` downloads and keeps the real heights, and remembers in the save which places have them
- `src/PolarSea.cs` the island and the sea around each pole. The two polar areas are square, lie further down on the map and join the rest of the world on four sides (see `src/Globe.cs`)
- `src/GlobeWeather.cs` rain, clouds, wind, fog and lightning go around the globe too
- `src/SeamEntities.cs` creatures, items and other players show up across the seam
- `src/Sky.cs` client: sun, moon and stars stay in place when you walk over a pole
- `src/DustCloud.cs` client: the dust around the devastated lands bends with the planet and is seen the short way round
- `src/RoundMaps.cs` server: joins map layers of other mods in place, so mods that look up their own layer still find it
- `src/SeamEffects.cs` sounds, particles and temporal stability go across the seam
- `src/TimeZones.cs` sun, moon, stars, night cold and animals follow the time of day where they are
- `src/GlobeCreator.cs`, `src/GlobeSize.cs`, `src/ExampleLand.cs` the screen that asks for the size of a new globe
- `src/LandScouts.cs`, `src/LandScout.cs`, `src/LandGrid.cs` that screen soon shows the real land, also when a mod shapes it. For that it starts a second, hidden copy of the game's own server (only reachable from the same computer) in a temporary folder, with only the mods that shape land. It measures the ground, sends the heights back and stops. Nothing of it ends up in your world, and the folder is removed
- `src/OtherTerrain.cs` finds out whether another mod shapes the land, and asks that mod for the land past the end so that `RoundTerrain.cs` can join it up
- `src/FarSketch.cs` server: makes a simple version of far land ahead of time, with the game's own steps and nothing saved; `FarLand.cs` asks for it, nearest first (`.globe ahead off` stops that)
- `src/SafeClosing.cs` client: when you close the window with the X, the game waits until your world is saved
- `src/MapTeleport.cs` right click on the map to go there, in creative mode or with the right to use /tp
- `src/ServerSpeed.cs` room and threads for making land with a big view distance, and no work for land that gets replaced by a copy; `src/Smoothness.cs` writes to the log what slow frames are made of
- `src/Clouds.cs` bends the thick clouds and lets them reach as far as far land, for the game's clouds and for Valk's Fuzzy Clouds
- `src/CloudLayer.cs` keeps the clouds where they are when you cross, turns them along at a pole, and makes sure no patch of clouds comes back. Test: `CLOUDS=1 POLES=1` with run.sh
- `src/GlobeLook.cs`, `src/SeaPlan.cs` the choices for water, sea level, climate and hills, and where the game will put the oceans
- `src/FarLand.cs` client: land past the view distance that you have seen before; `src/FarCapture.cs` reads it, `src/FarSection.cs` and `src/FarStore.cs` keep it, `src/FarMesher.cs` and `assets/` draw it. From the band you see the same land around a pole as from the lid itself (`ViewsOf`), so nothing changes when you cross
- `src/SharpLand.cs` the sharp picture of the planet: the real land from the seed, made in the background while people play. Kept in `ModData/vsglobe/maps`, and made again when it isn't there
- `src/DiscoveredMap.cs` the switch "Map fully discovered": keeps a picture of the whole planet in the world, and the maps draw it wherever you haven't been. `/globe discovered on` (or off) for worlds you already have; on a server `"vsglobeDiscovered": "true"` in WorldConfiguration before the world is made
- `src/GlobeMap.cs`, `src/GlobePicture.cs`, `src/GlobeTiles.cs` client: the world map as a globe that unwraps when you zoom in
- `src/Curve.cs` client: bends far land and clouds down in the game's shaders, more the higher you are
- `src/FarOut.cs` keeps the ground solid more than 16.7 million blocks from the corner of the map, where the game's own sums get too rough
- `src/Patches.cs` changes to the game's own code (Harmony)

Build: `dotnet build -c Release -p:GameDir="<game folder>"`, then zip `bin/vsglobe.dll` with `modinfo.json`.

Map (M): drag to turn the globe, scroll to zoom (close by it is the normal flat map), space to go to yourself.

Commands: `.globe` (where am I), `.globe say` (announce crossings), `.globe curve 100` (how strong the bend is, 0-300), `.globe far 4096` (how far the far land goes, 0 = off), `/day` and `/night` (where you are; `/time set …` works the same way), `/globe` (compare the copies, admin only), `/globe timezones on` (or off, from the next start of the world, admin only).
