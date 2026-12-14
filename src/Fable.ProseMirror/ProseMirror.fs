namespace Fable.ProseMirror

open Fable.Core
open Fable.Core.JsInterop
open Fable.BrowserExtras
open Yjs

/// Fable bindings for the focused ProseMirror + y-prosemirror surface the rich-text editor
/// uses. Pure `[<Import>]`/`[<Emit>]` interop — the platform boundary, not authored JS (repo
/// invariant, master #7). Hand-written for the small used surface rather than full ts2fable
/// generation (the `Fable.Yjs` precedent, scaled down). Opaque PM values we only pass around
/// are `obj`; only the members actually called are typed.
///
/// Its own project, beside `Fable.Yjs` and `Fable.BrowserExtras` rather than inside the app
/// that uses it, because that is what it IS: bindings to somebody else's library. It lived in
/// `Yession.App` only because that is where the editor was written, and a reader of that
/// project met forty-four macros before reaching a line of this repository's own code.
///
/// TipTap was rejected here: its value is JS-side ergonomics that F# does not collect, it drags
/// a heavier dependency tree, and its own mount lifecycle would be a second thing fighting Lit
/// for the editor's DOM. Raw ProseMirror is the smaller surface and the one `y-prosemirror` is
/// written against.
module ProseMirror =

    type Node = Headless.Node
    type Plugin = obj
    type Schema = Headless.Schema
    type NodeType = obj

    /// A mark's type in the schema (`strong`, `em`, `code`, `link`, …).
    type [<AllowNullLiteral>] MarkType =
        abstract name : string

    /// A mark's attributes: a link's `href`, and nothing on any other mark.
    [<AllowNullLiteral>]
    type MarkAttrs =
        abstract href : string option

    /// A mark applied to a text run, as a parsed node carries it.
    type [<AllowNullLiteral>] Mark =
        abstract ``type`` : MarkType
        abstract attrs : MarkAttrs

    type Command = obj
    type InputRule = obj

    /// A ProseMirror transaction. Members are chainable (each returns the mutated `this`).
    type [<AllowNullLiteral>] Transaction =
        abstract delete : int * int -> Transaction
        abstract addMark : int * int * Mark -> Transaction
        abstract removeStoredMark : MarkType -> Transaction
        abstract replaceSelectionWith : Node * bool -> Transaction
        /// Replace `from..to` with plain text, keeping the marks there.
        abstract insertText : string * int * int -> Transaction
        abstract insert : int * Node -> Transaction
        abstract setSelection : obj -> Transaction

    type [<AllowNullLiteral>] EditorState =
        abstract tr : Transaction

    /// A position's box in viewport coordinates, as `coordsAtPos` answers it.
    type [<AllowNullLiteral>] Coords =
        abstract left : float
        abstract right : float
        abstract top : float
        abstract bottom : float

    type [<AllowNullLiteral>] EditorView =
        abstract state : EditorState
        abstract dispatch : Transaction -> unit
        abstract destroy : unit -> unit
        /// The editable element ProseMirror renders into, inside the mount host.
        abstract dom : Browser.Types.HTMLElement
        abstract coordsAtPos : int -> Coords

    /// The props an `EditorView` is constructed with — the ones this repository sets. Build
    /// with `jsOptions<EditorProps>`, so a prop nobody assigned is absent and ProseMirror's
    /// own default stands.
    type [<AllowNullLiteral>] EditorProps =
        abstract state : EditorState with get, set
        /// Asked with the current state; `false` renders without an edit surface.
        abstract editable : System.Func<EditorState, bool> with get, set
        /// `true` when the paste was handled and ProseMirror's own handling must not run.
        abstract handlePaste : System.Func<EditorView, Browser.Types.ClipboardEvent, bool> with get, set
        /// Called in place of ProseMirror's scroll-to-caret after a transaction that asked for
        /// one; `true` when it was handled and the default walk must not run.
        abstract handleScrollToSelection : System.Func<EditorView, bool> with get, set

    // --- prosemirror-markdown: the schema + parser/serializer (markdown round-trip) --------

    type MarkdownParser = Headless.MarkdownParser

    let schema : Schema = Headless.schema

    /// markdown-it refuses a link by SCHEME before anything sees it: `javascript:`,
    /// `vbscript:`, `data:` and `file:` never become links at all — they stay literal text.
    /// Three of those are refused because a page that followed one would run somebody else's
    /// script. `file:` is refused because on the open web it names the reader's own disk.
    ///
    /// Here it does not. `file:///` is how this product spells a reference to something the
    /// SESSION holds, and a renderer decides what one means: a path it recognises draws as a
    /// reference, and a path it does not is refused there and shown as words (`RichText`). So
    /// the scheme is admitted to the parse and nothing else is — the other three stay refused,
    /// and no `file:` URL becomes an href to a disk on the way through.
    ///
    /// Applied to the parser rather than at a call site because every parse wants the same
    /// answer: the composer that accepts a pasted body and the timeline that renders one have
    /// to agree, or a link survives being typed and vanishes being read.
    [<Emit("(function (p) { const inner = p.tokenizer.validateLink.bind(p.tokenizer); p.tokenizer.validateLink = url => inner(url) || /^file:\\/\\/\\//i.test(url.trim()); return p })($0)")>]
    let private admittingContentLinks (parser: MarkdownParser) : MarkdownParser = jsNative

    let mdParser : MarkdownParser = admittingContentLinks Headless.defaultMarkdownParser

    /// `schema.nodes[name]` / `schema.marks[name]`: the type under that name, and nothing when
    /// the schema declares none — which the option says, where a JS truthiness test used to be
    /// asked of the result afterwards.
    [<Emit("$0.nodes[$1]")>]
    let nodeType (s: Schema) (name: string) : NodeType option = jsNative
    [<Emit("$0.marks[$1]")>]
    let markType (s: Schema) (name: string) : MarkType option = jsNative
    [<Emit("$0.create()")>]
    let markCreate (m: MarkType) : Mark = jsNative
    /// A fresh JS RegExp from a pattern string (input-rule triggers).
    [<Emit("new RegExp($0)")>]
    let regex (pattern: string) : obj = jsNative

    // --- Structural read of a parsed document (read-only markdown rendering) ----------------
    // A `Node` parsed by `mdParser` is pure data — no DOM — so this walk runs identically on
    // Node (SSR) and in the browser. Only the members the timeline renderer reads are typed.

    /// The node's type name (`paragraph`, `heading`, `bullet_list`, `text`, …).
    [<Emit("$0.type.name")>]
    let nodeTypeName (node: Node) : string = jsNative
    [<Emit("$0.childCount")>]
    let nodeChildCount (node: Node) : int = jsNative
    [<Emit("$0.child($1)")>]
    let nodeChild (node: Node) (index: int) : Node = jsNative
    [<Emit("$0.isText")>]
    let nodeIsText (node: Node) : bool = jsNative
    /// A text node's literal text (empty for non-text nodes).
    [<Emit("$0.text || ''")>]
    let nodeText (node: Node) : string = jsNative
    /// The concatenated text of a node's descendants (code blocks, fallbacks).
    [<Emit("$0.textContent")>]
    let nodeTextContent (node: Node) : string = jsNative
    /// A text node's marks (`em`/`strong`/`code`/`link`), innermost-last.
    [<Emit("$0.marks")>]
    let nodeMarks (node: Node) : Mark[] = jsNative
    /// The attributes the markdown schema puts on a node — a heading's `level`, an ordered
    /// list's `order`, a table cell's `align` — each an option because a node of another type
    /// carries neither.
    [<AllowNullLiteral>]
    type NodeAttrs =
        abstract level : int option
        abstract order : int option
        abstract align : string option

    /// A node's attributes as they stand, undefaulted. The two readers below answer what a
    /// RENDERER wants — a level, a start number, each with the schema's fallback already
    /// folded in — and that is the wrong question for a predicate, which has to be able to
    /// tell an absent attribute from a present one that happens to equal the default.
    [<Emit("$0.attrs")>]
    let nodeAttrs (node: Node) : NodeAttrs = jsNative

    /// A heading's level (1–6), defaulting to 1. This used to be `level || 1`, and the one
    /// case that operator folds in is kept on purpose: a heading whose level is 0 is not a
    /// heading at level 0, and never was.
    let headingLevel (node: Node) : int =
        match (nodeAttrs node).level with
        | Some level when level > 0 -> level
        | _ -> 1
    /// An ordered list's first number, defaulting to 1 — `order || 1`, spelled out the same way.
    let listStart (node: Node) : int =
        match (nodeAttrs node).order with
        | Some order when order > 0 -> order
        | _ -> 1

    /// The WRITE half of those two readers: the attribute object handed back for a node about
    /// to be created, which is what an input rule's `getAttrs` returns. It sits beside them
    /// because it is the same story — a heading wears a level and an ordered list a start
    /// number — and a constructor that drifted from its reader would be caught by neither.
    ///
    /// Each carries only the attribute its own node type declares. ProseMirror ignores a key
    /// the type never asked for, so a shared `{ level, order }` would build and would say, of
    /// every heading, that it is also a list starting somewhere.
    [<RequireQualifiedAccess>]
    module NodeAttrs =

        let heading (level: int) : NodeAttrs = unbox (createObj [ "level" ==> level ])
        let orderedList (order: int) : NodeAttrs = unbox (createObj [ "order" ==> order ])
        /// A code block's info string — the language a fence names, `""` for none.
        let codeBlock (language: string) : NodeAttrs = unbox (createObj [ "params" ==> language ])
        let tableCell (align: string option) : NodeAttrs =
            unbox (createObj [ "align" ==> (align |> Option.map box |> Option.defaultValue null) ])

    // --- GFM tables (read-only): the timeline's OWN schema + parser, never the editor's -----
    // `mdParser`/`schema` above are what the composer edits with, and their commonmark
    // tokenizer excludes GFM's `table` rule on purpose: editing a table needs
    // `prosemirror-tables`' cell-selection machinery, which nothing here has. The timeline only
    // READS Markdown (`RichText.render`), so it gets its own schema — the same nodes/marks,
    // with `table`/`table_row`/`table_header`/`table_cell` appended — and its own tokenizer
    // (commonmark plus `table` re-enabled), never sharing either with the composer: a body
    // pasted or typed there still cannot hold a table, because nothing there knows how to edit
    // one, while a table an agent writes still renders in the timeline that only reads it.

    [<Import("Schema", "prosemirror-model")>]
    let private schemaClass : obj = jsNative

    /// `base.spec.nodes.append({...})`: prosemirror-model's own way to extend a schema's node
    /// set without re-declaring the nodes it already has.
    [<Emit("(function (Cls, b) { return new Cls({ nodes: b.spec.nodes.append({ \
        table: { content: 'table_row+', group: 'block', isolating: true }, \
        table_row: { content: '(table_header | table_cell)+' }, \
        table_header: { content: 'inline*', attrs: { align: { default: null } } }, \
        table_cell: { content: 'inline*', attrs: { align: { default: null } } } \
    }), marks: b.spec.marks }) })($0, $1)")>]
    let private appendTableNodes (cls: obj) (baseSchema: Schema) : Schema = jsNative

    let private tableSchema : Schema = appendTableNodes schemaClass schema

    /// `markdown-it`'s `exports` map points both Node and esbuild at the same `dist/markdown-it.mjs`,
    /// which has a real `export default` — unlike `@xterm/headless` (`Fable.Xterm`), where the
    /// two platforms resolve different files and `ImportDefault` only works because one of them
    /// is a CJS interop default. No such caveat here.
    [<ImportDefault("markdown-it")>]
    let private markdownItClass : obj = jsNative

    /// The same `file:///` admission `admittingContentLinks` patches onto `mdParser`'s
    /// tokenizer above, applied here to a tokenizer directly — a fresh instance has none of it,
    /// and without it a `file:///artifacts/…` reference inside a table cell would fail
    /// validation and read as plain text instead of the chip `RichText` draws it as elsewhere.
    [<Emit("(function (t) { const inner = t.validateLink.bind(t); t.validateLink = url => inner(url) || /^file:\\/\\/\\//i.test(url.trim()); return t })($0)")>]
    let private admittingContentLinksOnTokenizer (tokenizer: obj) : obj = jsNative

    /// A FRESH tokenizer, never `mdParser`'s own: enabling `table` on the shared one would
    /// hand the composer's paste path a `table_open` token its schema has no node for.
    [<Emit("new ($0)('commonmark', { html: false }).enable('table')")>]
    let private newTableTokenizerRaw (cls: obj) : obj = jsNative

    let private newTableTokenizer (cls: obj) : obj = admittingContentLinksOnTokenizer (newTableTokenizerRaw cls)

    [<Emit("$0.tokens")>]
    let private parserTokens (p: MarkdownParser) : obj = jsNative

    [<Emit("Object.assign({}, $0, $1)")>]
    let private mergedTokens (baseTokens: obj) (extra: obj) : obj = jsNative

    /// The raw `style` markdown-it's table rule puts on an aligned column's `th`/`td` tokens
    /// (`text-align:left|center|right`), or `""` for a plain `---` column.
    [<Emit("$0.attrGet('style') || ''")>]
    let private cellStyleAttr (tok: obj) : string = jsNative

    /// A cell's alignment, read off that style — decided here in F# rather than in the token
    /// config below, which stays wiring: assembling somebody else's library, not reading one.
    let private cellAlign (tok: obj) : string option =
        let style = cellStyleAttr tok
        if style.Contains "right" then Some "right"
        elif style.Contains "center" then Some "center"
        elif style.Contains "left" then Some "left"
        else None

    let private cellAttrs : System.Func<obj, obj[], int, NodeAttrs> =
        System.Func<obj, obj[], int, NodeAttrs>(fun tok _ _ -> NodeAttrs.tableCell (cellAlign tok))

    [<Import("MarkdownParser", "prosemirror-markdown")>]
    let private markdownParserClass : obj = jsNative

    [<Emit("new ($0)($1, $2, $3)")>]
    let private newMarkdownParser (cls: obj) (schema: Schema) (tokenizer: obj) (tokens: obj) : MarkdownParser = jsNative

    /// `thead`/`tbody` are pure grouping GFM adds around the header/body rows — the schema
    /// above has no node for either, so both tokens are ignored and their rows land straight
    /// in the table's own content, matching `table: "table_row+"`.
    let private tableTokens : obj =
        mergedTokens (parserTokens mdParser) (createObj [
            "table" ==> createObj [ "block" ==> "table" ]
            "thead" ==> createObj [ "ignore" ==> true ]
            "tbody" ==> createObj [ "ignore" ==> true ]
            "tr" ==> createObj [ "block" ==> "table_row" ]
            "th" ==> createObj [ "block" ==> "table_header"; "getAttrs" ==> cellAttrs ]
            "td" ==> createObj [ "block" ==> "table_cell"; "getAttrs" ==> cellAttrs ]
        ])

    /// The timeline's parser: the same Markdown dialect `mdParser` reads, extended with GFM
    /// tables.
    let tableMdParser : MarkdownParser = newMarkdownParser markdownParserClass tableSchema (newTableTokenizer markdownItClass) tableTokens

    // --- A schema whose nodes and marks draw with classes ----------------------------------
    // The markdown schema's `toDOM` draws bare tags (`<blockquote>`, `<pre>`, `<ul>`), and the
    // CSS reset strips every default they had, so a block typed in an editor over that schema
    // is the right node drawn as plain text. A caller that styles with classes gets a copy of a
    // schema whose `toDOM` puts its classes on the outermost element — the same nodes and marks
    // by name, so a fragment, the serializer and y-prosemirror read it exactly as the original.

    [<Emit("Array.isArray($0)")>]
    let private isJsArray (value: obj) : bool = jsNative
    /// Whether a `toDOM` output's second slot is its attributes, rather than a child (an array,
    /// a DOM node) or the content hole (`0`).
    [<Emit("(function (v) { return typeof v === 'object' && v !== null && !Array.isArray(v) && !('nodeType' in v); })($0)")>]
    let private isDomAttrs (value: obj) : bool = jsNative
    [<Emit("Object.assign({}, $0, { class: $1 })")>]
    let private withClassAttr (attrs: obj) (cls: string) : obj = jsNative

    /// A `toDOM` output (`[tag, attrs?, ...children]`) with `cls` on its outermost element.
    let private classed (cls: string option) (out: obj) : obj =
        match cls with
        | Some cls when isJsArray out ->
            let parts : obj[] = unbox out
            if parts.Length > 1 && isDomAttrs parts.[1] then
                Array.append [| parts.[0]; withClassAttr parts.[1] cls |] parts.[2..]
            else
                Array.append [| parts.[0]; withClassAttr null cls |] parts.[1..]
        | _ -> out

    [<Emit("$0.spec.nodes")>]
    let private specNodes (s: Schema) : obj = jsNative
    [<Emit("$0.spec.marks")>]
    let private specMarks (s: Schema) : obj = jsNative
    /// `OrderedMap.forEach`, which hands over each name and its spec.
    [<Emit("$0.forEach($1)")>]
    let private specsForEach (specs: obj) (visit: System.Func<string, obj, unit>) : unit = jsNative
    [<Emit("$0.update($1, $2)")>]
    let private specsUpdate (specs: obj) (name: string) (spec: obj) : obj = jsNative
    /// A spec's `toDOM`: a node's is called with the node, a mark's with the mark and whether
    /// it is inline. Nodes that never draw (`doc`, `text`) have none.
    [<Emit("$0.toDOM")>]
    let private specToDom (spec: obj) : System.Func<obj, obj, obj> option = jsNative
    [<Emit("Object.assign({}, $0, { toDOM: $1 })")>]
    let private specWithToDom (spec: obj) (toDom: System.Func<obj, obj, obj>) : obj = jsNative
    [<Emit("new ($0)({ nodes: $1, marks: $2 })")>]
    let private newSchema (cls: obj) (nodes: obj) (marks: obj) : Schema = jsNative

    let private classedSpecs (specs: obj) (classOf: obj -> string option) : obj =
        let out = ref specs
        specsForEach specs (System.Func<string, obj, unit>(fun name spec ->
            specToDom spec
            |> Option.iter (fun draw ->
                let drawClassed = System.Func<obj, obj, obj>(fun value inline' -> classed (classOf value) (draw.Invoke (value, inline')))
                out.Value <- specsUpdate out.Value name (specWithToDom spec drawClassed))))
        out.Value

    /// `baseSchema` again, with each node drawn wearing `nodeClass node` and each mark
    /// `markClass mark`, where they answer one.
    let classedSchema (baseSchema: Schema) (nodeClass: Node -> string option) (markClass: Mark -> string option) : Schema =
        newSchema
            schemaClass
            (classedSpecs (specNodes baseSchema) (unbox >> nodeClass))
            (classedSpecs (specMarks baseSchema) (unbox >> markClass))

    [<Emit("$0.tokenizer")>]
    let private parserTokenizer (p: MarkdownParser) : obj = jsNative

    /// `mdParser`'s dialect — its tokenizer, `file:///` admission and all — building nodes of
    /// `s`. A document is only ever inserted into a state over its own schema, so an editor
    /// over a `classedSchema` parses its pastes with this.
    let mdParserFor (s: Schema) : MarkdownParser =
        newMarkdownParser markdownParserClass s (parserTokenizer mdParser) (parserTokens mdParser)

    // --- prosemirror-state / -view ---------------------------------------------------------

    /// What `EditorState.create` is handed — the fields this repository sets. Built by
    /// `createState`, which is the only thing that needs its shape.
    type [<AllowNullLiteral>] EditorStateConfig =
        abstract schema : Schema with get, set
        abstract plugins : Plugin[] with get, set

    [<Import("EditorState", "prosemirror-state")>]
    let private editorStateClass : obj = jsNative
    [<Emit("$0.create($1)")>]
    let private stateCreate (cls: obj) (config: EditorStateConfig) : EditorState = jsNative
    /// A fresh state over `schema`, running `plugins` in order.
    let createState (schema: Schema) (plugins: Plugin[]) : EditorState =
        stateCreate editorStateClass (jsOptions<EditorStateConfig> (fun config ->
            config.schema <- schema
            config.plugins <- plugins))

    [<Import("EditorView", "prosemirror-view")>]
    let private editorViewClass : obj = jsNative
    [<Emit("new ($0)($1, $2)")>]
    let private viewNew (cls: obj) (host: Browser.Types.Element) (props: EditorProps) : EditorView = jsNative
    /// An editor view rendered inside `host`.
    let createView (host: Browser.Types.Element) (props: EditorProps) : EditorView = viewNew editorViewClass host props

    // --- prosemirror-keymap / -commands ----------------------------------------------------

    /// A key as prosemirror-keymap names it. Only the keys this repository binds are cases;
    /// a printable one is its own character, written as it appears UNSHIFTED (`'z'`, `'['`),
    /// because Shift is a modifier on the chord and not a different key.
    [<RequireQualifiedAccess>]
    type Key =
        | Char of char
        | Enter
        | Tab
        | Backspace

    /// The modifiers held with a key. `Mod` is Cmd on macOS and Ctrl everywhere else — the
    /// platform's own "command" modifier, which prosemirror-keymap resolves at keydown.
    [<RequireQualifiedAccess>]
    type Modifiers =
        | None
        | Mod
        | Shift
        | ModShift
        /// Alt, which macOS labels Option.
        | Alt

    /// A keystroke a command is bound to: a key and what is held with it.
    type Chord = Chord of Modifiers * Key

    [<RequireQualifiedAccess>]
    module Chord =

        let plain (key: Key) : Chord = Chord (Modifiers.None, key)
        let withMod (key: Key) : Chord = Chord (Modifiers.Mod, key)
        let withShift (key: Key) : Chord = Chord (Modifiers.Shift, key)
        let withModShift (key: Key) : Chord = Chord (Modifiers.ModShift, key)
        let withAlt (key: Key) : Chord = Chord (Modifiers.Alt, key)

        /// The name prosemirror-keymap reads for this chord — `Mod-Shift-z`, `Shift-Enter`.
        /// Spelled here and nowhere else, so a key name typed by hand at a call site cannot
        /// miss the grammar and quietly bind nothing.
        let name (Chord (modifiers, key)) : string =
            let prefix =
                match modifiers with
                | Modifiers.None -> ""
                | Modifiers.Mod -> "Mod-"
                | Modifiers.Shift -> "Shift-"
                | Modifiers.ModShift -> "Mod-Shift-"
                | Modifiers.Alt -> "Alt-"
            let key =
                match key with
                | Key.Char c -> string c
                | Key.Enter -> "Enter"
                | Key.Tab -> "Tab"
                | Key.Backspace -> "Backspace"
            prefix + key

    /// A set of key bindings, as prosemirror-keymap takes them. Opaque: built only by
    /// `KeyBindings.ofList`, or handed over whole by ProseMirror (`baseKeymap`).
    type KeyBindings = interface end

    [<RequireQualifiedAccess>]
    module KeyBindings =

        /// Bindings from chords to commands. A chord listed twice is bound to the later
        /// command, as assigning the same key twice always was.
        let ofList (bindings: (Chord * Command) list) : KeyBindings =
            unbox (createObj [ for chord, command in bindings -> Chord.name chord ==> command ])

    /// ProseMirror's own bindings for a bare editor, and the one of them this repository
    /// hands on by name.
    type BaseKeymap =
        inherit KeyBindings
        /// What plain Enter does in a bare ProseMirror — split the block, make a paragraph,
        /// lift an empty one, break a line inside code. Read off `baseKeymap` rather than
        /// reassembled from its four parts, so rebinding Enter can hand the ORIGINAL
        /// behaviour to another key without a second definition of it drifting from
        /// ProseMirror's.
        abstract Enter : Command

    [<Import("keymap", "prosemirror-keymap")>]
    let keymap (bindings: KeyBindings) : Plugin = jsNative
    [<Import("baseKeymap", "prosemirror-commands")>]
    let baseKeymap : BaseKeymap = jsNative
    [<Import("toggleMark", "prosemirror-commands")>]
    let toggleMark (mark: MarkType) : Command = jsNative

    /// `chainCommands(a, b)`: try `a`, fall through to `b` when it declines. Variadic in JS,
    /// so it is called explicitly rather than imported as a curried F# function.
    [<Import("chainCommands", "prosemirror-commands")>]
    let private chainCommandsFn : obj = jsNative
    [<Emit("$0($1, $2)")>]
    let private callChain (fn: obj) (a: Command) (b: Command) : Command = jsNative
    let chain (a: Command) (b: Command) : Command = callChain chainCommandsFn a b

    /// Steps out of a code block rather than typing into it — chained ahead of a command the
    /// schema would refuse inside one (a hard break, which `code_block`'s `text*` content
    /// cannot hold).
    [<Import("exitCode", "prosemirror-commands")>]
    let exitCode : Command = jsNative

    /// A new line typed INTO a code block; declines anywhere else. The first of the four
    /// commands `baseKeymap.Enter` chains, taken alone so a key that means something else in
    /// prose can still mean a new line in code.
    [<Import("newlineInCode", "prosemirror-commands")>]
    let newlineInCode : Command = jsNative

    /// A command that always handles the key by running an effect — how a keystroke reaches
    /// the app (Ctrl+Enter sends). Returning `true` is what stops ProseMirror inserting anything.
    /// A `System.Func` because ProseMirror calls it with three arguments, not curried.
    let effectCommand (run: unit -> unit) : Command =
        box (System.Func<EditorState, obj, obj, bool>(fun _ _ _ -> run (); true))

    /// `effectCommand` for a key whose meaning depends on the device, asked at the keystroke:
    /// where `holds` answers false it declines, and the key falls through to the next binding.
    let effectCommandWhen (holds: unit -> bool) (run: unit -> unit) : Command =
        box (System.Func<EditorState, obj, obj, bool>(fun _ _ _ ->
            let applies = holds ()
            if applies then run ()
            applies))

    /// `nodeType.create()` — a leaf node to insert (the hard break).
    [<Emit("$0.create()")>]
    let nodeCreate (n: NodeType) : Node = jsNative

    [<Emit("$0.scrollIntoView()")>]
    let trScrollIntoView (tr: Transaction) : Transaction = jsNative

    /// A command that EDITS the document, written the way ProseMirror expects: `dispatch` is
    /// absent when the editor is only asking whether the command applies, and a command that
    /// edited anyway would change the document on a mere probe. The option is that absence,
    /// where a truthiness test used to be asked of an `obj`.
    let editCommand (edit: EditorState -> Transaction) : Command =
        box (System.Func<EditorState, (Transaction -> unit) option, obj, bool>(fun state dispatch _ ->
            dispatch |> Option.iter (fun dispatch -> dispatch (edit state))
            true))

    /// `editCommand` for a key that only means something in some places: `None` declines, so
    /// a `chain` falls through to the next command.
    let tryEditCommand (edit: EditorState -> Transaction option) : Command =
        box (System.Func<EditorState, (Transaction -> unit) option, obj, bool>(fun state dispatch _ ->
            match edit state with
            | Some tr ->
                dispatch |> Option.iter (fun dispatch -> dispatch tr)
                true
            | None -> false))

    /// `tr.setBlockType(from, to, nodeType, attrs)`: the textblocks in `from..to` become
    /// `nodeType`.
    [<Emit("$0.setBlockType($1, $2, $3, $4)")>]
    let trSetBlockType (tr: Transaction) (from: int) (until: int) (nodeType: NodeType) (attrs: NodeAttrs) : Transaction = jsNative

    [<Import("TextSelection", "prosemirror-state")>]
    let private textSelectionClass : obj = jsNative
    [<Emit("$0.create($1, $2)")>]
    let private textSelectionCreate (cls: obj) (doc: Node) (pos: int) : obj = jsNative
    /// A collapsed caret at `pos` in `doc`.
    let caretAt (doc: Node) (pos: int) : obj = textSelectionCreate textSelectionClass doc pos

    /// The textblock the caret is in, as a key that acts on a whole line reads it.
    type CaretBlock =
        /// The block's node type name (`paragraph`, `code_block`, …).
        abstract blockType : string
        abstract text : string
        /// The selection is a caret at the very end of the block.
        abstract atEnd : bool
        abstract contentStart : int
        abstract contentEnd : int
        /// The position just past the block's closing token.
        abstract after : int

    [<Emit("(function (state) { const sel = state.selection; const at = sel['\\x24from']; return { blockType: at.parent.type.name, text: at.parent.textContent, atEnd: sel.empty && at.parentOffset === at.parent.content.size, contentStart: at.start(), contentEnd: at.end(), after: at.after() } })($0)")>]
    let caretBlock (state: EditorState) : CaretBlock = jsNative

    // --- prosemirror-inputrules ------------------------------------------------------------

    /// What `inputRules` is handed: the rules, tried in order.
    type [<AllowNullLiteral>] private InputRulesConfig =
        abstract rules : InputRule[] with get, set

    [<Import("inputRules", "prosemirror-inputrules")>]
    let private inputRulesFn (config: InputRulesConfig) : Plugin = jsNative
    /// A plugin that runs `rules` against text as it is typed.
    let inputRules (rules: InputRule[]) : Plugin =
        inputRulesFn (jsOptions<InputRulesConfig> (fun config -> config.rules <- rules))
    /// Reverts the input rule that fired on the last keystroke, putting back the text it
    /// replaced (`> ` after a quote opened); declines when the last change was not a rule.
    [<Import("undoInputRule", "prosemirror-inputrules")>]
    let undoInputRule : Command = jsNative
    [<Import("wrappingInputRule", "prosemirror-inputrules")>]
    let wrappingInputRule (regexp: obj) (nodeType: NodeType) : InputRule = jsNative
    /// What ProseMirror hands an input rule's callbacks is the REGEX MATCH that fired it, and
    /// `getAttrs` answers with the attributes for the node about to be created — or `null` to
    /// take the node type's own defaults. `System.Func` rather than an F# function because
    /// ProseMirror calls them with plain positional arguments, never curried.
    ///
    /// Both were `obj` while the callbacks were JavaScript in a string, and `obj` is what let
    /// them be: nothing said what arrived, so nothing could be written in a language that
    /// type-checks it.
    [<Import("wrappingInputRule", "prosemirror-inputrules")>]
    let wrappingInputRuleAttrs
        (regexp: obj)
        (nodeType: NodeType)
        (getAttrs: System.Func<string[], NodeAttrs>)
        (joinPredicate: System.Func<string[], Node, bool>)
        : InputRule = jsNative
    [<Import("textblockTypeInputRule", "prosemirror-inputrules")>]
    let textblockTypeInputRuleAttrs
        (regexp: obj)
        (nodeType: NodeType)
        (getAttrs: System.Func<string[], NodeAttrs>)
        : InputRule = jsNative
    [<Import("smartQuotes", "prosemirror-inputrules")>]
    let smartQuotes : InputRule[] = jsNative
    [<Import("emDash", "prosemirror-inputrules")>]
    let emDash : InputRule = jsNative
    [<Import("ellipsis", "prosemirror-inputrules")>]
    let ellipsis : InputRule = jsNative
    [<Import("InputRule", "prosemirror-inputrules")>]
    let private inputRuleClass : obj = jsNative
    /// `new InputRule(regexp, handler)` — the handler is a JS multi-arg callback, so it is a
    /// `System.Func` (Fable emits a native n-ary function, never a curried F# closure).
    [<Emit("new ($0)($1, $2)")>]
    let private inputRuleNew (cls: obj) (regexp: obj) (handler: System.Func<EditorState, string[], int, int, Transaction>) : InputRule = jsNative
    let makeInputRule (regexp: obj) (handler: System.Func<EditorState, string[], int, int, Transaction>) : InputRule =
        inputRuleNew inputRuleClass regexp handler

    // --- prosemirror-schema-list -----------------------------------------------------------

    [<Import("splitListItem", "prosemirror-schema-list")>]
    let splitListItem (itemType: NodeType) : Command = jsNative
    [<Import("liftListItem", "prosemirror-schema-list")>]
    let liftListItem (itemType: NodeType) : Command = jsNative
    [<Import("sinkListItem", "prosemirror-schema-list")>]
    let sinkListItem (itemType: NodeType) : Command = jsNative

    // --- y-prosemirror ---------------------------------------------------------------------

    [<Import("ySyncPlugin", "y-prosemirror")>]
    let ySyncPlugin (fragment: Y.XmlFragment) : Plugin = jsNative
    [<Import("yUndoPlugin", "y-prosemirror")>]
    let yUndoPlugin () : Plugin = jsNative
    [<Import("undo", "y-prosemirror")>]
    let yUndo : Command = jsNative
    [<Import("redo", "y-prosemirror")>]
    let yRedo : Command = jsNative

    // --- Presence: selection, plugin-with-state, decorations, relative positions ------------
    // Everything below powers the collaborative cursor overlays. Positions travel the wire as
    // Yjs RELATIVE positions (base64), which survive concurrent edits; a body's positions ride
    // the y-prosemirror ySync mapping, the title's ride the raw `Y.Text`.

    // State/transaction/view members not on the minimal interfaces above.
    [<Emit("$0.selection")>]
    let selection (state: EditorState) : obj = jsNative
    [<Emit("$0.doc")>]
    let stateDoc (state: EditorState) : obj = jsNative
    [<Emit("$0.content.size")>]
    let docContentSize (doc: obj) : int = jsNative
    /// The first child of a doc, read only once the count says there is one to read.
    [<Emit("$0.firstChild")>]
    let private docFirstChild (doc: obj) : obj = jsNative
    /// Whether a node is a textblock — a block node holding inline content.
    [<Emit("$0.isTextblock")>]
    let private nodeIsTextblock (node: obj) : bool = jsNative
    /// A doc nobody has typed in: ProseMirror's empty document is ONE empty textblock, not an
    /// absence, so "is there anything here" is this question and not `size = 0`.
    ///
    /// The count is asked first and `firstChild` only after it, because a doc with no children
    /// has none to read — the short circuit is the guard, not an optimisation.
    let docIsEmpty (doc: obj) : bool =
        if nodeChildCount doc <> 1 then false
        else
            let first = docFirstChild doc
            nodeIsTextblock first && docContentSize first = 0
    [<Emit("$0.hasFocus()")>]
    let viewHasFocus (view: EditorView) : bool = jsNative
    [<Emit("$0.focus()")>]
    let viewFocus (view: EditorView) : unit = jsNative
    [<Emit("$0.anchor")>]
    let selAnchor (sel: obj) : int = jsNative
    [<Emit("$0.head")>]
    let selHead (sel: obj) : int = jsNative
    [<Emit("$0.empty")>]
    let selEmpty (sel: obj) : bool = jsNative
    /// The text of the caret's own block up to the caret — what a person has just typed on
    /// this line. A leaf inside it (a hard break) reads as U+FFFC, which no word contains.
    [<Emit("(function (state) { const at = state.selection['\\x24from']; return at.parent.textBetween(0, at.parentOffset, undefined, '\ufffc') })($0)")>]
    let textBeforeCaret (state: EditorState) : string = jsNative
    [<Emit("$0.docChanged")>]
    let trDocChanged (tr: Transaction) : bool = jsNative
    /// How positions moved across a transaction's steps, for carrying decorations through it.
    type Mapping = interface end

    [<Emit("$0.mapping")>]
    let trMapping (tr: Transaction) : Mapping = jsNative
    [<Emit("$0.doc")>]
    let trDoc (tr: Transaction) : Node = jsNative

    // prosemirror-state: PluginKey + a Plugin carrying state + props.

    /// A plugin's key: what names it in a state, what state it keeps, and what a transaction
    /// may carry to it as metadata. ProseMirror's own `PluginKey<T>` types only the state; the
    /// metadata is typed here too, so what `trSetMeta` puts on a transaction is what
    /// `trGetMeta` reads off it, rather than an `obj` each side agrees about in prose.
    type PluginKey<'State, 'Meta> = interface end

    [<Import("PluginKey", "prosemirror-state")>]
    let private pluginKeyClass : obj = jsNative
    [<Emit("new ($0)($1)")>]
    let private pluginKeyNew<'State, 'Meta> (cls: obj) (name: string) : PluginKey<'State, 'Meta> = jsNative
    let pluginKey<'State, 'Meta> (name: string) : PluginKey<'State, 'Meta> =
        pluginKeyNew<'State, 'Meta> pluginKeyClass name
    /// The state the keyed plugin keeps in `state`. Asked of a state the plugin runs in; one it
    /// does not run in answers `undefined`, which is not a `'State`.
    [<Emit("$0.getState($1)")>]
    let pluginKeyGetState (key: PluginKey<'State, 'Meta>) (state: EditorState) : 'State = jsNative

    /// `tr` carrying `value` to the plugin `key` names.
    [<Emit("$0.setMeta($1, $2)")>]
    let trSetMeta (tr: Transaction) (key: PluginKey<'State, 'Meta>) (value: 'Meta) : Transaction = jsNative
    /// What `tr` carries to the plugin `key` names, and nothing when it carries nothing.
    [<Emit("$0.getMeta($1)")>]
    let trGetMeta (tr: Transaction) (key: PluginKey<'State, 'Meta>) : 'Meta option = jsNative

    // prosemirror-view: Decoration widgets/inlines + a DecorationSet.

    type Decoration = interface end
    type DecorationSet = interface end

    /// The attributes an inline or node decoration puts on the DOM it covers. ProseMirror
    /// takes any attribute by name; the ones a caller needs beyond these are declared by that
    /// caller, on an interface inheriting this one.
    type [<AllowNullLiteral>] DecorationAttrs =
        abstract style : string with get, set

    /// How a widget sits against content at its position: a positive `side` keeps it after
    /// what is typed there, rather than pushing text past it.
    type [<AllowNullLiteral>] WidgetSpec =
        abstract side : int with get, set

    /// What a plugin's `view` answers: told of every update, and of its own teardown.
    type [<AllowNullLiteral>] PluginView =
        abstract update : System.Func<EditorView, EditorState, unit> with get, set
        abstract destroy : System.Func<unit, unit> with get, set

    /// DOM event handlers a plugin puts on the view; `true` when the event was handled.
    type [<AllowNullLiteral>] DomEventHandlers =
        abstract focus : System.Func<EditorView, Browser.Types.FocusEvent, bool> with get, set
        abstract blur : System.Func<EditorView, Browser.Types.FocusEvent, bool> with get, set

    type [<AllowNullLiteral>] PluginProps =
        abstract handleDOMEvents : DomEventHandlers with get, set
        /// A key pressed in the editor, before any keymap after this plugin sees it; `true`
        /// when it was handled.
        abstract handleKeyDown : System.Func<EditorView, Browser.Types.KeyboardEvent, bool> with get, set
        abstract decorations : System.Func<EditorState, DecorationSet> with get, set

    /// A plugin's state: made once from the config the editor state was created with, then
    /// carried through every transaction.
    type [<AllowNullLiteral>] StateField<'State> =
        abstract init : System.Func<EditorStateConfig, EditorState, 'State> with get, set
        abstract apply : System.Func<Transaction, 'State, EditorState, EditorState, 'State> with get, set

    /// A plugin, as `new Plugin(spec)` takes it — the fields this repository sets. Build with
    /// `jsOptions`, so a field nobody assigned is absent. A plugin keeping no state and
    /// reading no metadata is a `PluginSpec<unit, unit>`.
    type [<AllowNullLiteral>] PluginSpec<'State, 'Meta> =
        abstract key : PluginKey<'State, 'Meta> with get, set
        abstract state : StateField<'State> with get, set
        abstract props : PluginProps with get, set
        abstract view : System.Func<EditorView, PluginView> with get, set

    [<Import("Plugin", "prosemirror-state")>]
    let private pluginClass : obj = jsNative
    [<Emit("new ($0)($1)")>]
    let private pluginNew (cls: obj) (spec: PluginSpec<'State, 'Meta>) : Plugin = jsNative
    let makePlugin (spec: PluginSpec<'State, 'Meta>) : Plugin = pluginNew pluginClass spec

    [<Import("Decoration", "prosemirror-view")>]
    let private decorationClass : obj = jsNative
    [<Emit("$0.widget($1, $2, $3)")>]
    let private decorationWidget (cls: obj) (pos: int) (dom: Browser.Types.HTMLElement) (spec: WidgetSpec) : Decoration = jsNative
    /// `dom` drawn at `pos`, between characters rather than over any.
    let decoWidget (pos: int) (dom: Browser.Types.HTMLElement) (spec: WidgetSpec) : Decoration =
        decorationWidget decorationClass pos dom spec
    [<Emit("$0.inline($1, $2, $3)")>]
    let private decorationInline (cls: obj) (from: int) (to': int) (attrs: DecorationAttrs) : Decoration = jsNative
    let decoInline (from: int) (to': int) (attrs: DecorationAttrs) : Decoration =
        decorationInline decorationClass from to' attrs
    [<Emit("$0.node($1, $2, $3)")>]
    let private decorationNode (cls: obj) (from: int) (to': int) (attrs: DecorationAttrs) : Decoration = jsNative
    /// Attributes on the NODE spanning `from..to'` — as opposed to `decoInline`'s span inside
    /// one. What puts a marker on a whole empty paragraph without putting anything in it.
    let decoNode (from: int) (to': int) (attrs: DecorationAttrs) : Decoration =
        decorationNode decorationClass from to' attrs
    [<Import("DecorationSet", "prosemirror-view")>]
    let private decorationSetClass : obj = jsNative
    [<Emit("$0.create($1, $2)")>]
    let private decorationSetCreate (cls: obj) (doc: Node) (decos: Decoration[]) : DecorationSet = jsNative
    let decoSetCreate (doc: Node) (decos: Decoration[]) : DecorationSet = decorationSetCreate decorationSetClass doc decos
    [<Emit("$0.empty")>]
    let private decorationSetEmpty (cls: obj) : DecorationSet = jsNative
    let decoSetEmpty : DecorationSet = decorationSetEmpty decorationSetClass
    [<Emit("$0.map($1, $2)")>]
    let decoSetMap (set: DecorationSet) (mapping: Mapping) (doc: Node) : DecorationSet = jsNative

    /// The two inline colours the caret carries, written through `Fable.BrowserExtras`'s
    /// CSSOM slice — the same one the shell writes its layout number with. `setProperty` is
    /// the CSSOM's general accessor, so a standard property goes through it as readily as a
    /// custom one.
    let private setBorderColour (element: Browser.Types.HTMLElement) (colour: string) : unit =
        setStyleProperty element "border-color" colour

    let private setBackground (element: Browser.Types.HTMLElement) (colour: string) : unit =
        setStyleProperty element "background" colour

    /// The DOM for one caret + name label (a widget decoration). Built through the typed DOM
    /// binding rather than a JavaScript program in a string: an emit binds a platform API, and
    /// assembling elements is logic, which belongs where the compiler reads it.
    let caretDom (color: string) (name: string) : Browser.Types.HTMLElement =
        let caret = Browser.Dom.document.createElement "span"
        caret.className <- "pm-caret"
        setBorderColour caret color
        let label = Browser.Dom.document.createElement "span"
        label.className <- "pm-caret-label"
        label.textContent <- name
        setBackground label color
        caret.appendChild label |> ignore
        caret

    // --- Yjs relative positions (survive concurrent edits) + lib0 base64 for the wire --------

    /// A position in a Yjs type that stays put under concurrent edits: yjs's own
    /// `RelativePosition`, as `Fable.Yjs` declares it.
    type RelativePosition = Utils.RelativePosition.RelativePosition

    [<Import("encodeRelativePosition", "yjs")>]
    let private encodeRelPos (rp: RelativePosition) : JS.Uint8Array = jsNative
    [<Import("decodeRelativePosition", "yjs")>]
    let private decodeRelPos (bytes: JS.Uint8Array) : RelativePosition = jsNative
    /// `Fable.Yjs` declares this over `AbstractType<obj option>`, which neither a `Y.Text` nor
    /// a `Y.XmlFragment` is to the compiler, so it is declared again here over the type's own
    /// event parameter — any shared type, and only a shared type.
    [<Import("createRelativePositionFromTypeIndex", "yjs")>]
    let private relPosIn (typ: Types.AbstractType.AbstractType<'event>) (index: int) : RelativePosition = jsNative
    [<Import("createAbsolutePositionFromRelativePosition", "yjs")>]
    let private createAbsPos (rp: RelativePosition) (doc: Y.Doc) : Utils.RelativePosition.AbsolutePosition option =
        jsNative
    let private toBase64 = Lib0.Buffer.toBase64
    let private fromBase64 = Lib0.Buffer.fromBase64

    /// A position `index` items into a shared type (a `Y.Text`'s characters, a
    /// `Y.XmlFragment`'s children), anchored to the content there rather than the count.
    let relPosFromTypeIndex (typ: #Types.AbstractType.AbstractType<'event>) (index: int) : RelativePosition =
        relPosIn (typ :> Types.AbstractType.AbstractType<'event>) index

    /// A relative position -> its base64 wire form.
    let encodeRel (relPos: RelativePosition) : string = toBase64 (encodeRelPos relPos)
    /// Base64 wire form -> a relative position.
    let decodeRel (encoded: string) : RelativePosition = decodeRelPos (fromBase64 encoded)
    /// The absolute index of a base64 relative position in a `Y.Text`/`Y.XmlFragment` on `doc`,
    /// or `None` if it no longer resolves (its anchor content was deleted).
    let absIndexInDoc (doc: Y.Doc) (encoded: string) : int option =
        createAbsPos (decodeRel encoded) doc |> Option.map (fun abs -> int abs.index)

    // --- y-prosemirror position bridging (ProseMirror positions <-> Yjs relative positions) --

    /// y-prosemirror's map between the editor's nodes and the fragment's items. Opaque: it is
    /// only ever handed back to y-prosemirror.
    type YSyncMapping =
        interface end

    /// What the ySync plugin binds an editor to: the doc, the fragment, and the map between.
    [<AllowNullLiteral>]
    type YSyncBinding =
        abstract doc : Y.Doc
        abstract ``type`` : Y.XmlFragment
        abstract mapping : YSyncMapping

    /// What the ySync plugin keeps in a state. `binding` is absent until the plugin has bound.
    [<AllowNullLiteral>]
    type YSyncState =
        abstract binding : YSyncBinding option

    /// What the ySync plugin's transactions carry under its key. Opaque: nothing here reads
    /// it; the key is wanted as a transaction origin.
    type YSyncMeta =
        interface end

    /// A selection as two relative positions over the editor's fragment.
    type private RelativeSelection =
        abstract anchor : RelativePosition
        abstract head : RelativePosition

    [<Import("ySyncPluginKey", "y-prosemirror")>]
    let ySyncPluginKey : PluginKey<YSyncState, YSyncMeta> = jsNative
    [<Import("getRelativeSelection", "y-prosemirror")>]
    let private getRelativeSelection (binding: YSyncBinding) (state: EditorState) : RelativeSelection = jsNative
    [<Import("relativePositionToAbsolutePosition", "y-prosemirror")>]
    let private relToAbs
        (doc: Y.Doc)
        (typ: Y.XmlFragment)
        (relPos: RelativePosition)
        (mapping: YSyncMapping)
        : int option =
        jsNative

    /// The ySync binding for a state, when the plugin runs in it and has bound its fragment.
    let syncBinding (state: EditorState) : YSyncBinding option =
        match pluginKeyGetState ySyncPluginKey state with
        | null -> None
        | synced -> synced.binding

    /// The editor's current selection as base64 relative anchor/head over its body fragment.
    let relSelectionOf (state: EditorState) : (string * string) option =
        syncBinding state
        |> Option.map (fun binding ->
            let rs = getRelativeSelection binding state
            encodeRel rs.anchor, encodeRel rs.head)

    /// Map a base64 relative position back to an absolute ProseMirror position in this editor,
    /// or `None` if it no longer resolves.
    let absPosInBody (state: EditorState) (encoded: string) : int option =
        syncBinding state
        |> Option.bind (fun binding -> relToAbs binding.doc binding.``type`` (decodeRel encoded) binding.mapping)
