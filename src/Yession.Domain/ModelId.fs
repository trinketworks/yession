namespace Yession.Domain.Agent

open System

/// A model id, exactly as its provider names it.
///
/// Validated rather than taken on trust: this string is handed to a spawned process as a
/// command-line option, and it arrives from a collaborative register any peer may write.
/// A value with whitespace or control characters in it is not an id any provider has —
/// it is a paste accident or worse, and the moment to refuse it is before it leaves here.
type ModelId = private ModelId of string

module ModelId =

    /// No provider names a model with more than this, and a register any peer may write
    /// should not be able to carry a document.
    let private maxLength = 200

    let create (raw: string) : Result<ModelId, string> =
        if isNull (box raw) then Error "ModelId cannot be null"
        elif String.IsNullOrWhiteSpace raw then Error "ModelId cannot be empty or whitespace"
        else
            let trimmed = raw.Trim ()
            if trimmed.Length > maxLength then
                Error (sprintf "ModelId cannot be longer than %d characters" maxLength)
            elif trimmed |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c) then
                Error "ModelId cannot contain whitespace or control characters"
            else Ok (ModelId trimmed)

    let value (ModelId id) = id
