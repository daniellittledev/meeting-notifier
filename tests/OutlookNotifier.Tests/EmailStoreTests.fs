module OutlookNotifier.Tests.EmailStoreTests

open System
open Xunit
open FsUnit.Xunit
open OutlookNotifier
open OutlookNotifier.Domain

let private now = DateTimeOffset(2026, 4, 15, 10, 0, 0, TimeSpan.Zero)

let private alert id (received: DateTimeOffset) =
    { Email =
        { Id = EmailId id
          Subject = "Review requested " + id
          FromName = "GitHub"
          FromAddress = "notifications@github.com"
          Recipients = []
          Preview = ""
          Received = received
          WebLink = Some("https://outlook/" + id) }
      RuleName = "PR reviews" }

[<Fact>]
let ``addPending ignores emails the store already knows`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now ]
        |> EmailStore.addPending [ alert "a" now; alert "b" now ]
    s.Pending |> List.map (fun a -> a.Email.Id) |> should equal [ EmailId "a"; EmailId "b" ]

[<Fact>]
let ``markDone moves a pending email to completed`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now ]
        |> EmailStore.markDone [ EmailId "a" ]
    s.Pending |> should be Empty
    s.Completed |> Map.containsKey (EmailId "a") |> should be True
    EmailStore.knows (EmailId "a") s |> should be True

[<Fact>]
let ``a checked-off email is never re-added`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now ]
        |> EmailStore.markDone [ EmailId "a" ]
        |> EmailStore.addPending [ alert "a" now ]
    s.Pending |> should be Empty

[<Fact>]
let ``markDone on an unknown id is a no-op`` () =
    EmailStore.markDone [ EmailId "zz" ] EmailStore.empty |> should equal EmailStore.empty

[<Fact>]
let ``prune forgets completed emails past the retention window`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "old" (now - TimeSpan.FromDays 40.0); alert "new" now ]
        |> EmailStore.markDone [ EmailId "old" ]
        |> EmailStore.markDone [ EmailId "new" ]
        |> EmailStore.prune now
    s.Completed |> Map.keys |> List.ofSeq |> should equal [ EmailId "new" ]

[<Fact>]
let ``startSince uses the lookback on a first run`` () =
    EmailStore.startSince now 24 EmailStore.empty |> should equal (now - TimeSpan.FromHours 24.0)

[<Fact>]
let ``startSince always looks back the full window even with a recent cursor`` () =
    let saved = now - TimeSpan.FromMinutes 5.0
    EmailStore.startSince now 24 (EmailStore.withSince saved EmailStore.empty)
    |> should equal (now - TimeSpan.FromHours 24.0)

[<Fact>]
let ``startSince resumes from a cursor older than the lookback`` () =
    let saved = now - TimeSpan.FromHours 30.0
    EmailStore.startSince now 24 (EmailStore.withSince saved EmailStore.empty)
    |> should equal saved

[<Fact>]
let ``startSince resumes from the cursor however long the app was closed`` () =
    let saved = now - TimeSpan.FromDays 10.0
    EmailStore.startSince now 24 (EmailStore.withSince saved EmailStore.empty)
    |> should equal saved

[<Fact>]
let ``prune keeps checked-off mail a restart could still re-fetch`` () =
    let cursor = now - TimeSpan.FromDays 40.0
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" (cursor - TimeSpan.FromHours 1.0) ]
        |> EmailStore.markDone [ EmailId "a" ]
        |> EmailStore.withSince cursor
        |> EmailStore.prune now
    s.Completed |> Map.keys |> List.ofSeq |> should equal [ EmailId "a" ]

[<Fact>]
let ``surfacedStatus reports pending, checked off and unseen mail`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now; alert "b" now ]
        |> EmailStore.markDone [ EmailId "b" ]
    [ "a"; "b"; "c" ] |> List.map (EmailId >> EmailStore.surfacedStatus s)
    |> should equal [ Some EmailRules.Pending; Some EmailRules.CheckedOff; None ]

[<Fact>]
let ``json round-trips the whole store`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now; alert "b" (now - TimeSpan.FromMinutes 3.0) ]
        |> EmailStore.markDone [ EmailId "b" ]
        |> EmailStore.withSince now
    EmailStore.ofJson (EmailStore.toJson s) |> should equal s

[<Fact>]
let ``json round-trips a missing web link`` () =
    let a = alert "a" now
    let s = EmailStore.addPending [ { a with Email = { a.Email with WebLink = None } } ] EmailStore.empty
    EmailStore.ofJson (EmailStore.toJson s) |> should equal s

[<Fact>]
let ``unreadable json yields the empty store`` () =
    EmailStore.ofJson "{ not json" |> should equal EmailStore.empty
    EmailStore.ofJson "null" |> should equal EmailStore.empty

[<Fact>]
let ``markDone checks off several emails in one go`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now; alert "b" now; alert "c" now ]
        |> EmailStore.markDone [ EmailId "a"; EmailId "c" ]
    s.Pending |> List.map (fun a -> a.Email.Id) |> should equal [ EmailId "b" ]
    s.Completed |> Map.count |> should equal 2

[<Fact>]
let ``needsSave is false when nothing changed`` () =
    let s = EmailStore.withSince now EmailStore.empty
    EmailStore.needsSave s s |> should be False

[<Fact>]
let ``needsSave ignores small cursor moves`` () =
    let saved = EmailStore.withSince now EmailStore.empty
    let current = EmailStore.withSince (now + TimeSpan.FromMinutes 1.0) saved
    EmailStore.needsSave saved current |> should be False

[<Fact>]
let ``needsSave persists a cursor that has drifted`` () =
    let saved = EmailStore.withSince now EmailStore.empty
    let current = EmailStore.withSince (now + EmailStore.cursorSaveInterval) saved
    EmailStore.needsSave saved current |> should be True

[<Fact>]
let ``needsSave persists the first cursor`` () =
    EmailStore.needsSave EmailStore.empty (EmailStore.withSince now EmailStore.empty)
    |> should be True

[<Fact>]
let ``needsSave persists pending and completed changes`` () =
    let saved = EmailStore.withSince now EmailStore.empty
    let added = EmailStore.addPending [ alert "a" now ] saved
    EmailStore.needsSave saved added |> should be True
    EmailStore.needsSave added (EmailStore.markDone [ EmailId "a" ] added) |> should be True
