namespace Yession.Domain

/// A result that keeps every error, not the first one. Two validations combine
/// applicatively (`zip`, and `and!` in `validation { }`): neither depends on the other, so
/// both run, and the errors of both are kept. A person who fixes one fault then sees every
/// other fault in the same report, and not one more fault after each fix.
type Validation<'a> = Result<'a, string list>

[<RequireQualifiedAccess>]
module Validation =

    let ok (value: 'a) : Validation<'a> = Ok value

    let error (reason: string) : Validation<'a> = Error [ reason ]

    let map (f: 'a -> 'b) (validation: Validation<'a>) : Validation<'b> = Result.map f validation

    /// Both values, or the errors of both, in order.
    let zip (first: Validation<'a>) (second: Validation<'b>) : Validation<'a * 'b> =
        match first, second with
        | Ok a, Ok b -> Ok (a, b)
        | Error errors, Ok _
        | Ok _, Error errors -> Error errors
        | Error firstErrors, Error secondErrors -> Error (firstErrors @ secondErrors)

    /// `f` of each item, or the errors of every item that failed, in the order of the items.
    let traverse (f: 'a -> Validation<'b>) (items: 'a list) : Validation<'b list> =
        List.foldBack (fun item rest -> zip (f item) rest |> map (fun (head, tail) -> head :: tail)) items (Ok [])

/// `validation { let! a = … and! b = … return … }`: each `and!` is a `zip`.
type ValidationBuilder () =
    member _.BindReturn (validation: Validation<'a>, f: 'a -> 'b) : Validation<'b> = Validation.map f validation
    member _.MergeSources (first: Validation<'a>, second: Validation<'b>) : Validation<'a * 'b> = Validation.zip first second
    member _.Return (value: 'a) : Validation<'a> = Ok value

[<AutoOpen>]
module ValidationSyntax =
    let validation = ValidationBuilder ()
