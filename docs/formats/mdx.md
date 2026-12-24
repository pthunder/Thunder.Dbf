# dBASE IV .MDX index format

```
          [ root ]                 ProjectThunder :: Thunder.Dbf
          /   |   \                One file, up to 47 B-trees ("tags"),
     [leaf] [leaf] [leaf]          all little-endian, all in 512-byte pages.
```

Worked out from the Xbase64 4.1.11 source (`src/core/xbixmdx.cpp`, `xbbcd.cpp`, `xbdate.cpp`) and checked byte by byte against the 20 real MDX files SIMATIC Manager wrote in `tests/fixtures/siemens-step7`.

## Units

- A **page** is 512 bytes. Every pointer in the file is a page number: byte offset = page × 512.
- A **block** (one B-tree node) is `block size` bytes, header bytes 22-23. That equals block factor (bytes 20-21) × 512. Every Siemens file uses 1024.

## File header (page 0)

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | version, 0x02 |
| 1-3 | 3 | created: YY (year − 1900), MM, DD |
| 4 | 16 | table base name, upper case, NUL padded |
| 20 | 2 | block factor, in 512-byte pages |
| 22 | 2 | block size in bytes |
| 24 | 1 | production index flag (1 = opened automatically with the table) |
| 25 | 1 | tag table slots (0x30 = 48) |
| 26 | 1 | tag entry length (32) |
| 28 | 2 | tags in use |
| 32 | 4 | file size in pages |
| 36 | 4 | first free page (0 = none); free blocks chain through their bytes 4-7 |
| 44-46 | 3 | last update: YY MM DD |

Pages 0-3 (2,048 bytes) hold the header and tag table.

## Tag table (starts at byte 544)

Entry *i* is at 544 + 32*i*:

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | tag header page |
| 4 | 11 | tag name, NUL padded |
| 15 | 1 | key format (0x10) |
| 16-18 | 3 | left, right and parent thread: a binary search tree over tag names (1-based, 0 = none); readers can ignore it |
| 19 | 1 | 0x02 |
| 20 | 1 | key type: `C`, `N` or `D` |

### Dropping a tag

dBASE finds a tag by name through the left, right and parent slots of each entry (bytes 16 to 18, 1-based, 0 for none), from the anchor at byte 17 of the reserved slot before the table: a binary search tree, never a scan of the slots. Thunder.Dbf's `DropIndexTag` keeps it whole at every write:

1. A before-image of the first 2,048 bytes (header and tag table) and their SHA-256, written beside the index as `NAME.MDX.droptag.tmp`, forced to disk, then renamed `NAME.MDX.droptag`, so an image under that name is always whole.
2. The anchor's slot and the kept entries, moved down over the dropped one with their tree links rebuilt over the tags that remain, in one write. The count still includes the last slot, which keeps its old contents.
3. The smaller count.
4. The slot past it, cleared.
5. The before-image, deleted.

A process killed between any two leaves a tree that finds every tag still counted. A power cut can tear write 2, which spans several sectors with 16 or more tags; the before-image is what puts that right. A writable exclusive open that finds it checks its hash and the tag count it records, writes it back over the header (the tag isn't dropped after all) and deletes it; an image that fails the check is refused with `IndexDamaged`, never written back, and a `.tmp` (never renamed into place, so never relied on) is deleted. Until the image is gone, Thunder.Dbf doesn't use the index: `MdxIndex.Open` (and so `OpenProductionIndex`) and a shared writable open refuse with `IncompleteTransaction`, and so does every index read and every write through the table whose drop failed partway (an image it couldn't delete, or a rename that published the image but reported failing), since writing there would keep only the tags the half-done drop left; reading its records (`Read`, `ReadAll`) goes on working. dBASE and other programs don't know the image, and read the tag table as it is. The dropped tag's blocks are left unused.

## Tag header (one block at the tag header page)

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | root node page |
| 8 | 1 | key format: 0x08 = descending, 0x40 = unique |
| 9 | 1 | key type |
| 12 | 2 | key length (C: expression width, N: 12, D: 8) |
| 14 | 2 | max keys per node = (block size − 12) / item length |
| 18 | 2 | item length = key length + 4, rounded up to a multiple of 4 |
| 20 | 1 | change counter, see below |
| 23 | 1 | unique flag (nonzero; Siemens writes 0x40) |
| 24 | ≤221 | key expression, ASCII, NUL terminated |
| 245 | 1 | 1 when there's a FOR expression |
| 246 | 1 | 1 when the tag has keys |
| 762 | ≤220 | FOR expression, NUL terminated |

**The change counter** goes up by 1 for each key added to or removed from the tag, and wraps at 256 (measured with Jet 4.0: an `UPDATE` of an indexed field moves it by 2, and 3,000 inserts leave 184, which is 3,000 mod 256). Jet's readers appear to keep the index pages they've read until it moves; beside a writer that left it alone, they crashed. Thunder.Dbf moves it after the pages it speaks for are written, and before it wipes any page the change emptied. Where the count would come back to the same value (a multiple of 256 changes to one tag in one `AppendRange`, one of its commits or a deferred batch, a rebuild or a pack), it moves it once more.

## Nodes

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | key count *n* |
| 4 | 4 | ignore (free-list link when the node is free) |
| 8 | ... | items: 4-byte pointer + key bytes, padded to item length |

- **Leaf vs interior:** read the uint32 at 8 + *n* × item length. Zero means leaf.
- **Leaves:** each pointer is a 1-based record number.
- **Interior nodes:** *n* keys and *n* + 1 pointers, each a child page. Key *i* is the last key in child *i*'s subtree.
- No sibling links: walking in order needs a parent stack.
- Duplicate keys are **not** guaranteed to be in record-number order (Siemens files aren't).

## Keys

- **Character:** the expression result, space padded. Compared byte by byte; a seek compares only the search key's length.
- **Date:** IEEE double, little endian, holding a Julian day number (0001-01-01 = 1,721,426).
- **Numeric:** 12 bytes, value = ±0.*d1d2d3…* × 10^*E*:
  - byte 0 = 52 + *E*
  - byte 1 = sign (bit 7) | digit count << 2 | 0x01
  - bytes 2-11 = up to 20 BCD digits, first digit in the high nibble
  - Zero is `34 01 00 …`.
  - Examples: 1 → `35 05 10`, 13 → `36 09 13`, 15940 → `39 11 15 94`.
  - Compare by decoded value: Xbase64's byte compare sorts zero wrongly.
  - **The digit count depends on the writer:**
    - dBASE's engine (SIMATIC's files) counts significant digits. 15940 counts 4 and 100 counts 1.
    - Jet counts 10 for every whole number, whatever the field. Anything else counts its significant digits (10 at most): 3.25 counts 3 and 0.5 counts 1. Zero counts 0. Measured on Windows for N(5,0), N(10,2), N(12,0) and N(20,5).
    - Xbase64, and Thunder.Dbf 0.4.0 and earlier, count the digits printed. 15940 counts 5.
  - **Jet compares the bytes** when it steps from one match to the next. If a key with the same value but a different count follows a deleted one, Jet can't find that live record (`WHERE ID = 95` returns nothing).
  - **So Thunder.Dbf follows the tag's writer:**
    - It reads the whole-number keys in the tag's first and last leaf.
    - A count of 10 on a number with fewer significant digits means Jet. A whole number with trailing zeros counted by its significant digits (15940 as 4) means dBASE.
    - A tag that shows neither uses Jet's rule. That covers a new tag, one holding only small whole numbers, and one Thunder.Dbf 0.4.0 wrote. Jet is the reader known to compare bytes.
    - A rebuild uses the same rule, so it also repairs keys that earlier versions left in a Jet tag.
- **Interior keys equal their child's last key.** dBASE and Jet keep them that way, and Jet goes down by them without moving on to the next leaf:
  - When a leaf's last key goes, Thunder.Dbf lowers the keys above it.
  - A new key equal to an interior key goes into the child that key covers, unless the next child already starts with that key (equal keys stay in record order).