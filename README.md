# ac2swf

Converts the `.ac` files found in the Switch build of Brawlhalla back into `.swf` files that open in
FFDec, Flash, etc. No dependencies besides the .NET 10 SDK.

    dotnet build -c Release
    bin\Release\net10.0\ac2swf.exe <file.ac | folder> [-o out_folder] [--fonts folder] [-v]

Pointing it at the whole `romfs` converts everything and keeps the folder layout. If you convert a file outside
of the romfs, pass `--fonts <romfs>\fonts`, because `.ac` files only store font names.

## What you get back

Shapes, solid/gradient fills, sprites, frame labels, instance names, matrices, colour transforms, masks,
text fields, fonts, linked class names, and the colour-swap palettes (`this.a = [...]`).

Character ids are the original ones, so they usually line up with the PC file of the same game version.

## What the .ac no longer contains

These were thrown away when Brawlhalla's tools made the `.ac`, so no converter can restore them:

- strokes (only width/colour remain, no geometry), use `-v` to see which files are affected
- filters (glow, drop shadow, ...) and blend modes
- bitmaps, morph shapes and static text
- ActionScript, apart from the palettes
- letter spacing, kerning and mixed formatting inside one text field
- stage size, frame rate and background colour (1280x720, 24 fps and grey are used)

Skeleton animations (`a__Animation...`) are in `anims/*.anm`, not in the `.ac`. The PC files work the same way.
Those symbols are still listed, pointing at an undefined id, exactly as in the PC `.swf`.

The palette order can differ from the PC file, and entries for semi-transparent colours are not preserved.

See [FORMAT.md](FORMAT.md) for the file format.
