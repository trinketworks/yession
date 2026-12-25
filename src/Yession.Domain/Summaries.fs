namespace Yession.Domain.Agent

// The summarization seam, and only that. Its own file because of WHERE it has to be: the
// rule that builds an ask lives with the state it is about (`Chapters`, in Conversation.fs),
// and the rest of this namespace is compiled after that — so a seam declared beside
// `RunAgent` would be one no domain rule could name.

/// What KIND of words an ask wants. The surface that asks knows it, as it knows the task, and
/// it decides how much model the ask is worth and how long the answer may run. An
/// implementation reads it for that. It does not read the task to guess it.
[<RequireQualifiedAccess>]
type SummaryKind =
    /// A few words that NAME something, on a line that a person reads at a glance. The
    /// smallest model writes it, on the way past.
    | Name
    /// An ACCOUNT of a conversation, which a reader continues the work from in place of the
    /// conversation. A fact that it loses is lost to that reader, so it is worth a model that
    /// reads with care, and an answer of some pages.
    | Account

/// Some words about some conversation, and what they are FOR.
///
/// The task and the budget travel WITH the lines because the surface the words go on is what
/// knows them — a chapter's rule holds one line of 48 characters, and a provider told only
/// "summarize this" would be a provider inventing a length and a register of its own. What is
/// left to an implementation is how it asks a model, which is the only part of this a second
/// implementation would do differently.
type SummaryAsk =
    { Kind : SummaryKind
      /// What the words are for, written to be handed to a model as it stands.
      Task : string
      /// What to read, oldest first, already flattened to plain lines — no conversation types
      /// cross this seam, so something outside this domain could answer it.
      Lines : string list
      /// The most characters the answer may run to. Advisory at the provider; the caller
      /// shapes what comes back regardless, because a model is not a length check.
      Budget : int
      /// What a person asked the words to keep, in that person's own words. `None` when
      /// nobody asked.
      ///
      /// Apart from the task, because the task is the product's and this is a person's: an
      /// implementation puts it where a request stands, and never in the instructions that
      /// it gives the model as its own. Apart from the lines too, because the lines are
      /// material that the model must not obey, and this it should.
      Wanted : string option }

/// Write a few words, if anything here can.
///
/// Held as an `option` at the composition root for the reason `RunAgent` is: a deployment with
/// no credential is not a broken deployment, it is one where nothing summarizes — and every
/// caller of this already has an answer for that, because it is the answer they give today.
///
/// A failure is a VALUE for the same reason a turn's is: nothing here is exceptional. A model
/// that refused, a credential that has gone stale and a provider that never answered are all
/// "no words this time", and the caller's fallback is the same in each case.
type Summarize = SummaryAsk -> Async<Result<string, string>>
