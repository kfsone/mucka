Project:      mucka  ("a muddy client")
Intent:       Windows, Android and Mac Catalyst realization of 'Clio' MUD telnet-client (G:/Source/clio-1.8a/...)
Scope:        MUD2 only; full/correct telnet/FES/ansi/color/sound support
Audience:     Me, my wife, my daughter, two friends; releases are public on GitHub, so strangers run it too
Long term:    Nothing is promised beyond the five of us
Status:       Released on GitHub
Platforms:    Windows 11 (first), Android (second), Mac Catalyst (third)
Developers:   AI agents only. Human involvement as Project Lead/Senior Producer only
Team Size:    Reiterating this is an ALL AI translation/port of Clio
Tooling:      .NET SDK per `global.json`

Senior Producer (Oliver "kfsone" Smith) notes:
- 40 years development experience in C, C++, Python, Perl, etc. Negligible past C# experience,
- I really just want Clio to run on Android,
- I have no experience developing MAUI,
- I have no experience developing C# on Github,
- Github is our CI and build platform,
- Agents will need to guide/inform me on the C#, dotnet, MAUI aspects of this implementation,

# Session Capture

Mucka writes every session byte to the `wire` table of `~/.mucka/mucka.db`. One row per record: when,
which direction, and `data`, the server's own bytes as they arrived, uncompressed, with nothing
wrapped around them. `SELECT data FROM wire` prints the line, and a `strings` pass over the file
reads as MUD2 text. The heal, the unwrap and the Logs page's trim may rewrite or remove rows when the
player's needs call for it; a row so changed is a view of the capture and not evidence (CLAUDE.md,
"What counts as evidence"). See `docs/persistence-design.md`.

Captures are committed as `.c1` fixtures under `mudsharp.Tests/Fixtures/Data/`;
`wyvern-poison-death.c1` is replayed by three test projects through the production parser. One
record per line, `{timestamp_ms} {rx|tx|an} {payload}`; the payload is the server's own bytes read as
Latin-1, with a backslash, a CR and an LF escaped because those would split a record. The C1 codes
sit in it raw: `.c1` and `.muckrep` files are the repo's non-ASCII files, with a `binary` rule in
`.gitattributes` and an override in `.editorconfig`, and nothing may reformat them.

```
1787778044300 rx <a3><9b><ff><ff>The wyvern is staring at you ferociously.<ff><ff>\r<00>\r\n...
```

A replay (`.muckrep`) has the same line shape and is played by the client itself, from a
`replay:<name>` host, with no server: see `docs/replay.md`.

# Mapping

DECISION No map. Rejected: a live map, which pulls the player off the scroll, and reviving the
removed capture layer, map graph and `$map` window; a map, if wanted, is rebuilt from the wire log.

FACT MUD2's world is a directed labeled multigraph of named places, not a grid.
