# TMLootTracker

TMLootTracker displays map time, kill counts and item quantities. Ground drops are counted by stack size and tracked once per entity per map instance. The loot details in session history show net inventory changes during each run. Optional pickup notifications show inventory gains for tracked items.

## Tracked items

Exalted Orb and Chaos Orb each have normal, Greater and Perfect entries. Divine Orb is also included. The tracker matches the full metadata path. Tiers with the same artwork keep distinct labels and counts.

In **Custom Tracking**, paste the Type and Icon paths from PoE2DB. The Type path alone is enough: the BaseType name and icon path come from `itemBases.json` (built from the RePoE PoE2 export), and a missing icon is downloaded once from the PoE2DB image CDN into the icons folder. You can also place a PNG there yourself. For example, `Art/2DItems/Currency/CurrencyRerollRare` uses `icons/Art/2DItems/Currency/CurrencyRerollRare.png`. Existing bare icon names still load from the root of that folder. Items without a PNG show a circle and their count.

## Divine estimate

Tracked ground drops are valued in divines with poe.ninja prices for the league chosen under **Pricing**. The time shown is when the prices were fetched. Ending a session stores its value and unit prices with it, and later price changes do not affect it. A session saved without prices is valued once, from the poe.ninja daily history for the day it ended (in the selected league), and then keeps that value. Prices change about hourly. The Vietnamese captions are PNGs in `icons/text`, because the default overlay font range has no Vietnamese letters. Items poe.ninja does not list are left out of the total and reported as without price.

## Deleting a map

Press **Delete** on a map row, then **Sure?** within three seconds. The map is removed permanently from the active or saved session, and the totals, average time and estimate are recalculated. The map you are currently in cannot be deleted until you leave it.

## Build & install

TMLootTracker 0.5.3 targets Windows x64, .NET 10 and GameHelper 3.0.7.
Build against the installed host with the .NET 10 SDK.

    dotnet build TMLootTracker.csproj -c Release -p:GameHelperDir="D:\autoplay\Wow\Wow"

Copy TMLootTracker.dll, itemBases.json, icons and Localization from
bin/Release/net10.0-windows into Plugins/TMLootTracker. Preserve config on upgrades.
Enable TMLootTracker in GameHelper.
If the XP bar cannot be resolved the tracker anchors to the bottom of the game viewport.

## Settings

The HUD-layout knobs live in a collapsed **Settings** header at the top of the panel:

| Setting | Default | Notes |
|---|---|---|
| **Compact bar height (px)** | `115` | Height of the hideout compact bar. |
| **History size** | `50` | Completed-map rows kept in the live session (table + memory); oldest dropped past this. |
| **Anchor to right side** | `on` | Side for the map strip's fallback position. |
| **Offset from bottom (px)** | `30` | Fallback only — used when the experience bar can't be located. |
| **Bar opacity** | `0.55` | Background opacity of both bars. |
| **Show kill counts** | `on` | Per-rarity monsters slain this run on the map strip. |

Below the header:

| Setting | Default | Notes |
|---|---|---|
| **View session history** | — | Opens the saved-sessions window (detail / delete per session). |
| **Sessions to keep** | `30` | Older sessions on disk are deleted once this many are stored. |
