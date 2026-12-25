# VS Globe

A mod for [Vintage Story](https://www.vintagestory.at/) that turns new worlds into a seamless globe. Walk in a straight line and you come back to where you started.

- Needs Vintage Story 1.22.7 or newer. Only new worlds become globes; your existing worlds are not changed.
- The add-on VS Globe: Living Volcanoes makes the volcanoes erupt.

## Build it yourself

You need the .NET 10 SDK and a copy of the game or its server.

```
dotnet build -c Release -p:GameDir=<game or server folder>
```

`pack.py` puts the finished zip together. [DEVELOPING.md](DEVELOPING.md) explains what each file does and how to test.

## Licence

Made by BurB, coded with Claude. It was written by AI, so it's only fair that the code can be shared: use it, change it and share it under the [Apache 2.0 licence](LICENSE). Keep the credit in [NOTICE](NOTICE) with it, and say which files you changed.

If you use this code, please credit BurB on your mod page and link to https://mods.vintagestory.at/vsglobe.
Parts and map data by others are listed in [THIRD-PARTY.md](THIRD-PARTY.md) and keep their own terms.
