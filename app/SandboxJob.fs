module Yession.Host.SandboxJob

// The entry of the job program: yession's own work inside a sandbox on the host.
// `SandboxJobs.fs` says what each verb does. A session runs it as
// `node SandboxJob.js <verb> <arguments>`, by the absolute paths of both files
// (`Sandbox.Jobs`).
//
// Not a bin: nobody runs this but a session. The session finds it beside the module that
// starts it, which a bundle flattens into the session's own file.

open Yession.Host

// The first two are the interpreter and this file.
SandboxJobs.run (Node.Api.``process``.argv |> Seq.skip 2 |> List.ofSeq)
