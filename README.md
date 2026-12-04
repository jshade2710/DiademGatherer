# DiademGatherer

A Dalamud plugin that runs the Ishgardian Restoration loop in **The Diadem**: it
gathers a fixed route, certifies the loot, spends scrips, repairs, and re-enters
the instance — then does it again.

## What it does

- **Gathers a route natively.** It finds the real node near each recorded
  waypoint, flies in, lands, and works the item slots itself. Node approach uses
  a combined fly→land→walk path so it descends under navigation control rather
  than dropping onto the node.
- **Respects the node chains.** Diadem nodes spawn sequentially — the next node
  only appears once the previous one is *exhausted* — so it always empties a node
  before moving on. Abandoning one forfeits every node behind it.
- **Learns where to stand.** Whenever a node opens, the spot you were standing on
  is remembered and reused (several per node, picked at random) so approaches get
  more reliable over time and don't repeat the same pixel every lap.
- **Spends GP procs.** A Revisit proc refunds GP and adds integrity; the
  buff plan re-arms so that bonus is gathered under buffs.
- **Skyfishing via AutoHook.** Flies to grade-4 Diadem holes, faces the water,
  rotates between stand points when fish grow wary, and drives AutoHook over
  IPC (ships with built-in verified Sweatfish stands and a temporary Sweatfish
  preset).
- **Handles the round trip.** Leave duty → certify at Flotpassant → spend scrips
  at Enie → repair with dark matter → back in via Aurvael.
- **Stops at the cap.** Per-class Firmament score caps at 500,000; it skips
  turn-ins for a capped class instead of wasting points.

There's also a crafting loop (Artisan → Potkin turn-ins → Lizbeth's Kupo of
Fortune) for the collectables side.

## Requirements

- [vnavmesh](https://github.com/awgil/ffxiv_navmesh) — required, all movement
  goes through it
- [AutoHook](https://github.com/InitialDet/AutoHook) — only if you use Fishing mode
- [Artisan](https://github.com/PunishXIV/Artisan) — only if you use the Crafting tab

## Installation

DiademGatherer isn't in Dalamud's official plugin list, so you add its repository
to Dalamud once and then install it like any other plugin.

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this URL into the empty box:

   ```
   https://raw.githubusercontent.com/jshade2710/DiademGatherer/main/pluginmaster.json
   ```

3. Tick **Enabled** next to it, click the **+** button, then **Save and Close**.
4. Type `/xlplugins`, go to **All Plugins**, search for **Diadem Gatherer**, and
   click **Install**.
5. Install the plugins it depends on (see [Requirements](#requirements)) the
   same way — at minimum **vnavmesh**. Each one's page explains where to get it.

Updates arrive automatically through Dalamud from then on, like any other
plugin. To remove it, uninstall it from `/xlplugins`; you can also delete the
repository URL from `/xlsettings` if you won't use it again.

## Usage

Type `/diadem` to open or close the window. You can also open it from
`/xlplugins` with the plugin's **Open** button. The sidebar has five pages:
**Gathering**, **Fishing**, **Crafting**, **Scrip Shop** and **Settings**. At the
bottom it shows whether **vnavmesh**, **AutoHook** and **Artisan** are connected
(green means ready).

You can press Start from **inside the Diadem**, or from **the Firmament**, where
it walks to Aurvael and enters the Diadem for you. Anywhere else it waits and
begins once you zone in.

### Gathering (Mining or Botany)

1. Switch to **Miner** or **Botanist**.
2. Open **Gathering** and pick **Mining Route 1** or **Botany Route 1**. Both
   are built in, 16 nodes each, so there's nothing to record. Your current
   Firmament score for that class is shown on the card.
3. Check the **Run Options**:
   - **Certify loot at Flotpassant**: hand in what you gathered each time it
     leaves the instance.
   - **Auto-reinstance**: leave and re-enter before the instance timer runs out
     (the timer is in Settings, 150 minutes by default).
   - **Loop route indefinitely**: keep going round instead of stopping after
     one lap.
   - **Aetheromatic Auger**: shoot priority monsters (Icetraps first) between
     gathers.
4. Press **Start Gathering**. A warning appears under the button if you're on
   the wrong job.

While it runs you get a live card and **Pause / Resume**, **Skip Node**,
**Reinstance** (leave now) and **Stop**.

### Fishing (Skyfishing)

Requires **AutoHook**.

1. Switch to **Fisher** and have **Diadem Hoverworm** bait on you.
2. Open **Fishing** and pick a hole. **Sweatfish** (Blustery Cloudtop) comes
   with its standing spots built in, so you don't need to record anything.
3. **AutoHook Preset**: leave **Use built-in temporary preset** on to use the
   bundled Sweatfish rotation. It needs **3,450+ Gathering**, and the card
   shows yours. It's loaded into AutoHook only while fishing and removed when
   you stop, so it never ends up in your saved presets. Turn it off to type the
   name of your own AutoHook preset instead. The name must match exactly,
   including capitals and spaces.
4. **Wariness Shuffle**: fish stop biting if you stay in one place too long.
   With **Move when fish grow wary** on, it moves to the next standing spot
   after the set time (45 minutes by default).
5. Press **Start Fishing**. It flies to the hole, lands, faces the water and hands the
   rod to AutoHook. It checks the line went in and retries, stepping toward the
   water, if it didn't.

**Re-approach** sends it back to the spot if it's been knocked out of
position. For a hole with no built-in spots, open **Spots & Shuffle**, stand
where you can cast, and press **Record main spot**. Then add a couple of
**shuffle spots** well down the island. A few steps away isn't enough to reset
the fish.

### Crafting (Firmament collectables)

Requires **Artisan**. Start it **in the Firmament**.

1. Open **Crafting** and use **+ Add** (or **Add All Classes**) to queue
   collectables. Each row has an on/off box and a **Batch** size, which is how
   many to craft before handing them in. The list runs top to bottom.
2. Press **Start Crafting**. It crafts a batch with Artisan, turns it in to
   the Potkin, and repeats.
3. Every few turn-ins (set in Settings) it plays **Lizbeth's Kupo of Fortune**.
   **Play Kupo Now** plays the cards straight away and then stops.

A class stops being turned in once its score reaches the cap. The cap is in
Settings and can be switched off there.

### Scrip Shop

1. Open **Scrip Shop** and add **Purchase Goals** with **+ Add Goal**. Set
   **To Buy** to how many you want. It counts down as it buys, so storing items
   in a retainer won't make it buy them again.
2. Tick **Keep Buying** on one item to spend leftover scrips on it forever, so
   your scrips never sit at the cap.
3. With **Auto-spend scrips at Enie** on, it shops whenever your scrips pass
   the **Spend at** amount. **Spend Scrips Now (Enie)** goes shopping
   immediately and then stops.

### Settings

- **Routes**: node search radius, minimum GP before using Bountiful Yield /
  Harvest II on normal nodes, and the reinstance timer.
- **Crafting**: how often to play Kupo, how many vouchers to keep, and the
  score cap.
- **Repair**: repair with dark matter between instances once your gear drops
  below a set percentage.
- **Troubleshooting**: see below.

## Reporting a problem

**Settings → Troubleshooting → Save Log Report.**

That writes `diadem-report.txt` next to the plugin config and copies the path to
your clipboard. Attach it to the issue. It contains only this plugin's log lines
plus your settings — Dalamud's own log interleaves every plugin, which is too
noisy to be useful. Mention which node label it went wrong at (e.g. `R4`, `B7`)
if you know it; the report is indexed by those.

## Credit

Node-approach behaviour follows
[GatherBuddyReborn](https://github.com/FFXIV-CombatReborn/GatherBuddyReborn)
(Apache-2.0) — its combined-path routine, interaction envelope and repair
sequence were the reference for getting this reliable.
