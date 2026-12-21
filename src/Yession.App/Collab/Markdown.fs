namespace Yession.App.Collab

open Yession.Domain.Collab

open Yession.Domain

open Fable.Core
open Fable.ProseMirror.Headless
open Yjs

/// Headless ProseMirror-markdown serialization for rich-text bodies. A body is a
/// `Y.XmlFragment` holding a ProseMirror document; this converts between that fragment and
/// Markdown with no DOM, so it is shared by the browser editor AND the Session drain
/// (which snapshots a queue body to Markdown for the durable `MessageSent`). The bindings are
/// `Fable.ProseMirror.Headless`, the same npm packages the editor uses — no authored JS.
module Markdown =

    /// Serialize a fragment's ProseMirror doc to Markdown (durable body / agent input).
    let ofFragment (fragment: Y.XmlFragment) : string =
        defaultMarkdownSerializer.serialize (fragmentToRootNode fragment schema)

    /// Parse Markdown into an (empty) fragment — seeds a queue body on send.
    let intoFragment (markdown: string) (fragment: Y.XmlFragment) : unit =
        rootNodeToFragment (defaultMarkdownParser.parse (if isNull (box markdown) then "" else markdown)) fragment

    /// Content-copy one fragment's document into another (draft -> queue on send). Shared
    /// types cannot be re-parented, so copy via the Markdown round-trip.
    let copy (src: Y.XmlFragment) (dst: Y.XmlFragment) : unit =
        intoFragment (ofFragment src) dst

    /// Rewrite a draft body through a pure edit of its Markdown, in one transaction, and leave
    /// an empty paragraph at its end for the caret (the parse drops a trailing blank line, so
    /// Markdown cannot say it). The MECHANISM of putting words into a draft: what the words
    /// become, and where, is the edit's (`DraftInsert`), so a second kind of insertion is a
    /// second edit and not a second way to write the body.
    let edit (doc: Y.Doc) (edit: string -> string) (fragment: Y.XmlFragment) : unit =
        doc.transact ((fun _ ->
            intoFragment (edit (ofFragment fragment)) fragment
            fragment.push [| U2.Case1 (Y.XmlElement.Create "paragraph") |]), null)

/// What goes into a draft, as edits of its Markdown (`Markdown.edit` applies one). Pure, so
/// every rule of where a block lands is a plain test.
module DraftInsert =

    /// `block` on a line of its own at the end of `existing`: straight on when the draft is
    /// empty or already stops at the start of a line, behind a line break first when it stops
    /// mid-line. A draft that ends inside a block quote gets a blank line first, which closes
    /// that quote: otherwise a quoted block would continue it.
    let blockAtEnd (block: string) (existing: string) : string =
        let endsInQuote = existing.TrimEnd('\n').Split('\n') |> Array.last |> fun line -> line.StartsWith ">"
        let separator =
            if endsInQuote then (if existing.EndsWith "\n\n" then "" elif existing.EndsWith "\n" then "\n" else "\n\n")
            elif existing = "" || existing.EndsWith "\n" then ""
            else "\n"
        existing + separator + block + "\n"

    /// Words as a Markdown block quote, one `> ` to each of their lines.
    let quote (words: string) : string =
        words.Trim().Split('\n') |> Array.map (fun line -> "> " + line.TrimEnd()) |> String.concat "\n"

    /// The edit a quote of `words` is.
    let quoting (words: string) : string -> string = blockAtEnd (quote words)
