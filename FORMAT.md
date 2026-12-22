# The .ac format

A little-endian dump of C++ arrays. Everything is packed back to back with no alignment between sections.
Structs still contain stale pointers and `CD` filler (uninitialised memory); both are meaningless.

    u32 count[25]      number of elements in each section below, then the number of symbols
    section 0..23
    symbols            { u64 length; char name[length]; u16 characterId }

| # | Section | Size | Contents |
|---|---|---|---|
| 0 | Characters | 4 | indexed by id. u8 type (0 none, 1 sprite, 2 text, 3 font, 4 shape), +2 u16 index into that section |
| 1 | Shapes | 14 | +2 first fill, +4 first line, +6 first path, +8 fill count, +10 line count, +12 path count (u16) |
| 2 | Texts | 64 | +16 string, +32 u16 rect, +34 RGBA, +38 u16 id, +40 u16 font id, +42 u16 height, +44 u16 max length, +46 left, right, indent, leading (u16), +54 u8 align, +55 the two DefineEditText flag bytes, bit-reversed |
| 3 | Sprites | 72 | +2 u16 id, +4 u16 frames, +40 u32 label count, +56 u16 palette count, +60 u32 first display list, +64 u16 first frame offset, +66 u16 first placement, +68 u16 first label, +70 u16 first palette entry |
| 4 | Fonts | 24 | +2 u16 id, +16 string |
| 5 | Focal gradients | 32 | as Gradients, +24 f64 focal point |
| 6 | Gradients | 24 | u8 spread, u8 interpolation, u8 stop count, +16 u16 first stop |
| 7 | Matrices | 48 | f64 scaleX, scaleY, skew0, skew1, x, y (twips) |
| 8 | Fills | 48 | +0 u16 matrix, +2 u16 gradient, +4 u16 focal gradient, +40 RGBA, +44 u8 SWF fill type |
| 9 | Lines | 24 | u16 width, RGBA. The stroked geometry itself is not stored |
| 10 | Rects | 16 | i32 xMin, xMax, yMin, yMax |
| 11 | Placements | 48 | +8 string (name), +33 u8 has colour transform, +34 u16 matrix, +36 u16 colour transform, +38 u16 depth, +40 u16 character id, +42 u16 clip depth, +44 u16 frame the instance was created on |
| 12 | Labels | 24 | u32 frame (1-based), +16 string |
| 13 | Colour transforms | 36 | +4 i32 multiply RGBA (256 = 1.0), i32 add RGBA |
| 14 | Gradient stops | 5 | u8 ratio, RGBA |
| 15 | Path bits | 1 | see below |
| 16 | Path operands | 1 | see below |
| 17 | Contour lengths | 2 | u16 commands in the contour, including the initial move |
| 18 | Display lists | 2 | see below |
| 19 | Palettes | 4 | u32 0x00RRGGBB, one per fill |
| 20 | Frame offsets | 4 | u32, absolute index into Display lists |
| 21 | Paths | 20 | u32 byte offset into 15, u32 byte offset into 16, u32 first contour, u32 fill (1-based, within the shape), u16 contour count |
| 22 | Strings | 1 | referenced as { u16 offset, u16 length } |
| 23 | Unknown | 2 | list of character ids, present in 22 files. Not needed for conversion |

## Paths

Each path is the complete outline of one fill. Later paths draw on top. Commands are read from an LSB-first bit
stream (section 15) and their operands from a byte stream (section 16):

    command = code(x) code(y) curve:1 [ wide:1 x 4, if curve ]
    code    = 0    i8 delta
              10   i16 delta
              110  unchanged, no operand
              111  absolute i32 (the delta did not fit an i16)
    operands: end x, end y, then for curves c1x c1y c2x c2y as f32 (wide) or i16, absolute

The first command of a contour is the move. Curves are SWF quadratics raised to cubics, so the original control
point is exactly `q = (3 * c1 - start) / 2`.

## Display lists

Every sprite has `frames + 1` entries (entry 0 is the empty state before frame 1): first that many u16 counts, then
the lists themselves. A list holds every placement visible on that frame, relative to the sprite's first placement.
Same character + same creation frame at a depth means the instance was moved, otherwise it was replaced.
