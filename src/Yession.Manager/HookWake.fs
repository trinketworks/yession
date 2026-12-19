namespace Yession.Manager

open Yession.Domain
open Yession.Domain.Hooks
open Yession.Codecs

#if FABLE_COMPILER
open Thoth.Json
#else
open Thoth.Json.Net
#endif

/// A doorbell: a filter a session leaves with the Manager, so that a delivery it matches
/// starts the session while it is stopped.
///
/// A ring carries nothing. The delivery is not kept and not forwarded to the launch it
/// starts, because the session catches up by itself when it boots: its first look compares
/// every watch with what its log last recorded. So a ring that repeats, or arrives late, or
/// stands for several changes at once, costs a launch and loses nothing.
///
/// It is durable, because a doorbell has to outlive the launch that declared it, and kept
/// on the session's record (`SessionRecord.Wakes`). A launch's ordinary hook subscriptions
/// die with its control secret. These die only when the session's next launch declares its
/// own set, or when an operator stops or archives the session.
///
/// `As` is the person the session would run for, as the session says. The Manager takes the
/// session's word for the subscription, as it does for every hook subscription, and checks
/// the name only when the bell rings (`WakeCandidate`): a person who is not a member of the
/// session, or whose offline grant does not cover it, rings nothing. Checked then and not at
/// subscribe time, so a grant withdrawn after the subscription takes effect at once.
type HookWake =
    { Id : string
      Filter : DeliveryFilter
      As : UserId }

/// A stopped session, as the doorbell reads it: its wakes, its members, and the people whose
/// offline grant covers it now.
type WakeCandidate =
    { Session : SessionId
      Wakes : HookWake list
      Members : Set<UserId>
      /// Owners of a connection whose offline grant covers this session
      /// (`OfflineGrant.grantedHere`), read when the delivery arrives.
      GrantedOffline : Set<UserId> }

module HookWake =

    /// At most this many sessions start from one delivery. A delivery can match many stopped
    /// sessions at once, and each launch is a process. The rest start from a later ring, or
    /// when somebody opens them.
    let launchesPerDelivery = 4

    /// A wake must name at least one field. An empty filter matches every delivery to every
    /// endpoint, so it would start the session on all of them, and a session that stays up
    /// one idle window per launch would then never stay stopped.
    let admits (filter: DeliveryFilter) : Result<unit, string> =
        if List.isEmpty filter.Where then
            Error "a wake filter must name at least one field. An empty one would start the session on every delivery"
        else Ok ()

    /// Does this delivery ring this session? Only for a wake whose person is a member of the
    /// session and has an offline grant that covers it.
    let rings (lookup: FieldPath -> string option) (candidate: WakeCandidate) : bool =
        candidate.Wakes
        |> List.exists (fun wake ->
            Set.contains wake.As candidate.Members
            && Set.contains wake.As candidate.GrantedOffline
            && DeliveryFilter.matches wake.Filter lookup)

    /// The doorbells this delivery matches but cannot ring, each with why: its person is not a
    /// member of the session, or has no offline grant that covers it. The watch behind such a
    /// doorbell is dead while its person is away, and nothing else says so.
    let lapsed (lookup: FieldPath -> string option) (candidate: WakeCandidate) : (HookWake * string) list =
        candidate.Wakes
        |> List.filter (fun wake -> DeliveryFilter.matches wake.Filter lookup)
        |> List.choose (fun wake ->
            if not (Set.contains wake.As candidate.Members) then
                Some (wake, "is not a member of the session")
            elif not (Set.contains wake.As candidate.GrantedOffline) then
                Some (wake, "has no offline grant that covers the session")
            else None)

    /// The stopped sessions one delivery starts, in the order given, at most
    /// `launchesPerDelivery` of them.
    let ringing (lookup: FieldPath -> string option) (candidates: WakeCandidate list) : SessionId list =
        candidates
        |> List.filter (rings lookup)
        |> List.map (fun candidate -> candidate.Session)
        |> List.truncate launchesPerDelivery

/// The wire forms of a filter and a wake: shared by the control wire, which carries a
/// session's filter, and the Manager's state file, which keeps a wake.
module HookCodec =

    let fieldPath : Codec<FieldPath> =
        { Encode = FieldPath.render >> Encode.string
          Decode = Codec.viaSmartCtor FieldPath.create Decode.string }

    let deliveryFilter : Codec<DeliveryFilter> =
        { Encode =
            fun filter ->
                filter.Where
                |> List.map (fun (path, expected) ->
                    Encode.object [ "path", fieldPath.Encode path; "equals", Encode.string expected ])
                |> Encode.list
          Decode =
            Decode.list (
                Decode.map2
                    (fun path expected -> path, expected)
                    (Decode.field "path" fieldPath.Decode)
                    (Decode.field "equals" Decode.string))
            |> Decode.map (fun where -> { Where = where }) }

    let hookWake : Codec<HookWake> =
        { Encode =
            fun (wake: HookWake) ->
                Encode.object
                    [ "id", Encode.string wake.Id
                      "filter", deliveryFilter.Encode wake.Filter
                      "as", Codec.userId.Encode wake.As ]
          Decode =
            Decode.object (fun get ->
                { HookWake.Id = get.Required.Field "id" Decode.string
                  HookWake.Filter = get.Required.Field "filter" deliveryFilter.Decode
                  HookWake.As = get.Required.Field "as" Codec.userId.Decode }) }
