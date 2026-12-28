module Yession.Tests.AgentSurfaces

// An agent's A2UI surface as the App holds it: in the synced state, so in the doc every peer
// shares; answered through the spec's two-way binding (`EditSurfaceMsg`); and drawn in the dock
// (`SurfaceView`). The agent's side writes a surface with `show_surface` (`SurfaceTool`), whose
// cases run it against a doc; the rest write one the way a peer's update would arrive: straight
// onto the doc, or straight into the model.

open Fable.Pyxpecto
open Yjs
open A2ui
open Yession.Domain.Agent
open Yession.Domain.Chat
open Yession.Domain.Collab
open Yession.App
open Yession.App.Collab
open Yession.Tests.Support
open Yession.Peer
open Yession.Domain.Content

let private plain (id: string) (kind: ComponentKind) : Component =
    { Id = id; Accessibility = None; Weight = None; Kind = kind }

/// The use the surfaces are for: the agent asks which of some options people want, and a
/// submit that waits until at least one is chosen.
let private choiceComponents : Component list =
    let option value = { Label = Literal value; Value = value; Image = None }
    let chosen = Call { Function = Required (Bound "/choice"); ReturnType = None }
    [ plain "root" (ComponentKind.Column (Static [ "question"; "choice"; "submit" ], None, None))
      plain "question" (ComponentKind.Text (Literal "Which branches should I rebase?", None))
      plain
          "choice"
          (ComponentKind.ChoicePicker (
              None,
              Some ChoiceVariant.MultipleSelection,
              [ option "main"; option "dev" ],
              None,
              Bound "/choice",
              None,
              None,
              []
          ))
      plain "submitLabel" (ComponentKind.Text (Literal "Rebase", None))
      plain
          "submit"
          (ComponentKind.Button (
              "submitLabel",
              Some ButtonVariant.Primary,
              Action.Event ("submit", [ "choice", Bound "/choice" ]),
              [ { Condition = chosen; Message = "Pick at least one branch." } ]
          )) ]

let private surfaceOf (components: Component list) (data: (string * Json) list) : Surface =
    { CatalogId = Codec.BasicCatalogId
      Theme = None
      SendDataModel = false
      Components = components |> List.map (fun c -> c.Id, c) |> Map.ofList
      DataModel = JObject data }

let private choiceSurface (data: (string * Json) list) : Surface = surfaceOf choiceComponents data

/// A surface entry written onto a doc by hand, as the agent's side will write one.
let private drawOnto (doc: Y.Doc) (surfaceId: string) (components: Component list) : unit =
    let entry : Y.Map<obj> = Y.Map.Create ()
    (doc.getMap "surfaces" : Y.Map<obj>).set (surfaceId, box entry) |> ignore
    entry.set ("catalog", box Codec.BasicCatalogId) |> ignore
    entry.set ("components", box (SyncedStateSync.componentsText (components |> List.map (fun c -> c.Id, c) |> Map.ofList))) |> ignore

let private syncBoth (a: Y.Doc) (b: Y.Doc) =
    Y.applyUpdate (b, Y.encodeStateAsUpdate a)
    Y.applyUpdate (a, Y.encodeStateAsUpdate b)

let private branches (names: string list) : Json = JArray (names |> List.map JString)

let private syncTests =
    testList "Doc" [
        testCase "an agent's surface reaches a peer's model through the doc" <| fun () ->
            let doc = Y.Doc.Create ()
            let p = Harness.run (Client.makeProgram Client.Ports.offline doc (ClientModel.init (peer "ada" "Ada")))
            drawOnto doc "ask" choiceComponents
            Expect.equal (p.Model ()).Synced.Surfaces (Map.ofList [ "ask", choiceSurface [] ]) "the model holds the surface the doc says"

        testCase "an answer reaches the doc as the surface's data" <| fun () ->
            let doc = Y.Doc.Create ()
            let p = Harness.run (Client.makeProgram Client.Ports.offline doc (ClientModel.init (peer "ada" "Ada")))
            drawOnto doc "ask" choiceComponents
            p.Dispatch (user (EditSurfaceMsg ("ask", "/choice", branches [ "main" ])))
            Expect.equal
                ((SyncedStateSync.ofDoc doc).Surfaces |> Map.tryFind "ask" |> Option.map (fun s -> s.DataModel))
                (Some (JObject [ "choice", branches [ "main" ] ]))
                "a fresh read of the doc carries the answer"

        // The reason the data model is a root of its own, keyed per field: one surface asked of
        // two people is answered by both of them.
        testCase "two people answering different fields of one surface both keep their answers" <| fun () ->
            let docA = Y.Doc.Create ()
            let docB = Y.Doc.Create ()
            let ada = Harness.run (Client.makeProgram Client.Ports.offline docA (ClientModel.init (peer "ada" "Ada")))
            let ivy = Harness.run (Client.makeProgram Client.Ports.offline docB (ClientModel.init (peer "ivy" "Ivy")))
            drawOnto docA "ask" choiceComponents
            syncBoth docA docB
            ada.Dispatch (user (EditSurfaceMsg ("ask", "/choice", branches [ "dev" ])))
            ivy.Dispatch (user (EditSurfaceMsg ("ask", "/note", JString "after lunch")))
            syncBoth docA docB
            Expect.equal
                ((SyncedStateSync.ofDoc docA).Surfaces |> Map.tryFind "ask" |> Option.map (fun s -> s.DataModel))
                (Some (JObject [ "choice", branches [ "dev" ]; "note", JString "after lunch" ]))
                "both fields, merged"

        testCase "a surface whose components do not decode is left out" <| fun () ->
            let doc = Y.Doc.Create ()
            let entry : Y.Map<obj> = Y.Map.Create ()
            (doc.getMap "surfaces" : Y.Map<obj>).set ("garbled", box entry) |> ignore
            entry.set ("catalog", box Codec.BasicCatalogId) |> ignore
            entry.set ("components", box "[{\"id\":\"root\",\"component\":\"NoSuchThing\"}]") |> ignore
            Expect.equal (SyncedStateSync.ofDoc doc).Surfaces Map.empty "nothing to draw, and nothing else lost"

        testCase "an answer to a surface that is gone is left out" <| fun () ->
            let doc = Y.Doc.Create ()
            (doc.getMap "surfaceData" : Y.Map<obj>).set (SyncedStateSync.SurfaceDataKey.make "gone" "choice", box "[\"main\"]") |> ignore
            Expect.equal (SyncedStateSync.ofDoc doc).Surfaces Map.empty "no surface conjured from its data"

        // The key's field is a JSON pointer token, so a field with a slash in it still splits
        // from the surface it belongs to, whatever the surface is called.
        testCase "a data key splits back into its surface and field" <| fun () ->
            Expect.equal
                (SyncedStateSync.SurfaceDataKey.parse (SyncedStateSync.SurfaceDataKey.make "deploy/ask" "a/b~c"))
                (Some ("deploy/ask", "a/b~c"))
                "the surface and the field, as they were"
    ]

let private withSurface (surface: Surface) : ClientModel =
    let init = ClientModel.init (peer "ada" "Ada")
    { init with Synced = { init.Synced with Surfaces = Map.ofList [ "ask", surface ] } }

let private modelTests =
    testList "Model" [
        testCase "an answer to a surface that is gone changes nothing" <| fun () ->
            let model = withSurface (choiceSurface [])
            Expect.equal
                (step (EditSurfaceMsg ("gone", "/choice", branches [ "main" ])) model).Synced
                model.Synced
                "nowhere to put it"
    ]

/// The opening tag of the element carrying `hook`, so an assertion reads that element's own
/// attributes rather than the page's.
let private tagWith (hook: string) (html: string) : string =
    match html.IndexOf hook with
    | -1 -> failwithf "no element carries %s" hook
    | at ->
        let start = html.LastIndexOf ('<', at)
        html.Substring (start, html.IndexOf ('>', at) - start + 1)

let private viewTests =
    testList "View" [
        testCase "an agent's surface is drawn" <| fun () ->
            Expect.stringContains (render (withSurface (choiceSurface []))) "data-surface=\"ask\"" "the surface is on the page"

        testCase "every option of a choice is a control" <| fun () ->
            let page = render (withSurface (choiceSurface []))
            let options = [ "main"; "dev" ] |> List.map (fun v -> tagWith (sprintf "data-surface-choice=\"%s\"" v) page)
            Expect.isTrue (options |> List.forall (fun tag -> tag.StartsWith "<button")) "each option is a button"

        testCase "a chosen option says it is chosen" <| fun () ->
            let page = render (withSurface (choiceSurface [ "choice", branches [ "dev" ] ]))
            Expect.stringContains (tagWith "data-surface-choice=\"dev\"" page) "aria-checked=\"true\"" "dev is checked"

        testCase "a button whose checks fail is not offered as ready" <| fun () ->
            let page = render (withSurface (choiceSurface []))
            Expect.stringContains (tagWith "data-surface-component=\"submit\"" page) "aria-disabled=\"true\"" "nothing chosen yet"

        testCase "a button whose checks pass is ready" <| fun () ->
            let page = render (withSurface (choiceSurface [ "choice", branches [ "main" ] ]))
            Expect.stringContains (tagWith "data-surface-component=\"submit\"" page) "aria-disabled=\"false\"" "one chosen"

        testCase "a component this app does not draw is said rather than dropped" <| fun () ->
            let video = plain "root" (ComponentKind.Video (Literal "https://example.com/a.mp4"))
            Expect.stringContains
                (render (withSurface (surfaceOf [ video ] [])))
                "data-surface-unsupported=\"Video\""
                "the hole is named"

        testCase "an image artifact is drawn as the conversation draws one" <| fun () ->
            let image = plain "root" (ComponentKind.Image (Literal "file:///artifacts/a.png/0000-abc123", None, None, None))
            let page = render (withSurface (surfaceOf [ image ] []))
            Expect.stringContains page "<img" "a picture"
            Expect.stringContains page "data-content=\"artifacts/a.png/0000-abc123\"" "that the pane opens"
            Expect.isFalse (page.Contains "data-surface-unsupported") "and no hole"

        testCase "an image from anywhere else is a named hole" <| fun () ->
            let image = plain "root" (ComponentKind.Image (Literal "https://example.com/a.png", None, None, None))
            Expect.stringContains
                (render (withSurface (surfaceOf [ image ] [])))
                "data-surface-unsupported=\"Image\""
                "the hole is named"

        testCase "an option with an image artifact is a picture tile that chooses" <| fun () ->
            let option value image = { Label = Literal value; Value = value; Image = image }
            let picker =
                plain "root" (ComponentKind.ChoicePicker (
                    None,
                    None,
                    [ option "a" (Some "file:///artifacts/a.png/0000-abc123"); option "b" None ],
                    None,
                    Bound "/choice",
                    None,
                    None,
                    []))
            let page = render (withSurface (surfaceOf [ picker ] [ "choice", branches [ "a" ] ]))
            let tile = tagWith "data-surface-choice=\"a\"" page
            Expect.stringContains tile "aria-checked=\"true\"" "the tile says it is chosen"
            Expect.stringContains page "<img" "with its picture"
            Expect.isFalse (tile.Contains "data-content=") "the choosing button does not also open"
            Expect.stringContains page "data-content=\"artifacts/a.png/0000-abc123\"" "a sibling control opens it in the pane"

        testCase "a picker that names a gallery draws its pictures as tiles" <| fun () ->
            let chart = ContentRef.create "artifacts/chart.png/0000-ab12cd" |> Result.defaultWith failwith
            let name = Yession.Domain.Artifacts.GalleryName.create "options" |> Result.defaultWith failwith
            let galleries =
                Yession.Domain.Artifacts.Galleries.apply
                    { Yession.Domain.Artifacts.GalleryEdited.Name = name
                      Yession.Domain.Artifacts.GalleryEdited.Added = [ chart ]
                      Yession.Domain.Artifacts.GalleryEdited.Removed = [] }
                    Yession.Domain.Artifacts.Galleries.empty
            let picker =
                plain "root" (ComponentKind.ChoicePicker (None, None, [], Some "options", Bound "/choice", None, None, []))
            let page = render { withSurface (surfaceOf [ picker ] []) with Galleries = galleries }
            let tile = tagWith "data-surface-choice=\"artifacts/chart.png/0000-ab12cd\"" page
            Expect.stringContains page "chart.png" "labelled by the file's name"
            Expect.stringContains tile "role=\"radio\"" "a tile that chooses"
            Expect.stringContains page "<img" "with its picture"

        // The launch card's `Sent`, for a surface: the pressed button holds and says so in its
        // own box, and nothing else on the surface takes a press until the session answers.
        testCase "a button whose answer is on its way holds, and the rest of the surface stands still" <| fun () ->
            let model = withSurface (choiceSurface [ "choice", branches [ "main" ] ])
            let sent = Yession.Domain.Link.PressSurfaceButton ("ask", "submit", "")
            let page = render { model with Asked = Map.ofList [ Yession.Domain.RequestId.fresh (), sent ] }
            let submit = tagWith "data-surface-component=\"submit\"" page
            Expect.stringContains submit "aria-busy=\"true\"" "the press holds"
            Expect.stringContains submit "aria-disabled=\"false\"" "held, not waiting"
            Expect.stringContains page Dom.Text.surfaceSending "it says the answer is on its way"
            Expect.stringContains (tagWith "data-surface-choice=\"dev\"" page) "aria-disabled=\"true\"" "a choice takes no press meanwhile"
            Expect.isFalse ((tagWith Dom.Hooks.surfaceFold page).Contains "aria-disabled") "putting it away answers nothing, so it still can be"

        testCase "a surface with nothing on its way holds nothing" <| fun () ->
            let page = render (withSurface (choiceSurface [ "choice", branches [ "main" ] ]))
            Expect.stringContains (tagWith "data-surface-component=\"submit\"" page) "aria-busy=\"false\"" "nothing held"
            Expect.stringContains (tagWith "data-surface-choice=\"dev\"" page) "aria-disabled=\"false\"" "choices take a press"

        testCase "a dismissal on its way holds the put-away line's dismiss" <| fun () ->
            let model = withSurface (choiceSurface [ "choice", branches [ "main" ] ])
            let page =
                render
                    { model with
                        FoldedSurfaces = Set.singleton "ask"
                        Asked = Map.ofList [ Yession.Domain.RequestId.fresh (), Yession.Domain.Link.DismissSurface "ask" ] }
            let dismiss = tagWith Dom.Hooks.surfaceDismiss page
            Expect.stringContains dismiss "aria-busy=\"true\"" "the dismiss holds"
            Expect.stringContains dismiss "aria-disabled=\"true\"" "and takes no second press"

        // An empty required field is not answered yet, which the button already says by
        // waiting; only an answer can be wrong.
        testCase "a field says what is wrong only once it holds an answer" <| fun () ->
            let field =
                plain "root" (ComponentKind.TextField (Literal "Ticket", Some (Bound "/ticket"), None, Some "^\\d{5}$", []))
            let empty = render (withSurface (surfaceOf [ field ] []))
            Expect.isFalse (empty.Contains "does not match") "nothing wrong yet"
            Expect.isFalse (empty.Contains "aria-invalid=\"true\"") "and not marked invalid"
            let wrong = render (withSurface (surfaceOf [ field ] [ "ticket", JString "12" ]))
            Expect.stringContains wrong "does not match" "a wrong answer says so"
            Expect.stringContains wrong "aria-invalid=\"true\"" "and is marked invalid"

        // The band is the card, so a card at the root draws its child in its place.
        testCase "a card at the root is drawn as the surface itself" <| fun () ->
            let components =
                [ plain "root" (ComponentKind.Card "body")
                  plain "body" (ComponentKind.Text (Literal "Ready?", None)) ]
            let page = render (withSurface (surfaceOf components []))
            Expect.stringContains page "Ready?" "its content is drawn"
            Expect.isFalse (page.Contains "data-surface-component=\"root\"") "with no box of its own"

        // As the card's START is: the question can scroll past the band's cap, its answer cannot.
        testCase "a column ending in a row of buttons pins that row under what scrolls" <| fun () ->
            let components =
                [ plain "root" (ComponentKind.Column (Static [ "question"; "actions" ], None, None))
                  plain "question" (ComponentKind.Text (Literal "Ready?", None))
                  plain "actions" (ComponentKind.Row (Static [ "go" ], None, None))
                  plain "go" (ComponentKind.Button ("goLabel", None, Action.Event ("go", []), []))
                  plain "goLabel" (ComponentKind.Text (Literal "Go", None)) ]
            let page = render (withSurface (surfaceOf components []))
            let pinned = page.IndexOf "data-surface-actions"
            Expect.isTrue (pinned > page.IndexOf "Ready?") "the actions follow the question"
            Expect.isTrue (pinned < page.IndexOf "data-surface-component=\"go\"") "and hold the button"

        testCase "a column ending in a lone primary button pins it" <| fun () ->
            let page = render (withSurface (choiceSurface []))
            let pinned = page.IndexOf "data-surface-actions"
            Expect.isTrue (pinned > page.IndexOf "data-surface-component=\"choice\"") "the actions follow the choice"
            Expect.isTrue (pinned < page.IndexOf "data-surface-component=\"submit\"") "and hold the submit"

        testCase "a column ending in a lone button that is not primary pins nothing" <| fun () ->
            let components =
                [ plain "root" (ComponentKind.Column (Static [ "question"; "go" ], None, None))
                  plain "question" (ComponentKind.Text (Literal "Ready?", None))
                  plain "go" (ComponentKind.Button ("goLabel", None, Action.Event ("go", []), []))
                  plain "goLabel" (ComponentKind.Text (Literal "Go", None)) ]
            Expect.isFalse ((render (withSurface (surfaceOf components []))).Contains "data-surface-actions") "a lone plain button is content"

        testCase "a surface whose root has not arrived is not drawn" <| fun () ->
            let rootless = choiceComponents |> List.filter (fun c -> c.Id <> "root")
            Expect.isFalse
                ((render (withSurface (surfaceOf rootless []))).Contains "data-surface=\"ask\"")
                "nothing to answer yet"
    ]

/// One component of every kind the catalog has, to hold the tool's list against the renderer.
let private everyKind : ComponentKind list =
    let text = Literal "x"
    [ ComponentKind.Text (text, None)
      ComponentKind.Image (Literal "file:///artifacts/a.png/0000-abc123", None, None, None)
      ComponentKind.Icon (IconSource.Named "home")
      ComponentKind.Video text
      ComponentKind.AudioPlayer (text, None)
      ComponentKind.Row (Static [], None, None)
      ComponentKind.Column (Static [], None, None)
      ComponentKind.List (Static [], None, None)
      ComponentKind.Card "c"
      ComponentKind.Tabs []
      ComponentKind.Modal ("a", "b")
      ComponentKind.Divider None
      ComponentKind.Button ("c", None, Action.Event ("e", []), [])
      ComponentKind.TextField (text, None, None, None, [])
      ComponentKind.CheckBox (text, Literal false, [])
      ComponentKind.ChoicePicker (None, None, [], None, Literal [], None, None, [])
      ComponentKind.Slider (None, None, 1.0, Literal 0.0, [])
      ComponentKind.DateTimeInput (text, None, None, None, None, None, []) ]

/// What the agent's call answers, run against a doc.
let private show (doc: Y.Doc) (messages: string) : Async<string> =
    async {
        let _, body = Yession.Session.SurfaceTool.tool (SyncedStateSync.applySurfaceMessages doc)
        match! body (sprintf "{\"messages\":%s}" messages) with
        | Ok answer -> return answer.Text
        | Error e -> return failwithf "the call did not happen: %s" e
    }

let private message (body: string) : string = sprintf "{\"version\":\"v0.9.1\",%s}" body

let private create (id: string) : string =
    message (sprintf "\"createSurface\":{\"surfaceId\":\"%s\",\"catalogId\":\"%s\"}" id Codec.BasicCatalogId)

let private surfacesIn (doc: Y.Doc) = (SyncedStateSync.ofDoc doc).Surfaces

let private toolTests =
    testList "Tool" [
        testCase "the tool lists exactly the components the app draws" <| fun () ->
            Expect.equal
                (everyKind |> List.filter SurfaceView.draws |> List.map SurfaceView.kindName |> List.sort)
                (List.sort Yession.Session.SurfaceTool.drawnNames)
                "the description and the refusal go by the same answer"

        // The example is what an agent copies, so it has to be one the session takes.
        testCaseAsync "the choice example in the description puts a question in front of everybody" <| async {
            let doc = Y.Doc.Create ()
            let ada = Harness.run (Client.makeProgram Client.Ports.offline doc (ClientModel.init (peer "ada" "Ada")))
            let! said = show doc Yession.Session.SurfaceTool.example
            Expect.stringContains said "applied 3 messages" "all three applied"
            let page = render (ada.Model ())
            Expect.stringContains page "data-surface=\"pick\"" "a peer draws it"
            Expect.stringContains (tagWith "data-surface-choice=\"release/2.4\"" page) "aria-checked=\"false\"" "with its choices, none taken"
            Expect.stringContains (tagWith "data-surface-component=\"go\"" page) "aria-disabled=\"true\"" "and the button waits for one"
        }

        testCaseAsync "a component the app does not draw is refused, and nothing is written" <| async {
            let doc = Y.Doc.Create ()
            let image = message "\"updateComponents\":{\"surfaceId\":\"s\",\"components\":[{\"id\":\"root\",\"component\":\"Image\",\"url\":\"https://example.com/a.png\"}]}"
            let! said = show doc (sprintf "[%s,%s]" (create "s") image)
            Expect.stringContains said "REFUSED" "refused"
            Expect.stringContains said "Image (root)" "naming the component"
            Expect.stringContains said "ChoicePicker" "and what it may use instead"
            Expect.equal (surfacesIn doc) Map.empty "the createSurface before it did not land either"
        }

        testCaseAsync "a message that does not apply refuses the whole call" <| async {
            let doc = Y.Doc.Create ()
            let elsewhere = message "\"deleteSurface\":{\"surfaceId\":\"other\"}"
            let! said = show doc (sprintf "[%s,%s]" (create "s") elsewhere)
            Expect.stringContains said "there is no surface 'other'" "says which surface is missing"
            Expect.equal (surfacesIn doc) Map.empty "and wrote nothing"
        }

        testCaseAsync "something that is not an A2UI message is refused by its place in the list" <| async {
            let doc = Y.Doc.Create ()
            let! said = show doc (sprintf "[%s,{\"hello\":1}]" (create "s"))
            Expect.stringContains said "message 2 is not an A2UI v0.9.1 message" "names the second"
        }

        // The agent revises a question people are already answering: it moves the field it
        // names, and the answers it did not name stay where people put them.
        testCaseAsync "the agent's data update keeps the answers it did not name" <| async {
            let doc = Y.Doc.Create ()
            let ada = Harness.run (Client.makeProgram Client.Ports.offline doc (ClientModel.init (peer "ada" "Ada")))
            let! _ = show doc Yession.Session.SurfaceTool.example
            ada.Dispatch (user (EditSurfaceMsg ("pick", "/note", JString "after lunch")))
            let! _ = show doc (sprintf "[%s]" (message "\"updateDataModel\":{\"surfaceId\":\"pick\",\"path\":\"/choice\",\"value\":[\"main\"]}"))
            Expect.equal
                (surfacesIn doc |> Map.tryFind "pick" |> Option.map (fun s -> s.DataModel))
                (Some (JObject [ "choice", branches [ "main" ]; "note", JString "after lunch" ]))
                "both, in the doc everyone reads"
        }

        testCaseAsync "deleteSurface takes the surface and its answers out of the doc" <| async {
            let doc = Y.Doc.Create ()
            let! _ = show doc Yession.Session.SurfaceTool.example
            let! said = show doc (sprintf "[%s]" (message "\"deleteSurface\":{\"surfaceId\":\"pick\"}"))
            Expect.stringContains said "applied 1 message." "applied"
            Expect.equal (surfacesIn doc) Map.empty "no surface"
            Expect.isFalse
                ((doc.getMap "surfaceData" : Y.Map<obj>).has (SyncedStateSync.SurfaceDataKey.make "pick" "choice"))
                "and no answer left behind"
        }
    ]

let private ada = Yession.Domain.Principal.Peer (Yession.Domain.PeerId.create "ada" |> expect)
let private messageId = Yession.Domain.MessageId.create "m1" |> expect

/// What the session records when Ada presses `go` on the example's surface.
let private answered : Yession.Domain.Surfaces.SurfaceActionTaken =
    { MessageId = messageId
      SurfaceId = "pick"
      Component = "go"
      Name = "submit"
      Context = "{\"choice\":[\"main\"]}"
      Responses = [ "main" ]
      Asked = [ "Which branch should I rebase onto?" ]
      By = ada }

/// What the session records when Ada dismisses the example's surface.
let private dismissed : Yession.Domain.Surfaces.SurfaceDismissed =
    { MessageId = messageId
      SurfaceId = "pick"
      Title = Some "Which branch should I rebase onto?"
      Asked = [ "Which branch should I rebase onto?" ]
      By = ada }

/// A form whose options read differently from their values, with a field and a box beside the
/// choice, and two buttons: one that sends all three, and one that sends nothing.
let private formSurface (data: (string * Json) list) : Surface =
    surfaceOf
        [ plain
              "choice"
              (ComponentKind.ChoicePicker (
                  None,
                  Some ChoiceVariant.MultipleSelection,
                  [ { Label = Literal "Guard regex"; Value = "regex"; Image = None }; { Label = Literal "Draw chips"; Value = "chips"; Image = None } ],
                  None,
                  Bound "/choice",
                  None,
                  None,
                  []
              ))
          plain "note" (ComponentKind.TextField (Literal "Why", Some (Bound "/note"), None, None, []))
          plain "urgent" (ComponentKind.CheckBox (Literal "Do it today", Bound "/urgent", []))
          plain "sendLabel" (ComponentKind.Text (Literal "Send", None))
          plain
              "send"
              (ComponentKind.Button (
                  "sendLabel",
                  None,
                  Action.Event ("send", [ "choice", Bound "/choice"; "note", Bound "/note"; "urgent", Bound "/urgent"; "kind", Literal (JString "form") ]),
                  []
              ))
          plain "skipLabel" (ComponentKind.Text (Literal "Not now", None))
          plain "skip" (ComponentKind.Button ("skipLabel", None, Action.Event ("skip", []), [])) ]
        data

let private projectionTests =
    testList "Text projection" [
        testCase "an answer reads as the labels the person saw, the field by its label, and a ticked box by its" <| fun () ->
            let surface = formSurface [ "choice", branches [ "regex"; "chips" ]; "note", JString "both slow"; "urgent", JBool true ]
            Expect.equal
                (Project.responses (Map.ofList [ "f", surface ]) "f" "send" "")
                [ "Guard regex"; "Draw chips"; "Why: both slow"; "Do it today" ]
                "no values, no JSON, and the agent's own literal is not an answer"

        testCase "an empty field and an unticked box answer nothing" <| fun () ->
            let surface = formSurface [ "choice", branches [ "regex" ]; "note", JString ""; "urgent", JBool false ]
            Expect.equal (Project.responses (Map.ofList [ "f", surface ]) "f" "send" "") [ "Guard regex" ] "only the choice"

        testCase "a button that carries no answer answers with its caption" <| fun () ->
            Expect.equal (Project.responses (Map.ofList [ "f", formSurface [] ]) "f" "skip" "") [ "Not now" ] "what was pressed"

        testCase "a value no input holds reads as itself" <| fun () ->
            let row = plain "approve" (ComponentKind.Button ("label", None, Action.Event ("approve", [ "name", Bound "name" ]), []))
            let surface = surfaceOf [ row ] [ "items", JArray [ JObject [ "name", JString "a" ]; JObject [ "name", JString "b" ] ] ]
            Expect.equal (Project.responses (Map.ofList [ "l", surface ]) "l" "approve" "/items/1") [ "b" ] "the item's name, as text"

        testCase "one answer is on the line after the verb" <| fun () ->
            Expect.equal
                (Act.deed (Act.SurfaceActionTaken answered) |> Yession.Domain.Phrase.said)
                "responded main"
                "the answer itself"

        testCase "several answers are counted on the line and listed under it" <| fun () ->
            let many = { answered with Responses = [ "Guard regex"; "Draw chips" ] }
            Expect.equal (Act.deed (Act.SurfaceActionTaken many) |> Yession.Domain.Phrase.said) "responded with 2 answers" "counted"
            Expect.equal
                (Act.particulars (Act.SurfaceActionTaken many) |> List.map Yession.Domain.Phrase.said)
                [ "Guard regex"
                  "Draw chips"
                  "asked “Which branch should I rebase onto?”"
                  "event submit on surface pick with context {\"choice\":[\"main\"]}" ]
                "each answer, then the question, then what the agent acts on"

        testCase "the timeline unfolds several answers as a list, and keeps them off the line" <| fun () ->
            let many = { answered with Responses = [ "Guard regex"; "Draw chips" ] }
            let item : ConversationItem =
                { MessageId = messageId
                  Author = Yession.Domain.Principal.toActor ada
                  Content = ItemContent.Act (Act.SurfaceActionTaken many)
                  Status = ConversationItemStatus.Complete
                  Offset = Yession.Domain.EventOffset.create 1L |> expect
                  Woke = None
                  CausedBy = None }
            let model = ClientModel.init (peer "ada" "Ada")
            let model =
                { model with
                    Link = SessionLink.Current
                    Session = Some (Yession.Domain.SessionId.create "demo-session" |> expect)
                    // Somebody spoke first: before that, the whole timeline is the shut startup.
                    Conversation = { model.Conversation with Recent = [ item; { item with MessageId = Yession.Domain.MessageId.create "msg-opening" |> expect; Author = Yession.Domain.Principal.toActor ada; Content = ItemContent.Message "go"; Offset = Yession.Domain.EventOffset.zero } ] } }
            let line = Support.render model
            Expect.stringContains line "with 2 answers" "the line counts them"
            Expect.isFalse (line.Contains "data-surface-responses") "and the list waits in the fold"
            let opened = Support.behindFold (FoldKey.Act messageId) model
            let list = opened.Substring (opened.IndexOf "data-surface-responses")
            Expect.stringContains list "Guard regex" "the first answer"
            Expect.stringContains list "Draw chips" "and the second"
    ]

let private pressTests =
    testList "Press" [
        testCase "a button whose checks fail sends nothing, and says why" <| fun () ->
            Expect.equal
                (Surfaces.press (Map.ofList [ "ask", choiceSurface [] ]) "ask" "submit" "")
                (Error "Pick at least one branch.")
                "the check's own message"

        testCase "a ready button sends its event with the context read now" <| fun () ->
            Expect.equal
                (Surfaces.press (Map.ofList [ "ask", choiceSurface [ "choice", branches [ "dev" ] ] ]) "ask" "submit" "")
                (Ok ("submit", [ "choice", branches [ "dev" ] ]))
                "the name and what the picker holds"

        testCase "something that is not a button is not pressed" <| fun () ->
            Expect.isError (Surfaces.press (Map.ofList [ "ask", choiceSurface [] ]) "ask" "question" "") "a Text"

        testCase "a button on a surface that is gone is not pressed" <| fun () ->
            Expect.equal
                (Surfaces.press Map.empty "ask" "submit" "")
                (Error "there is no surface 'ask'")
                "the surface named"

        // A button stamped from a template reads its context under the item it was drawn for,
        // which is how one surface lists several things to approve, each with its own button.
        testCase "a button in a template reads relative paths under its item" <| fun () ->
            let row =
                plain "approve" (ComponentKind.Button ("label", None, Action.Event ("approve", [ "name", Bound "name" ]), []))
            let surface =
                surfaceOf [ row ] [ "items", JArray [ JObject [ "name", JString "a" ]; JObject [ "name", JString "b" ] ] ]
            Expect.equal
                (Surfaces.press (Map.ofList [ "list", surface ]) "list" "approve" "/items/1")
                (Ok ("approve", [ "name", JString "b" ]))
                "the second item's name"

        testCaseAsync "the session records the answer as the doc holds it" <| async {
            let doc = Y.Doc.Create ()
            let! _ = show doc Yession.Session.SurfaceTool.example
            let p = Harness.run (Client.makeProgram Client.Ports.offline doc (ClientModel.init (peer "ada" "Ada")))
            p.Dispatch (user (EditSurfaceMsg ("pick", "/choice", branches [ "main" ])))
            Expect.equal
                (Yession.Session.SurfaceTool.answer (surfacesIn doc) messageId ada "pick" "go" "")
                (Ok answered)
                "the example's button, carrying the choice as JSON"
        }

        testCase "an answer owes the agent a turn, as whoever pressed" <| fun () ->
            Expect.equal
                (AgentWake.pendingReason [ Yession.Domain.SessionEvent.SurfaceActionTaken answered ])
                (Some (SurfaceAnswered "pick", ada))
                "owed to Ada"

        testCase "an answer is the agent's to read in the timeline" <| fun () ->
            Expect.equal
                (Act.sentence (Act.SurfaceActionTaken answered) |> Yession.Domain.Phrase.said)
                "responded main (asked “Which branch should I rebase onto?”; event submit on surface pick with context {\"choice\":[\"main\"]})"
                "the answer as people read it, the question it answered, then what the agent acts on"

        testCase "an answer on the wire is the shape it will always be" <| fun () ->
            let pinned =
                """{"type":"surfaceActionTaken","payload":{"messageId":"m1","surfaceId":"pick","component":"go","name":"submit","context":"{\"choice\":[\"main\"]}","responses":["main"],"asked":["Which branch should I rebase onto?"],"by":{"kind":"peer","peerId":"ada"}}}"""
            Expect.equal
                (Yession.Codecs.Codec.fromString Yession.App.Codecs.Events.sessionEvent pinned)
                (Ok (Yession.Domain.SessionEvent.SurfaceActionTaken answered))
                "the durable form decodes to the event"

        // Recorded before the event kept its responses. The surface is long gone, so there are
        // no labels; the context's values are the next best thing, and still not JSON.
        testCase "an answer recorded before responses reads as its values" <| fun () ->
            let older =
                """{"type":"surfaceActionTaken","payload":{"messageId":"m1","surfaceId":"pick","component":"go","name":"submit","context":"{\"choice\":[\"regex\"]}","by":{"kind":"peer","peerId":"ada"}}}"""
            match Yession.Codecs.Codec.fromString Yession.App.Codecs.Events.sessionEvent older with
            | Ok (Yession.Domain.SessionEvent.SurfaceActionTaken a) -> Expect.equal a.Responses [ "regex" ] "the value, as text"
            | other -> failwithf "expected an answer, got %A" other

        // The surface is gone when the log is read back, so what the log does not keep is lost.
        testCase "the log gives back an answer with the question that it was written with" <| fun () ->
            let codec = Yession.App.Codecs.Events.sessionEvent
            let written = Yession.Domain.SessionEvent.SurfaceActionTaken answered
            Expect.equal (Yession.Codecs.Codec.fromString codec (Yession.Codecs.Codec.toString codec written)) (Ok written) "round-trip"

        testCase "the log gives back a dismissal with the question that it was written with" <| fun () ->
            let codec = Yession.App.Codecs.Events.sessionEvent
            let written = Yession.Domain.SessionEvent.SurfaceDismissed dismissed
            Expect.equal (Yession.Codecs.Codec.fromString codec (Yession.Codecs.Codec.toString codec written)) (Ok written) "round-trip"

        // Most of the answers in the logs that exist.
        testCase "an answer recorded before the question was kept reads as it did" <| fun () ->
            let older =
                """{"type":"surfaceActionTaken","payload":{"messageId":"m1","surfaceId":"pick","component":"go","name":"submit","context":"{\"choice\":[\"main\"]}","responses":["main"],"by":{"kind":"peer","peerId":"ada"}}}"""
            Expect.equal
                (Yession.Codecs.Codec.fromString Yession.App.Codecs.Events.sessionEvent older)
                (Ok (Yession.Domain.SessionEvent.SurfaceActionTaken { answered with Asked = [] }))
                "the answer, with nothing said of a question that nobody kept"

        testCase "an answer with no question says nothing about one" <| fun () ->
            Expect.equal
                (Act.sentence (Act.SurfaceActionTaken { answered with Asked = [] }) |> Yession.Domain.Phrase.said)
                "responded main (event submit on surface pick with context {\"choice\":[\"main\"]})"
                "the answer and what the agent acts on"

        testCase "a turn woken by an answer round-trips" <| fun () ->
            let started =
                Yession.Domain.SessionEvent.AgentTurnStarted
                    { AgentTurnId = Yession.Domain.AgentTurnId.create "t1" |> expect
                      Cause = TurnCause.Woke (SurfaceAnswered "pick") }
            let codec = Yession.App.Codecs.Events.sessionEvent
            Expect.equal
                (Yession.Codecs.Codec.fromString codec (Yession.Codecs.Codec.toString codec started))
                (Ok started)
                "round-trip"

        testCase "a press round-trips as a command" <| fun () ->
            let codec = Yession.App.Codecs.Frames.session Yession.Codecs.Codec.string
            let frame =
                Yession.Domain.Link.Command (
                    Yession.Domain.Link.Request (
                        Yession.Domain.RequestId.fresh (),
                        Yession.Domain.Link.PressSurfaceButton ("pick", "go", "/items/1")))
            Expect.equal
                (Yession.Codecs.Codec.fromString codec (Yession.Codecs.Codec.toString codec frame))
                (Ok frame)
                "round-trip"

        testCase "pressing a ready button asks the session" <| fun () ->
            let model = withSurface (choiceSurface [ "choice", branches [ "main" ] ])
            Expect.equal
                (ClientModel.update (PressSurfaceMsg ("ask", "submit", "")) model |> snd)
                [ ClientEffect.PressSurface ("ask", "submit", "") ]
                "one request, naming the button"
    ]

let private dismissTests =
    testList "Dismiss" [
        testCase "every surface can be put away and dismissed, whatever buttons the agent drew" <| fun () ->
            let model = withSurface (surfaceOf [ plain "root" (ComponentKind.Text (Literal "No buttons here", None)) ] [])
            Expect.isTrue ((tagWith Dom.Hooks.surfaceFold (render model)).StartsWith "<button") "a × of the app's own"
            let folded = render (step (FoldSurfaceMsg "ask") model)
            Expect.isTrue ((tagWith Dom.Hooks.surfaceDismiss folded).StartsWith "<button") "and a dismiss on its line"

        testCase "dismissing asks the session" <| fun () ->
            Expect.equal
                (ClientModel.update (DismissSurfaceMsg "ask") (withSurface (choiceSurface [])) |> snd)
                [ ClientEffect.DismissSurface "ask" ]
                "one request, naming the surface"

        testCase "a dismissal round-trips as a command" <| fun () ->
            let codec = Yession.App.Codecs.Frames.session Yession.Codecs.Codec.string
            let frame =
                Yession.Domain.Link.Command (
                    Yession.Domain.Link.Request (Yession.Domain.RequestId.fresh (), Yession.Domain.Link.DismissSurface "pick"))
            Expect.equal
                (Yession.Codecs.Codec.fromString codec (Yession.Codecs.Codec.toString codec frame))
                (Ok frame)
                "round-trip"

        testCase "a surface's title is its first line of text, not a button's caption" <| fun () ->
            let surface =
                surfaceOf
                    [ plain "root" (ComponentKind.Column (Static [ "go"; "card" ], None, None))
                      plain "goLabel" (ComponentKind.Text (Literal "Go", None))
                      plain "go" (ComponentKind.Button ("goLabel", None, Action.Event ("go", []), []))
                      plain "card" (ComponentKind.Card "q")
                      plain "q" (ComponentKind.Text (Literal "Ship it?", None)) ]
                    []
            Expect.equal (Project.title (Map.ofList [ "s", surface ]) "s") (Some "Ship it?") "the question in the card"

        testCase "a surface that says nothing has no title" <| fun () ->
            Expect.equal (Project.title (Map.ofList [ "f", formSurface [] ]) "f") None "no root, nothing drawn"

        testCase "what a surface asks is each line of its text, in the order that it is drawn" <| fun () ->
            let surface =
                surfaceOf
                    [ plain "root" (ComponentKind.Column (Static [ "h"; "card"; "go" ], None, None))
                      plain "go" (ComponentKind.Button ("goLabel", None, Action.Event ("go", []), []))
                      plain "goLabel" (ComponentKind.Text (Literal "Merge", None))
                      plain "card" (ComponentKind.Card "q")
                      plain "q" (ComponentKind.Text (Literal "A merge deploys. Merge it?", None))
                      plain "h" (ComponentKind.Text (Literal "Pull request 373", None)) ]
                    []
            Expect.equal
                (Project.asked (Map.ofList [ "s", surface ]) "s")
                [ "Pull request 373"; "A merge deploys. Merge it?" ]
                "the header and the question, and not the button"

        // The question of a form is often nowhere else, and the answer is only the option.
        testCase "the label of a choice is a part of what the surface asks" <| fun () ->
            let choice =
                ComponentKind.ChoicePicker (
                    Some (Literal "Which shape?"),
                    None,
                    [ { Label = Literal "One log"; Value = "one"; Image = None } ],
                    None,
                    Bound "/shape",
                    None,
                    None,
                    []
                )
            Expect.equal
                (Project.asked (Map.ofList [ "s", surfaceOf [ plain "root" choice ] [] ]) "s")
                [ "Which shape?" ]
                "the label, and not the options"

        testCase "a line that a list draws for each item is asked for each item" <| fun () ->
            let surface =
                surfaceOf
                    [ plain "root" (ComponentKind.List (Template ("row", "/items"), None, None))
                      plain "row" (ComponentKind.Text (Bound "name", None)) ]
                    [ "items", JArray [ JObject [ "name", JString "a" ]; JObject [ "name", JString "b" ] ] ]
            Expect.equal (Project.asked (Map.ofList [ "s", surface ]) "s") [ "a"; "b" ] "each row"

        testCaseAsync "the session records what the surface was about" <| async {
            let doc = Y.Doc.Create ()
            let! _ = show doc Yession.Session.SurfaceTool.example
            Expect.equal
                (Yession.Session.SurfaceTool.dismissal (surfacesIn doc) messageId ada "pick")
                (Ok dismissed)
                "the example's question"
        }

        testCase "a surface that is gone is not dismissed" <| fun () ->
            Expect.equal
                (Yession.Session.SurfaceTool.dismissal Map.empty messageId ada "pick")
                (Error "there is no surface 'pick'")
                "the surface named"

        testCase "a dismissal owes the agent a turn, as whoever dismissed it" <| fun () ->
            Expect.equal
                (AgentWake.pendingReason [ Yession.Domain.SessionEvent.SurfaceDismissed dismissed ])
                (Some (SurfaceAnswered "pick", ada))
                "owed to Ada"

        testCase "a dismissal reads as the question, then the surface the agent named" <| fun () ->
            Expect.equal
                (Act.sentence (Act.SurfaceDismissed dismissed) |> Yession.Domain.Phrase.said)
                "dismissed “Which branch should I rebase onto?” (surface pick, now taken down)"
                "no JSON, and the agent's id for it"
            Expect.equal
                (Act.sentence (Act.SurfaceDismissed { dismissed with Title = None; Asked = [] }) |> Yession.Domain.Phrase.said)
                "dismissed surface pick (now taken down)"
                "the id when there is nothing to quote"

        testCase "a dismissal says what the surface asked beyond its title" <| fun () ->
            let asked = { dismissed with Title = Some "Rebase"; Asked = [ "Rebase"; "Which branch should I rebase onto?" ] }
            Expect.equal
                (Act.sentence (Act.SurfaceDismissed asked) |> Yession.Domain.Phrase.said)
                "dismissed “Rebase” (asked “Which branch should I rebase onto?”; surface pick, now taken down)"
                "the title one time, then the question"

        testCase "a dismissal recorded before the question was kept reads as it did" <| fun () ->
            let older =
                """{"type":"surfaceDismissed","payload":{"messageId":"m1","surfaceId":"pick","title":"Which branch should I rebase onto?","by":{"kind":"peer","peerId":"ada"}}}"""
            Expect.equal
                (Yession.Codecs.Codec.fromString Yession.App.Codecs.Events.sessionEvent older)
                (Ok (Yession.Domain.SessionEvent.SurfaceDismissed { dismissed with Asked = [] }))
                "its title, with nothing said of what nobody kept"

        testCase "a dismissal on the wire is the shape it will always be" <| fun () ->
            let pinned =
                """{"type":"surfaceDismissed","payload":{"messageId":"m1","surfaceId":"pick","title":"Which branch should I rebase onto?","asked":["Which branch should I rebase onto?"],"by":{"kind":"peer","peerId":"ada"}}}"""
            Expect.equal
                (Yession.Codecs.Codec.fromString Yession.App.Codecs.Events.sessionEvent pinned)
                (Ok (Yession.Domain.SessionEvent.SurfaceDismissed dismissed))
                "the durable form decodes to the event"
    ]

let private turnId = Yession.Domain.AgentTurnId.create "t1" |> expect
let private turnStarted =
    Yession.Domain.SessionEvent.AgentTurnStarted { AgentTurnId = turnId; Cause = TurnCause.Woke (SurfaceAnswered "pick") }
let private turnEnded =
    Yession.Domain.SessionEvent.AgentMessageCompleted { AgentTurnId = turnId; MessageId = messageId; Body = "Rebased." }
let private pressed = Yession.Domain.SessionEvent.SurfaceActionTaken answered

let private answeredTests =
    testList "Answered" [
        testCase "an answer waits on the agent from the moment it is recorded" <| fun () ->
            Expect.equal
                (SurfaceAnswers.ofEvents [ pressed ] |> Map.tryFind "pick")
                (Some { AwaitedAnswer.Answer = answered; AwaitedAnswer.Taken = false })
                "Ada's answer, not yet taken up"

        testCase "the turn the answer owes ends the wait" <| fun () ->
            Expect.equal (SurfaceAnswers.ofEvents [ pressed; turnStarted; turnEnded ]) Map.empty "live again"
            Expect.equal
                (SurfaceAnswers.ofEvents
                    [ pressed
                      turnStarted
                      Yession.Domain.SessionEvent.AgentTurnFailed { AgentTurnId = turnId; Reason = "boom"; ProcessEnded = None } ])
                Map.empty
                "a failed turn ends it too"

        // The turn already running did not read the answer; the one it wakes does.
        testCase "an answer given during a turn outlives that turn" <| fun () ->
            let during = SurfaceAnswers.ofEvents [ turnStarted; pressed; turnEnded ]
            Expect.isTrue (Map.containsKey "pick" during) "still waiting after the running turn ends"
            Expect.equal (List.fold SurfaceAnswers.apply during [ turnStarted; turnEnded ]) Map.empty "the next turn ends it"

        testCase "a dismissal leaves nothing waiting" <| fun () ->
            Expect.equal
                (SurfaceAnswers.ofEvents [ pressed; Yession.Domain.SessionEvent.SurfaceDismissed dismissed ])
                Map.empty
                "the surface is gone"

        // Drawn for Ivy, who did not press: what the log says reaches every reader, not only
        // the one whose command was in flight.
        testCase "an answered surface stands still for everyone, and says who answered" <| fun () ->
            let init = ClientModel.init (peer "ivy" "Ivy")
            let model =
                { init with
                    Synced = { init.Synced with Surfaces = Map.ofList [ "pick", choiceSurface [ "choice", branches [ "main" ] ] ] }
                    SurfaceAnswers = SurfaceAnswers.ofEvents [ Yession.Domain.SessionEvent.SurfaceActionTaken { answered with Component = "submit" } ] }
            let page = render model
            let surface = page.Substring (page.IndexOf "data-surface=\"pick\"")
            let submit = tagWith "data-surface-component=\"submit\"" surface
            Expect.stringContains submit "aria-busy=\"true\"" "the button that answered holds"
            Expect.stringContains surface Dom.Text.surfaceAnsweredWord "and says it answered"
            Expect.isFalse (surface.Contains Dom.Text.surfaceSending) "not that anything is on its way"
            Expect.stringContains (tagWith "data-surface-answered" surface) "role=\"status\"" "a status line says who"
            let status = surface.Substring (surface.IndexOf "data-surface-answered")
            Expect.stringContains status $"class=\"{Style.surfaceAwaitingName} {Style.who}\"" "named, as the transcript names an author"
            let pictureOf mark = $"class=\"{Style.cls [ Style.avatarSm; mark ]}\""
            Expect.stringContains status (pictureOf (Entity.actorMark (ClientModel.people model) (Yession.Domain.Principal.toActor ada))) "with their picture"
            Expect.stringContains status (pictureOf Style.agentAvatarWorking) "then the agent's, in a square the same size"
            Expect.stringContains status $"class=\"{Style.agentThinkingSeat}\"" "turning its cube where the diamond stands"
            Expect.stringContains status Dom.Text.surfaceAwaitingAgent "and that it waits on the agent"
            Expect.stringContains status $"class=\"{Style.surfaceAwaitingDot}\"" "a dot between the halves, gone on a phone"
            Expect.stringContains status $"class=\"{Style.surfaceAwaitingAgent}\"" "where the agent's half takes its own line"
            Expect.stringContains (tagWith "data-surface-choice=\"dev\"" surface) "aria-disabled=\"true\"" "no second answer"
            Expect.isFalse ((tagWith Dom.Hooks.surfaceFold surface).Contains "aria-disabled") "but it can still be put away"
            Expect.isFalse (surface.Contains Style.surfaceLeadBar) "no longer waiting on the reader"

        testCase "an unanswered surface says nothing about an answer" <| fun () ->
            let page = render (withSurface (choiceSurface [ "choice", branches [ "main" ] ]))
            Expect.isFalse (page.Contains "data-surface-answered") "no status line"
            Expect.stringContains page Style.surfaceLeadBar "the lead says it waits on the reader"
    ]

/// `model` with `surface` drawn as `surfaceId` beside what it already holds, and a message
/// folded so the client sees it arrive (`ClientModel.asks`).
let private drawn (surfaceId: string) (surface: Surface) (model: ClientModel) : ClientModel =
    { model with Synced = { model.Synced with Surfaces = Map.add surfaceId surface model.Synced.Surfaces } }
    |> step (EditSurfaceMsg ("nothing-here", "/choice", branches []))

let private stackTests =
    testList "Stack" [
        // A surface is a question waiting on the reader like any other, so it stands in the
        // ask slot's stack, in the order the questions came, not the order their ids sort in.
        testCase "surfaces stand in the order they arrived" <| fun () ->
            let model = ClientModel.init (peer "ada" "Ada") |> drawn "zeta" (choiceSurface []) |> drawn "alpha" (choiceSurface [])
            Expect.equal (ClientModel.asks model) [ Ask.Surface "zeta"; Ask.Surface "alpha" ] "first drawn, first"

        testCase "a surface behind the front one is a line, one press away" <| fun () ->
            let page = render (ClientModel.init (peer "ada" "Ada") |> drawn "zeta" (choiceSurface []) |> drawn "alpha" (choiceSurface []))
            Expect.equal
                (page.Contains "data-surface=\"zeta\"", page.Contains "data-ask-line=\"surface:alpha\"")
                (true, true)
                "the oldest is drawn; the newer waits as its line"

        testCase "a surface whose root has not arrived asks nothing yet" <| fun () ->
            let rootless = surfaceOf (choiceComponents |> List.filter (fun c -> c.Id <> "root")) []
            let model = ClientModel.init (peer "ada" "Ada") |> drawn "early" rootless
            Expect.equal (ClientModel.asks model) [] "no question to stand"
    ]

let private foldTests =
    testList "Put away" [
        // As a queued message waits: one line above the composer, for this reader alone.
        testCase "the × puts a surface away to its line above the composer" <| fun () ->
            let model = withSurface (choiceSurface []) |> step (FoldSurfaceMsg "ask")
            Expect.equal (ClientModel.asks model) [] "no longer a card in the slot"
            let page = render model
            Expect.isFalse (page.Contains "data-surface=\"ask\"") "the card is gone"
            let line = page.Substring (page.IndexOf "data-message-queue")
            Expect.stringContains (tagWith "data-surface-folded=\"ask\"" line) "<article" "its line stands in the queue's band"
            Expect.stringContains line "Which branches should I rebase?" "named by its question"
            Expect.equal (ClientModel.update (FoldSurfaceMsg "ask") (withSurface (choiceSurface [])) |> snd) [] "nothing is sent: nobody else is told"

        testCase "pressing its line opens it again, in front" <| fun () ->
            let folded = ClientModel.init (peer "ada" "Ada") |> drawn "zeta" (choiceSurface []) |> drawn "alpha" (choiceSurface []) |> step (FoldSurfaceMsg "alpha")
            let opened, effects = ClientModel.update (UnfoldSurfaceMsg "alpha") folded
            Expect.equal (ClientModel.frontAsk opened) (Some (Ask.Surface "alpha")) "the card in front"
            Expect.isTrue (List.contains (ClientEffect.Move DomMove.FocusAsk) effects) "and the keyboard goes to it"

        testCase "dismissing from its line takes one press" <| fun () ->
            let folded = withSurface (choiceSurface []) |> step (FoldSurfaceMsg "ask")
            Expect.stringContains (tagWith Dom.Hooks.surfaceDismiss (render folded)) Dom.Text.surfaceDismissLabel "its bin says what it does"
            let _, effects = ClientModel.update (DismissSurfaceMsg "ask") folded
            Expect.equal effects [ ClientEffect.DismissSurface "ask" ] "the press asks the session"

        testCase "a surface the agent took down is not still put away when its id comes back" <| fun () ->
            let folded = withSurface (choiceSurface []) |> step (FoldSurfaceMsg "ask")
            let gone = { folded with Synced = { folded.Synced with Surfaces = Map.empty } } |> step (EditSurfaceMsg ("nothing-here", "/choice", branches []))
            Expect.equal gone.FoldedSurfaces Set.empty "forgotten with the surface"
            let back = gone |> drawn "ask" (choiceSurface [])
            Expect.equal (ClientModel.asks back) [ Ask.Surface "ask" ] "a card again"

        testCase "the queue's band has no header" <| fun () ->
            let page = render (withSurface (choiceSurface []) |> step (FoldSurfaceMsg "ask"))
            Expect.isFalse (page.Contains "queued ·") "lines stack without a heading"
    ]

let tests =
    testList "Agent surfaces" [
        foldTests
        syncTests
        modelTests
        viewTests
        stackTests
        toolTests
        pressTests
        answeredTests
        projectionTests
        dismissTests
    ]
