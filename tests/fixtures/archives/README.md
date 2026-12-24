# Synthetic archives (ADR 0072 addendum 1)

Test fixtures for the 7z and RAR readers. Everything in them is synthetic: two-line CSVs, a one-field JSON, repeated text, zeros and three-line
fake PDFs. Nothing comes from a real customer, partner or bank.

## 7z files

Made once on 2026-12-24 with 7-Zip 22.01 (x64) from these source files:

- `a.csv`: `id,amount` and two rows
- `in/b.json`: `{"invoice":{"number":"INV-7"}}`
- `c.txt`: "synthetic text " 200 times
- `a.pdf` and `in/b.pdf`: three-line fake PDFs
- `zeros.csv` and `junk/.DS_Store`: 2 MiB of zeros each
- `empty/sub`: an empty folder

| File | Command (`7z a -t7z …`) | Used for |
|---|---|---|
| `stored.7z` | `-m0=Copy stored.7z a.csv in/b.json` | the stored method, folders flattened |
| `lzma2-solid.7z` | `-m0=LZMA2 -ms=on lzma2-solid.7z a.csv in/b.json c.txt` | a solid archive |
| `ppmd.7z` | `-m0=PPMd -ms=off ppmd.7z a.csv in/b.json` | PPMd |
| `bzip2.7z` | `-m0=BZip2 bzip2.7z a.csv in/b.json` | BZip2 |
| `deflate.7z` | `-m0=Deflate deflate.7z a.csv in/b.json` | Deflate |
| `encrypted-files.7z` | `-psynthetic -mhe=off encrypted-files.7z a.csv` | an encrypted file (names readable) |
| `encrypted-names.7z` | `-psynthetic -mhe=on encrypted-names.7z a.csv` | encrypted names |
| `folders-only.7z` | `folders-only.7z empty` | no files, only folders |
| `zeros.7z` | `-m0=LZMA2 zeros.7z zeros.csv` | a small bomb: 2 MiB from about 500 bytes |
| `solid-junk.7z` | `-m0=LZMA2 -ms=on solid-junk.7z junk/.DS_Store a.csv` | junk in a solid block still counts against the total |
| `invoices.7z` | `-m0=LZMA2 invoices.7z a.pdf in/b.pdf` | the input tests |

The password `synthetic` is only for making the encrypted fixtures. Verso never sends a password.

## RAR files

Verso can't make RAR files: SharpCompress only reads them, and RARLAB's `rar` tool is licensed. `RarBuilder.cs` writes small stored (uncompressed)
RAR 4 and RAR 5 archives in memory from the published format descriptions. Flags let a test mark a file encrypted or split across volumes, and an
archive as a volume or with encrypted headers. It is linked into both test projects.

Compressed RAR files, and archives written by WinRAR itself, are not covered.
