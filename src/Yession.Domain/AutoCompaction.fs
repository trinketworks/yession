namespace Yession.Domain.Chat

open Yession.Domain
open Yession.Domain.Agent

// When the session compacts its conversation: the compaction's POLICY, and only that.
// `Compaction` is the mechanism it is handed to (what an account covers, what a turn is sent,
// what a model is asked), and none of that is decided here. A different answer to when the
// session compacts, or where, is an edit to this file and to nothing else.

/// The compaction policy that this product runs.
///
/// It has the shape of `AutoChapters`, and it shares nothing with it. Where a chapter opens is
/// a question about a person who reads the conversation. When to compact is a question about
/// what a turn is sent. The two can change apart.
module AutoCompaction =

    /// What an estimated token (`TokenEstimate`) is in tokens as the provider counts them.
    /// Measured on the long sessions of one machine: the text of a session is paths, code and
    /// markdown, and it costs about 1.7 times what four characters to a token says.
    let private perEstimate = 1.7

    /// An amount as the provider counts it, in the estimate that the session measures in.
    let private estimated (tokens: float) : int = int (tokens / perEstimate)

    /// The smallest window of the models that a turn can run on. It stands for a window that
    /// no turn has reported yet: a budget that is too small costs one early compaction, and
    /// one that is too large costs a turn that does not fit.
    let [<Literal>] private SmallestWindow = 200000

    /// How much of the window the conversation may take. The other half is for the system
    /// prompt, the tools and the work of the turn itself: a long turn reads and writes some
    /// hundred thousand tokens of its own.
    let [<Literal>] private Share = 0.5

    /// A budget that follows the window, so that a model with a large window is not made to
    /// work from an account of a conversation that it could have been sent whole.
    let private budget (window: int option) : int =
        estimated (Share * float (window |> Option.defaultValue SmallestWindow))

    /// The most that one account is asked to cover. The account is written by a model with a
    /// window of its own, and what it reads must fit there: 0.6 of the smallest window. The
    /// rest of that window is for the commands of the stretch, which are read with it and are
    /// not in this measure, and for the account itself. The rest of a longer conversation
    /// waits for the compaction after.
    let private reads : int = estimated (0.6 * float SmallestWindow)

    /// The wait after compactions that failed one after another.
    ///
    /// After one failure there is no wait. The next occasion tries again, and it can be on
    /// a different credential: the session's own writer failed, and the turn that starts
    /// next has its own.
    ///
    /// After two in a row, the cause is not one request. The wait is 5 minutes, and each
    /// failure after that doubles it, to 4 hours at most. A turn that starts in the wait is
    /// sent the conversation as it stands, which is what a failed compaction leaves it with,
    /// and it does not wait for a model first. With no wait, a session whose provider refused
    /// every account asked for one at each start and each end of a turn: ten failures on the
    /// record in 25 minutes.
    let private retryAfter (failures: int) : System.TimeSpan =
        if failures < 2 then System.TimeSpan.Zero
        else System.TimeSpan.FromMinutes (min 240.0 (5.0 * (2.0 ** float (failures - 2))))

    /// A cut falls before something that a PERSON said. What a turn is sent then starts with
    /// a person's words and holds each exchange whole: the request, the work and the answer.
    let policy : CompactionPolicy =
        { CompactionPolicy.Budget = budget
          CompactionPolicy.Keep = 10000
          CompactionPolicy.Reads = reads
          CompactionPolicy.CutsBefore = fun _ item -> ConversationItem.personal item
          CompactionPolicy.RetryAfter = retryAfter }
