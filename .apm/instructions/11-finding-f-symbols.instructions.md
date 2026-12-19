---
description: "Finding F# symbols"
applyTo: "**"
---

## Finding F# symbols

Never search for a bare name. F# reuses one identifier for a type, its module, a union case and
record fields. Search for the declaration form, then scope to the owning file:

```
rg '^\s*(type|module|let|and)\s+Foo\b'
```

Each `.fsproj` lists `<Compile Include>` in order, and a symbol is declared in its file or an
earlier one. Text search cannot find an inferred type. Follow the right-hand side to its
declaration, or write the type you expect and let `check` tell you.
