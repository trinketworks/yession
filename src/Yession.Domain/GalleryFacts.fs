namespace Yession.Domain.Artifacts

open Yession.Domain.Content

/// What a gallery is called. A name a person reads, so it is trimmed and never blank; two
/// spellings that differ only in the space around them are one gallery.
type GalleryName = private GalleryName of string

module GalleryName =

    let create (raw: string) : Result<GalleryName, string> =
        match raw |> Option.ofObj |> Option.map (fun r -> r.Trim ()) |> Option.defaultValue "" with
        | "" -> Error "name the gallery. Any short phrase will do, e.g. \"before and after\""
        | name -> Ok (GalleryName name)

    let value (GalleryName name) : string = name

/// Artifacts put into a named gallery, and artifacts taken out of it — the act `edit_gallery`
/// records.
///
/// One event for both, because a gallery has one answer at a time and an act that adds some
/// and removes others is one act. A second case would be two facts free to disagree about
/// which came last. The items are artifact addresses (`ContentRef`), by name or by version: a
/// name means whatever is latest when somebody looks, a version is that version for good.
[<RequireQualifiedAccess>]
type GalleryEdited =
    { Name : GalleryName
      Added : ContentRef list
      Removed : ContentRef list }

/// Every gallery the log has built, in the order each was filled.
///
/// A gallery with nothing in it is not kept: emptying one is how it goes, so there is no
/// separate delete to disagree with the edits.
type Galleries = private Galleries of Map<GalleryName, ContentRef list>

module Galleries =

    let empty : Galleries = Galleries Map.empty

    /// Removals first, then additions that are not already in. Putting an item in twice, or
    /// taking out one that is not there, changes nothing — the log may be replayed and an
    /// agent may repeat itself.
    let apply (edit: GalleryEdited) (Galleries galleries) : Galleries =
        let held = galleries |> Map.tryFind edit.Name |> Option.defaultValue []
        let kept = held |> List.filter (fun item -> not (List.contains item edit.Removed))
        let next =
            edit.Added |> List.fold (fun items item -> if List.contains item items then items else items @ [ item ]) kept
        match next with
        | [] -> Galleries (Map.remove edit.Name galleries)
        | items -> Galleries (Map.add edit.Name items galleries)

    /// The items of one gallery, in the order they went in.
    let items (name: GalleryName) (Galleries galleries) : ContentRef list =
        galleries |> Map.tryFind name |> Option.defaultValue []

    /// Every gallery, by name.
    let all (Galleries galleries) : (GalleryName * ContentRef list) list = Map.toList galleries
