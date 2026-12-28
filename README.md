# Aster & Leaf — Story Traders

Source code of the SPT mod "Aster & Leaf — Story Traders". This repository contains **code only** — the playable mod data is distributed in the release package on the mod page.

## Layout

```
AsterTrader/src/     Server-side mod (C#, .NET 10)
LeafTrader/src/      Server-side mod (C#, .NET 10)
client/              BepInEx IL2CPP plugins
  AsterVisit / LeafVisit / LanternVisit   visit-screen plugins (media, dialogs, BGM)
  VisitShared       shared library (build first, output goes to each plugin's libs\)
  AsterPouch / AsterMasterKey / AsterSupply / LeafSupply   extra client plugins
```

Excluded on purpose (shipped with the release package instead): `moddata/` (quests, dialogs, items, locales, quest images), `client/config/` (media rules), `client/media/` (art), audio bundles.

## Building

Server mods:

- Drop the SPT server assemblies (`SPTarkov.Common.dll`, `SPTarkov.DI.dll`, `SPTarkov.Reflection.dll`, `SPTarkov.Server.Core.dll`, `SemanticVersioning.dll`, `0Harmony.dll`) next to the `.csproj`.
- `dotnet build -c Release AsterTrader/src` / `LeafTrader/src`

Client plugins:

- The `.csproj` files reference your BepInEx folder via the `$(BE)` path (edit it, or pass `-p:BE=D:\SPT\BepInEx`).
- Build `client/VisitShared` first, then copy the output `VisitShared.dll` into `AsterVisit\libs\`, `LeafVisit\libs\`, `LanternVisit\libs\`.
- Then build each plugin: `dotnet build -c Release client/LeafVisit`

## Install (players)

Download the release package from the mod page and merge `BepInEx\` + `SPT_Runtime\` into your SPT root folder.

## License

See [LICENSE](LICENSE).
