namespace Yession.App

open System.Collections.Generic
open Fable.Core
open Lit
open Fable.ProseMirror.ProseMirror
open Yession.Domain.Content
open Yession.Domain.Artifacts

/// Read-only rendering of a Markdown body to formatted rich text for the conversation
/// timeline — the mirror of the composer's live formatting, so the timeline shows exactly
/// what the editor produced. It reuses the *same* `prosemirror-markdown` parser the editor's
/// paste path and the drain serializer use (`ProseMirror.mdParser`), then walks the parsed
/// document into Lit templates. That document is pure data (no DOM), so the walk runs
/// identically under Node (SSR) and in the browser, and every text value flows through a
/// Lit text/attribute hole — so it is escaped, never injected.
module RichText =

    /// A link into the session's own content root, if that is what an href is: a `file:///`
    /// URL naming a path something here SERVES. Today that is `artifacts/…`; `repos/…` parses
    /// the same way and joins the day a handler answers for it, which is the whole reason the
    /// reference is a content path rather than an artifact one.
    ///
    /// A `file:` URL that is neither — a link to somebody's disk — is not a place this page can
    /// send a reader, so it is refused here rather than handed to the browser.
    let private contentLink (href: string) : ContentRef option =
        if not (href.StartsWith ContentRef.urlPrefix) then None
        else
            match ContentRef.create href with
            | Ok ref when ContentRef.root ref = ArtifactRef.root -> Some ref
            | Ok _
            | Error _ -> None

    // Marks wrap a text run from the innermost outward. prosemirror-markdown's default schema
    // carries em / strong / code / link; an unknown mark passes its content through unwrapped.
    // `chip` is how a reference into this session is drawn — the timeline's entity chip, passed
    // in rather than built here, so a file an agent links to and a file a fold names look the
    // same without this module knowing what a chip is.
    let private wrapMark (chip: ContentRef -> TemplateResult) (mark: Mark) (inner: TemplateResult) : TemplateResult =
        match mark.``type``.name with
        | "strong" -> html $"""<strong class="{Style.proseStrong}">{inner}</strong>"""
        | "em" -> html $"""<em>{inner}</em>"""
        | "code" -> html $"""<code class="{Style.proseCode}">{inner}</code>"""
        | "link" ->
            match mark.attrs.href |> Option.map (fun href -> href, contentLink href) with
            // A reference to something here draws as the chip, and its own name is what the
            // chip says: the link text an agent wrote around it ("this chart") is the sentence's
            // words, not the file's, and the chip has to be recognisable as the same thing the
            // fold below it names.
            | Some (_, Some ref) -> chip ref
            | Some (href, None) when href.StartsWith ContentRef.urlPrefix -> inner
            | Some (href, None) ->
                html $"""<a class="{Style.proseLink}" href="{href}" target="_blank" rel="noopener noreferrer">{inner}</a>"""
            // A link naming no target is not one a person can follow — its words still read,
            // where `href=""` used to point them at the page they were already on.
            | None -> inner
        | "s" | "strike" | "strikethrough" | "del" -> html $"""<s>{inner}</s>"""
        | _ -> inner

    /// A text run, with every bare `file:///artifacts/…` address in it drawn as the chip.
    ///
    /// CommonMark makes a link only of `[words](url)` or `<url>`, so an address written
    /// straight into a sentence parsed as plain text — and that is exactly how agents write
    /// one, because `share_artifact` answers with the address and says to put it in a message.
    /// Every artifact an agent pointed at in prose drew as a raw URL, while the act of sharing
    /// it beside the message drew as the chip (session S2AJDBFB). How a reference is spelled is
    /// the writer's choice; what it IS is not, so the renderer recognises all three spellings.
    ///
    /// An address ends at whitespace, less the punctuation a sentence puts after it; one this
    /// session does not serve stays the words it was.
    let private withBareReferences (chip: ContentRef -> TemplateResult) (text: string) : TemplateResult list =
        let trailing = set [ '.'; ','; ';'; ':'; '!'; '?'; ')'; ']'; '\''; '"' ]
        let rec go (rest: string) (said: TemplateResult list) =
            match rest.IndexOf ContentRef.urlPrefix with
            | -1 -> List.rev (html $"{rest}" :: said)
            | at ->
                let before = rest.Substring (0, at)
                let from = rest.Substring at
                let length = from |> Seq.takeWhile (fun c -> not (System.Char.IsWhiteSpace c)) |> Seq.length
                let candidate = from.Substring(0, length).TrimEnd (Seq.toArray trailing)
                let after = from.Substring candidate.Length
                match contentLink candidate with
                | Some ref -> go after (chip ref :: html $"{before}" :: said)
                // Not ours: keep it as text, and look on past it.
                | None -> go after (html $"{candidate}" :: html $"{before}" :: said)
        go text []

    /// The pictures a paragraph IS, when it is nothing else: image artifact addresses, linked
    /// or bare, alone on their lines. One is a picture, several a gallery. A paragraph with any
    /// other word in it is a sentence that mentions a file, and that file stays the chip.
    let private picturesOf (node: Node) : ContentRef list =
        let parts =
            [ for i in 0 .. nodeChildCount node - 1 do
                let child = nodeChild node i
                if nodeIsText child then
                    let linked = nodeMarks child |> Array.tryFind (fun m -> m.``type``.name = "link")
                    match linked with
                    | Some link -> yield link.attrs.href |> Option.bind contentLink
                    | None ->
                        for word in (nodeText child).Split ([| ' '; '\t'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries) do
                            yield contentLink word
                elif nodeTypeName child <> "hard_break" then yield None ]
        let image ref =
            match ContentName.kind ref with
            | ContentKind.Image _ -> Some ref
            | ContentKind.Markdown | ContentKind.Download -> None
        let pictures = parts |> List.map (Option.bind image)
        if List.isEmpty pictures || List.contains None pictures then [] else List.choose id pictures

    /// A paragraph that is only `gallery:` and a name draws that named gallery's pictures, as
    /// if their addresses stood on their own lines. A name nothing holds stays the words it was.
    let private namedGalleryOf (galleries: Galleries) (node: Node) : ContentRef list =
        if nodeChildCount node <> 1 || not (nodeIsText (nodeChild node 0)) then []
        else
            let text = (nodeText (nodeChild node 0)).Trim ()
            if not (text.StartsWith "gallery:") then []
            else
                match GalleryName.create (text.Substring "gallery:".Length) with
                | Error _ -> []
                | Ok name ->
                    Galleries.items name galleries
                    |> List.filter (fun ref ->
                        match ContentName.kind ref with
                        | ContentKind.Image _ -> true
                        | ContentKind.Markdown | ContentKind.Download -> false)

    /// A picture, shown in the conversation rather than named. The link opens it in the pane
    /// like a chip does (`View.contentOpen` reads the hook), and is the picture's own download
    /// with no script.
    let private pictureWith (together: ContentRef list) (count: string option) (ref: ContentRef) : TemplateResult =
        let url = RelativeUrl.inDocument DocumentBase.shell (SessionRoute.relative (SessionRoute.Content ref))
        let name = ContentName.ofRef ref
        let badge =
            match count with
            | Some text -> html $"""<span class="{Style.proseGalleryMore}">{text}</span>"""
            | None -> Lit.nothing
        // The set the pane steps through when this one is opened; a lone picture has none.
        let set = together |> List.map ContentRef.value |> String.concat " "
        html $"""<a class="{Style.proseFigure}" href="{url}" download="{name}" data-content="{ContentRef.value ref}" data-gallery="{set}"><img class="{Style.proseFigureImage}" src="{url}" alt="{name}" loading="lazy">{badge}</a>"""

    let private picture (together: ContentRef list) (ref: ContentRef) : TemplateResult = pictureWith together None ref

    /// The artifact image an address names, when it names one this session serves.
    let imageOf (address: string) : ContentRef option =
        contentLink address
        |> Option.filter (fun ref ->
            match ContentName.kind ref with
            | ContentKind.Image _ -> true
            | ContentKind.Markdown | ContentKind.Download -> false)

    /// A lone picture, as the conversation draws one: a surface's Image is the same thing.
    let figure (ref: ContentRef) : TemplateResult = picture [] ref

    /// A picture with no link round it, for a tile that is itself the control (a surface's
    /// option): the press chooses, so the picture must not also open.
    let thumbnail (ref: ContentRef) : TemplateResult =
        let url = RelativeUrl.inDocument DocumentBase.shell (SessionRoute.relative (SessionRoute.Content ref))
        html $"""<img class="{Style.surfaceTileImage}" src="{url}" alt="{ContentName.ofRef ref}" loading="lazy">"""

    /// The control beside a tile that opens its picture in the pane, stepping through the
    /// whole set (`View.contentOpen` reads the hooks). A sibling of the tile's own button, since
    /// the tile's press chooses.
    let opener (together: ContentRef list) (ref: ContentRef) : TemplateResult =
        let url = RelativeUrl.inDocument DocumentBase.shell (SessionRoute.relative (SessionRoute.Content ref))
        let set = together |> List.map ContentRef.value |> String.concat " "
        html $"""<a class="{Style.surfaceTileOpen}" href="{url}" download="{ContentName.ofRef ref}" aria-label="{Dom.Text.openPicture}" data-content="{ContentRef.value ref}" data-gallery="{set}">{Icon.expand}</a>"""

    /// One inline node — a text run under its marks, or a hard break.
    let private inlineNode (chip: ContentRef -> TemplateResult) (node: Node) : TemplateResult =
        if nodeIsText node then
            let marks = nodeMarks node
            // Inside a link the LINK decides what this is; inside code the writer asked for the
            // characters, not the thing they name.
            let literal = marks |> Array.exists (fun m -> m.``type``.name = "link" || m.``type``.name = "code")
            let text = nodeText node
            let run =
                if literal || not (text.Contains ContentRef.urlPrefix) then html $"{text}"
                else html $"{withBareReferences chip text}"
            Array.foldBack (wrapMark chip) marks run
        elif nodeTypeName node = "hard_break" then html $"<br>"
        else html $"{nodeTextContent node}"

    let private children (node: Node) : Node list =
        [ for i in 0 .. nodeChildCount node - 1 -> nodeChild node i ]

    let private inlineContent (chip: ContentRef -> TemplateResult) (node: Node) : TemplateResult list =
        children node |> List.map (inlineNode chip)

    /// A cell's alignment as the utility that draws it — `""` for a plain column, so the class
    /// list gains nothing and the cell falls back to `proseTable`'s own `text-left`.
    let private cellAlignClass (node: Node) : string =
        match (nodeAttrs node).align with
        | Some "right" -> Style.proseTableAlignRight
        | Some "center" -> Style.proseTableAlignCenter
        | Some "left" -> Style.proseTableAlignLeft
        | _ -> ""

    /// One block node. Recurses for nested structure (lists, list items, blockquotes, tables).
    ///
    /// `tail` is drawn after the block's last inline content — in the same line box as its
    /// last word, not after the box — and is `Lit.nothing` for every block but the body's last.
    /// A block that holds blocks hands it on to its own last child; one that holds no inline
    /// content (a rule) stands it after itself, the one place left.
    let rec private block (galleries: Galleries) (chip: ContentRef -> TemplateResult) (tail: TemplateResult) (node: Node) : TemplateResult =
        let inlineContent node = inlineContent chip node @ [ tail ]
        let blocks node = blocks galleries chip tail node
        match nodeTypeName node with
        | "paragraph" ->
            match picturesOf node |> (fun own -> if List.isEmpty own then namedGalleryOf galleries node else own) with
            | [] -> html $"""<p class="{Style.proseP}">{inlineContent node}</p>"""
            | [ ref ] -> html $"""{picture [] ref}{tail}"""
            | refs ->
                let shown = if List.length refs > Style.galleryTiles then List.take (Style.galleryTiles - 1) refs else refs
                // The last tile of a long gallery is the first hidden picture under its count, and
                // pressing it opens that picture in the pane.
                let more =
                    match List.skip (List.length shown) refs with
                    | [] -> Lit.nothing
                    | hidden -> pictureWith refs (Some $"+{List.length hidden}") (List.head hidden)
                html $"""<div class="{Style.proseGallery}">{shown |> List.map (picture refs)}{more}</div>{tail}"""
        | "heading" ->
            match headingLevel node with
            | 1 -> html $"""<h1 class="{Style.proseH1}">{inlineContent node}</h1>"""
            | 2 -> html $"""<h2 class="{Style.proseH2}">{inlineContent node}</h2>"""
            | 3 -> html $"""<h3 class="{Style.proseH3}">{inlineContent node}</h3>"""
            | _ -> html $"""<h4 class="{Style.proseH4}">{inlineContent node}</h4>"""
        | "blockquote" -> html $"""<blockquote class="{Style.proseQuote}">{blocks node}</blockquote>"""
        | "code_block" -> html $"""<pre class="{Style.proseFenceRead}"><code>{nodeTextContent node}</code>{tail}</pre>"""
        | "bullet_list" -> html $"""<ul class="{Style.proseUl}">{blocks node}</ul>"""
        | "ordered_list" -> html $"""<ol class="{Style.proseOl}" start="{listStart node}">{blocks node}</ol>"""
        | "list_item" -> html $"""<li class="{Style.proseLi}">{blocks node}</li>"""
        | "horizontal_rule" -> html $"""<hr class="{Style.proseHr}">{tail}"""
        // A wrapper carries the horizontal scroll (WCAG 1.4.10 exempts two-dimensional
        // content like a table from reflow) so the `<table>` itself stays a table, not a
        // block — a real reader still gets header/data cell semantics, only wrapped by a div
        // that never appears in the accessibility tree.
        | "table" -> html $"""<div class="{Style.proseTableWrap}"><table class="{Style.proseTable}">{blocks node}</table></div>"""
        | "table_row" -> html $"""<tr>{blocks node}</tr>"""
        // `scope="col"` because a GFM table's only header row names its COLUMNS — there is no
        // row-header syntax to read a different scope off.
        | "table_header" ->
            html $"""<th scope="col" class="{Style.cls [ Style.proseTableHeaderCell; cellAlignClass node ]}">{inlineContent node}</th>"""
        | "table_cell" ->
            html $"""<td class="{Style.cls [ Style.proseTableCell; cellAlignClass node ]}">{inlineContent node}</td>"""
        // Any node the default schema adds later still shows its text rather than vanishing.
        | _ -> html $"""<p class="{Style.proseP}">{inlineContent node}</p>"""

    and private blocks (galleries: Galleries) (chip: ContentRef -> TemplateResult) (tail: TemplateResult) (node: Node) : TemplateResult list =
        let last = nodeChildCount node - 1
        children node |> List.mapi (fun i child -> block galleries chip (if i = last then tail else Lit.nothing) child)

    // Every body's parsed document, by its Markdown. A render draws every body on the page, and
    // the parse was most of what drawing one cost, while a body's text rarely changes between
    // renders: a sent message never does, and a reply being written changes only itself. So a
    // body is parsed when its text is new, and the document is reused while the text stays the
    // same.
    //
    // Sharing one document between renders is safe because a ProseMirror node is immutable and
    // the walk above only reads it. The text is the whole key, because the text is the parse's
    // whole input: `chip` and `tail` are applied by the walk, after it.
    //
    // Bounded by two generations rather than a recency list. A lookup that misses the current
    // generation takes the document from the previous one before it parses, and a full current
    // generation becomes the previous one. A page drawing fewer bodies than a generation holds
    // parses each of them once, and what no render asks for any more (the texts a reply passed
    // through while it was written, a session left behind) is gone within two fills.
    let private parsedPerGeneration = 4096
    let mutable private parsed = Dictionary<string, Node> ()
    let mutable private parsedBefore = Dictionary<string, Node> ()

    let private parse (md: string) : Node =
        match parsed.TryGetValue md with
        | true, doc -> doc
        | false, _ ->
            let doc =
                match parsedBefore.TryGetValue md with
                | true, doc -> doc
                | false, _ -> tableMdParser.parse md
            if parsed.Count >= parsedPerGeneration then
                parsedBefore <- parsed
                parsed <- Dictionary<string, Node> ()
            parsed.[md] <- doc
            doc

    /// Render a Markdown body as read-only formatted rich text. A parse failure (or an absent
    /// body) degrades to the raw text so a message can never silently vanish from the timeline.
    ///
    /// `chip` draws a reference into this session's content root — the one thing in a body that
    /// is not text or a link out. The caller supplies it because the caller is the surface that
    /// knows what a reference looks like there and what opening one does.
    ///
    /// Parses with `tableMdParser`, not the composer's own `mdParser`: the timeline only reads
    /// Markdown, so it is the one surface that can carry GFM tables without teaching the
    /// composer how to edit one (`ProseMirror.tableMdParser`'s own comment has the reasoning).
    /// A text already parsed is not parsed again (`parse`).
    let renderWith (galleries: Galleries) (chip: ContentRef -> TemplateResult) (markdown: string) : TemplateResult =
        let md = if isNull (box markdown) then "" else markdown
        let doc = parse md
        if isNull (box doc) then html $"{md}" else html $"{blocks galleries chip Lit.nothing doc}"

    /// The same, with `tail` standing at the end of the body's last line — where a caret goes,
    /// because a caret says where the next word lands. Appended after the rendered body it
    /// sat after the last paragraph's BOX, which is a line of its own under the text. A body
    /// with nothing in it yet is the tail alone.
    let renderTrailedWith (galleries: Galleries) (chip: ContentRef -> TemplateResult) (tail: TemplateResult) (markdown: string) : TemplateResult =
        let md = if isNull (box markdown) then "" else markdown
        let doc = parse md
        if isNull (box doc) then html $"{md}{tail}"
        elif nodeChildCount doc = 0 then tail
        else html $"{blocks galleries chip tail doc}"

    /// The same, with no named galleries to draw.
    let render (chip: ContentRef -> TemplateResult) (markdown: string) : TemplateResult =
        renderWith Galleries.empty chip markdown

    let renderTrailed (chip: ContentRef -> TemplateResult) (tail: TemplateResult) (markdown: string) : TemplateResult =
        renderTrailedWith Galleries.empty chip tail markdown
