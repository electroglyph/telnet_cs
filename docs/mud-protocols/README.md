# MUD protocol references

## Compression extensions

| Guide | Protocol (option) | Specification |
| --- | --- | --- |
| [MCCP4](../mccp4.md) | MCCP4 — 88 | MCCPX Draft 05 ([online](https://www.last-outpost.com/LO/protocols/mccpx/draft-rahjiii-MCCPX-05.md), [local copy](mccpx.md)) |

The [MCCP4 codec](../../telnet_cs/Protocol/Mccp4Protocol.cs) negotiates
Zstandard or zlib deflate independently for each direction.
The local copy preserves the original Markdown retrieved on 2026-12-12.
The draft states no license and is included for reference only.

## Local reference copies

These specifications describe the wire formats used by the
[MUD codecs](../../telnet_cs/Protocol/MudProtocol.cs),
[MTTS parser](../../telnet_cs/Protocol/MttsProtocol.cs) and
[MCCP2/3 decompressor](../../telnet_cs/IO/MccpDecompressor.cs).
The MCCP reference also describes MCCP1. The library supports MCCP2,
MCCP3 and [MCCP4](../mccp4.md).

> **License: UNKNOWN for every file below, except `zmp.md` (see note).**
> These are third-party documents fetched from the public web. No license
> grant is stated or implied (outside `zmp.md`); all rights remain with
> their respective authors. They are stored here for reference only
> (protocol numbers, byte layouts, examples) — do not copy their text
> into source files or redistribute them under this repo's license.
>
> `zmp.md` states its own license: Creative Commons BY-ND 2.0
> (`http://creativecommons.org/licenses/by-nd/2.0/`), with implementations
> explicitly not derivative works. The UNKNOWN rule still applies to the
> other eight files.

Retrieved 2026-09-11. Converted from the served HTML to Markdown with a
stdlib-only converter (verbatim `<pre>` blocks, tables where regular;
layout/nav markup dropped); each file links its source URL at the top.

| File | Protocol (option) | Source URL |
| --- | --- | --- |
| [mtts.md](mtts.md) | MTTS | <https://tintin.mudhalla.net/protocols/mtts/> |
| [mccp.md](mccp.md) | MCCP1/2/3 — 85/86/87 | <https://tintin.mudhalla.net/protocols/mccp/> |
| [gmcp.md](gmcp.md) | GMCP — 201 | <https://www.gammon.com.au/gmcp> (redirects to `forum/threads/12834.html?id=12834`) |
| [msdp.md](msdp.md) | MSDP — 69 | <https://tintin.mudhalla.net/protocols/msdp/> |
| [mssp.md](mssp.md) | MSSP — 70 | <https://tintin.mudhalla.net/protocols/mssp/> |
| [msp.md](msp.md) | MSP — 90 | <https://www.zuggsoft.com/zmud/msp.htm> |
| [mxp.md](mxp.md) | MXP — 91 | <https://www.zuggsoft.com/zmud/mxp.htm> |
| [zmp.md](zmp.md) | ZMP — 93 | <https://discworld.starturtle.net/external/protocols/zmp.html> |
| [atcp.md](atcp.md) | ATCP — 200 | <https://www.ironrealms.com/rapture/manual/files/FeatATCP-txt.html> |

Aardwolf-102 uses the channel table in telnetlib3's `mud.py`.
See the [Telnet RFCs](../telnet-rfcs/) for standard options.

## Reference formatting

The conversion preserved wire examples and source wording, including
the malformed MUSHclient URL in `mtts.md`. It disambiguated duplicate
headings in `mccp.md` and `msdp.md` and encoded spaces in link fragments.
Cloudflare email links can change on each fetch. Some source URLs differ
only by a trailing slash. Long lines remain where wrapping would change
examples, tables or links.
