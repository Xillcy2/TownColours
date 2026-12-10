TOWN COLOURS - a code mod for Meitou (Kenshi)
=============================================

Town buildings take a colour by what they are, so a town reads at a glance:

  Bars                       amber      Doctors                    white
  Weapon shops               red        Robotics shops             teal
  Armour and clothing shops  blue       Blueprint and map sellers  purple
  General stores             yellow     Faction headquarters       gold
  Food shops                 green      Barracks and armouries     slate
  Drug and drink shops       pink       Homes, walls, towers       as the game draws them

How it knows: every town's residents are housed by the game's own rule, and each building takes
its role from who lives there (a bar's barman, a shop and what its stock is mostly made of, a
faction's headquarters, the guards' barracks). Works with mods that add towns, shops and factions.

Two looks, switchable live:
  Tinted (natural)  the colour mixes with the building's own textures.
  Overlay (vivid)   a strong wash of colour, like the game's highlight on signs.
Lighting, shadows and detail stay in both; the strength is yours to set. Outside walls, roofs and signs are coloured; interiors and furniture
never. Far away, a town drawn as one distant mesh shows its normal colours until you come closer.

OPTIONS
-------
Esc > Settings > Mod settings > Town Colours (needs the Mod Settings mod), all at once:
on/off, look (tinted or overlay), colour strength, signs on/off, and a colour per kind of building. Without Mod Settings,
edit TownColours.settings.json (restart to apply).

F10 menu, "Town colours: building at screen centre": what the nearest building is and its colour.

REQUIREMENTS
------------
- Meitou with code mods: 0.17.0 and 0.17.1, the 0.16.1 nightlies (2026-11-04 on) and the 0.17.2
  nightlies. One package for both kinds of game: it loads the build made for the one you run.
  If a later Meitou changes the part of the renderer it uses, it switches itself off and says so
  in the log.

INSTALL
-------
1. Close the Meitou launcher completely.
2. Copy the TownColours folder into  <Steam>\steamapps\common\Kenshi\mods\
3. Open the launcher, tick TownColours, press Play and allow its code.
4. The log shows "TownColours: ... town buildings coloured" when it loaded.
