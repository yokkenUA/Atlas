# Atlas

A [GH](https://github.com/Gordin/GameHelper2) plugin that overlays
the endgame Atlas: it labels each map node with its name, content badges and biome border, can hide
completed / not-accessible maps, draws routing lines to citadels / towers / searched maps, and
colour-codes maps via custom groups.

All per-node data (map id, biome, completed / accessible state) is read straight from game memory
using offsets verified live for build **0.5.x**.

## Requirements

- A current [GH](https://github.com/Gordin/GameHelper2) checkout (this is a plugin, not a
  standalone app).
- .NET 10 SDK (targets `net10.0-windows`, x64).

## Build & install

Drop this repo into the GameHelper2 `Plugins` directory so the layout is:

```
<GameHelper2>/
  GameHelper/GameHelper.csproj
  Plugins/
    Atlas/               ← contents of this repo
      Atlas.csproj
      json/biome.json
      ...
```

The `.csproj` expects `..\..\GameHelper\GameHelper.csproj` and, on build, copies `Atlas.dll` plus
the `json/` data into `GameHelper/<OutDir>/Plugins/Atlas/`. Build, then enable **Atlas** in
GameHelper's plugin list and open the in-game Atlas (World) screen.

> The `json/` folder (biome / content definitions) is **source data and must ship with the repo** —
> without it biome borders and content badges are empty.

## Settings (highlights)

- **Search Maps** — highlight and draw lines to matching maps (comma-separated).
- **Draw Lines Settings** — route lines through nodes (A\*), and to citadels / towers / search hits.
- **Hide Completed Maps** / **Hide Not Accessible Maps** — filter nodes by state.
- **Show Biome Border** — colour each node's border by biome.
- **Layout Settings** — nudge / scale the labels.
- **Map Groups** — colour-code custom lists of maps (Citadels, Towers, …).
- **Factions** — castle minimap settings (league, refresh). In a Conquerors of Wraeclast battle (campaign and
  endgame) Atlas also suggests a deployment: each suggested army card and its square on the
  battlefield get the same colour and number. The planner is always on and switches itself off
  while the separate Conquerors plugin is enabled.
  The Factions tab also lists every Recruitment Outpost on the atlas (troop, units, power per unit,
  total power, gold for the whole stack, status); outposts are labelled with their troop on the
  atlas and clicking a row routes to it. In the castle's army window Atlas recommends the best 8
  stacks out of army + reserve (power, front/back roles, ally auras): green = take from reserve,
  red = drop; open outposts that would improve that army lead the outpost table in blue.
  The troop table can be filtered by tier (Regular / Veteran / Elite). **Maps away** limits, per troop
  or tier, how far an outpost may be to get marked (0 = only those open now). Bugged outposts that are open
  but have 0 units to hire are left out.
  With allied armies each army gets its own colour, shown on its commander portrait too; untick
  "Recommend army" on an ally's portrait to leave that army alone. Stacks
  that never shrink (Execratus Poleaxe) are always kept and placed in the front row, and Enduring
  buffs from several adjacent stacks stack.
- **Castle minimap** — every castle of the league (from the public endgame-castles API) in the
  top-right corner, coloured by faction like the Live Map; castles under attack pulse red. Click a
  castle to pan the atlas there.
- **Remember the atlas** — node content, hideouts and recruit outposts are kept per league, so
  counts and routes survive the game unloading far nodes.
- **Content tab** — a side tab listing the maps with the content you filter for, with hops; click a
  row and Atlas pans the atlas to it (mouse drag via window messages; moving the mouse more than
  15 px stops it). The Content and Target headers are dropdown filters.
- **Hideouts tab** — new (not yet seen) hideouts are marked NEW in the list and on the atlas, and a
  banner pops up when an unseen hideout offers a reward from your alert list (by default 10x
  Divine Orb, Mirror of Kalandra, Hinekora's Lock, Headhunter, Mageblood; editable in settings).

## Credits

- Built as a plugin for [GH](https://github.com/Gordin/GameHelper2).

## License

[Free-Copyleft License 1.0](LICENSE) — free to use, modify and share, on these terms:

- Any derivative work, including ports to another language, must stay open source under the same license and credit this repository.
- If the code ends up in closed-source software or as part of another product, that product must be free of charge.
- Selling it, or any product that contains it, ends your license and gives the author the right to decompile that product and publish the result.

Releases published before this change stay under the license they were released with.

**RU:** код можно свободно использовать и менять, но производные работы (включая порты на другие языки) должны оставаться открытыми под этой же лицензией. Закрытый софт или продукт, в который входит этот код, обязан быть бесплатным. При продаже лицензия прекращается, и автор получает право декомпилировать такой продукт и опубликовать результат.

## Disclaimer

This is a read-only overlay tool for personal use. Use at your own risk and in accordance with the game's terms of service.
