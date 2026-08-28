# Arma Zoom

Ever wanted arma style zoom in Tushonka?

No?...

Well after playing Arma I did, so here it is.

## How to use

**Tap right click** - aims down sight like normal

**Hold right click** - zooms in

You can also zoom while aiming down sight.

Thats it, bye.

## Install

Put the `BepInEx` folder into your SPT folder, the one with `SPT.Launcher` in it. To remove
it just delete `BepInEx/plugins/ArmaZoom.dll`.

Made for SPT 4.1.3. Client side only, nothing goes on the server and it doesnt touch your
profile.

## Settings

F12 ingame, or `BepInEx/config/com.zolispt.armazoom.cfg`. You can change the button, how
long you have to hold it before it zooms instead of aiming, and how much it zooms.

Two things it does on purpose:

- while you hold alt or ctrl the button is left alone, because those are for variable
  optics and it would just drop you out of your sights
- in the BTR it does nothing, your gun is pointed at a wall in there anyway

If something is weird turn on "Log what each press did" in the settings, then every press
writes a line in `BepInEx/LogOutput.log` telling you if it was a click or a hold and what
happened to the fov.

## Source

<https://github.com/zolispt/ArmaZoom>

MIT licensed.
