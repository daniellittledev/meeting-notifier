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
      RuleName = "PR reviews"
      Activity = None }

/// Check rows off as they currently stand.
let private tickOff ids (store: EmailStore.EmailStore) =
    let shown id : ShownEmail =
        let received = EmailStore.tryPending id store |> Option.map (fun a -> a.Email.Received)
        { Id = id; Received = Option.defaultValue now received }
    EmailStore.markDone now (List.map shown ids) store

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
        |> tickOff [ EmailId "a" ]
    s.Pending |> should be Empty
    s.Completed |> Map.containsKey (EmailId "a") |> should be True
    EmailStore.knows (EmailId "a") s |> should be True

[<Fact>]
let ``a checked-off email is never re-added`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now ]
        |> tickOff [ EmailId "a" ]
        |> EmailStore.addPending [ alert "a" now ]
    s.Pending |> should be Empty

[<Fact>]
let ``markDone on an unknown id is a no-op`` () =
    tickOff [ EmailId "zz" ] EmailStore.empty |> should equal EmailStore.empty

[<Fact>]
let ``prune forgets completed emails past the retention window`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "old" (now - TimeSpan.FromDays 40.0); alert "new" now ]
        |> tickOff [ EmailId "old" ]
        |> tickOff [ EmailId "new" ]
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
        |> tickOff [ EmailId "a" ]
        |> EmailStore.withSince cursor
        |> EmailStore.prune now
    s.Completed |> Map.keys |> List.ofSeq |> should equal [ EmailId "a" ]

[<Fact>]
let ``surfacedStatus reports pending, checked off and unseen mail`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now; alert "b" now ]
        |> tickOff [ EmailId "b" ]
    [ "a"; "b"; "c" ] |> List.map (EmailId >> EmailStore.surfacedStatus s)
    |> should equal [ Some EmailRules.Pending; Some EmailRules.CheckedOff; None ]

[<Fact>]
let ``json round-trips the whole store`` () =
    let s =
        EmailStore.empty
        |> EmailStore.addPending [ alert "a" now; alert "b" (now - TimeSpan.FromMinutes 3.0) ]
        |> tickOff [ EmailId "b" ]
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
        |> tickOff [ EmailId "a"; EmailId "c" ]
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
    EmailStore.needsSave added (tickOff [ EmailId "a" ] added) |> should be True

// ----- GitHub pull requests: one row each

let private request = "@tom requested your review on: org/repo#7 Fix it."
let private comment = "@tom commented on this pull request."
let private merged = "Merged #7 into main."
let private closed = "Closed #7."

let private at minutes = now + TimeSpan.FromMinutes(float minutes)

let private prMail id minutes preview : EmailRules.Incoming =
    { Email =
        { Id = EmailId id
          Subject = "Re: [org/repo] Fix it (PR #7)"
          FromName = "Tom"
          FromAddress = "notifications@github.com"
          Recipients = []
          Preview = preview
          Received = at minutes
          WebLink = Some "https://github.com/org/repo/pull/7" }
      RuleName = None }

let private matching (i: EmailRules.Incoming) = { i with RuleName = Some "PRs" }

let private receiveAll keepFinished mails store =
    mails |> List.fold (fun s m -> EmailStore.receive keepFinished [ m ] s |> snd) store

let private listed = receiveAll false [ matching (prMail "r1" 0 request) ] EmailStore.empty

let private ticked = tickOff [ EmailId "r1" ] listed

/// Each row's id, status and update count.
let private rows (s: EmailStore.EmailStore) =
    s.Pending
    |> List.map (fun a ->
        let (EmailId id) = a.Email.Id
        id, a.Activity |> Option.map (fun x -> x.Status, x.Updates))

let private changesOf mail store = EmailStore.receive false [ mail ] store |> fst

[<Fact>]
let ``a matching email about a new pull request adds a row`` () =
    rows listed |> should equal [ "r1", Some(ReviewRequested, 0) ]
    receiveAll false [ matching (prMail "c1" 0 comment) ] EmailStore.empty
    |> rows |> should equal [ "c1", Some(Active, 0) ]

[<Fact>]
let ``mail matching no rule never adds a row`` () =
    let changes, s = EmailStore.receive false [ prMail "r1" 0 request ] EmailStore.empty
    changes |> should be Empty
    s.Pending |> should be Empty

[<Fact>]
let ``mail about anything else still gets a row per email`` () =
    let plain id = { matching (prMail id 0 "") with Email = (alert id now).Email }
    let changes, s = EmailStore.receive false [ plain "a"; plain "b" ] EmailStore.empty
    changes |> should equal [ EmailStore.Alerted(EmailId "a"); EmailStore.Alerted(EmailId "b") ]
    rows s |> should equal [ "a", (None: (PullRequestStatus * int) option); "b", None ]

[<Fact>]
let ``activity on a listed pull request is counted quietly whatever the rules`` () =
    changesOf (prMail "c1" 1 comment) listed |> should equal [ EmailStore.Updated(EmailId "r1") ]
    let s = receiveAll false [ prMail "c1" 1 comment; matching (prMail "c2" 2 comment) ] listed
    rows s |> should equal [ "r1", Some(ReviewRequested, 2) ]
    s.Pending.Head.Email.Received |> should equal (at 0)

[<Fact>]
let ``a review request on a listed pull request alerts and restarts the row`` () =
    let s = receiveAll false [ matching (prMail "c1" 0 comment); prMail "c2" 1 comment ] EmailStore.empty
    changesOf (prMail "r1" 2 request) s |> should equal [ EmailStore.Alerted(EmailId "c1") ]
    let requested = receiveAll false [ prMail "r1" 2 request ] s
    rows requested |> should equal [ "c1", Some(ReviewRequested, 0) ]
    requested.Pending.Head.Email.Received |> should equal (at 2)
    requested.Pending.Head.RuleName |> should equal "PRs"

[<Fact>]
let ``a merge or close removes the row by default`` () =
    for preview in [ merged; closed ] do
        let changes, s = EmailStore.receive false [ prMail "m1" 1 preview ] listed
        changes |> should equal [ EmailStore.Removed(EmailId "r1") ]
        s.Pending |> should be Empty

[<Fact>]
let ``a merge or close marks the row when finished pull requests are kept`` () =
    for preview, status in [ merged, Merged; closed, Closed ] do
        let changes, s = EmailStore.receive true [ prMail "m1" 1 preview ] listed
        changes |> should equal [ EmailStore.Updated(EmailId "r1") ]
        rows s |> should equal [ "r1", Some(status, 1) ]
        rows (receiveAll true [ prMail "c1" 2 comment ] s) |> should equal [ "r1", Some(status, 2) ]
        rows (receiveAll true [ prMail "r2" 3 request ] s) |> should equal [ "r1", Some(ReviewRequested, 0) ]

[<Fact>]
let ``a merge of an unlisted pull request adds nothing`` () =
    let changes, s = EmailStore.receive true [ matching (prMail "m1" 0 merged) ] EmailStore.empty
    changes |> should be Empty
    s.Pending |> should be Empty
    EmailStore.surfacedStatus s (EmailId "m1") |> should equal (Some EmailRules.Grouped)

[<Fact>]
let ``a checked-off pull request ignores everything but a new review request`` () =
    let changes, s =
        EmailStore.receive false
            [ matching (prMail "c1" 1 comment); matching (prMail "m1" 2 merged) ] ticked
    changes |> should be Empty
    s.Pending |> should be Empty
    let changes, s = EmailStore.receive false [ prMail "r2" 3 request ] s
    changes |> should equal [ EmailStore.Alerted(EmailId "r2") ]
    rows s |> should equal [ "r2", Some(ReviewRequested, 0) ]

[<Fact>]
let ``a late review request the checked-off row already covered stays hidden`` () =
    let s = listed |> receiveAll false [ prMail "c1" 5 comment ] |> tickOff [ EmailId "r1" ]
    (receiveAll false [ matching (prMail "r0" 4 request) ] s).Pending |> should be Empty

[<Fact>]
let ``a review request brings back a pull request removed by its merge`` () =
    listed
    |> receiveAll false [ prMail "m1" 1 merged; prMail "r2" 2 request ]
    |> rows |> should equal [ "r2", Some(ReviewRequested, 0) ]

[<Fact>]
let ``re-fetched mail changes nothing`` () =
    let mails = [ matching (prMail "r1" 0 request); prMail "c1" 1 comment; prMail "c2" 2 comment ]
    let s = receiveAll false mails EmailStore.empty
    let restarted = EmailStore.ofJson (EmailStore.toJson s)
    EmailStore.receive false mails restarted
    |> should equal (([]: EmailStore.RowChange list), restarted)

[<Fact>]
let ``mail older than the request the row shows is not an update`` () =
    let changes, s =
        EmailStore.receive false
            [ prMail "c0" -3 comment; prMail "r0" -2 request; prMail "m0" -1 merged ] listed
    changes |> should be Empty
    rows s |> should equal [ "r1", Some(ReviewRequested, 0) ]

[<Fact>]
let ``a review request that arrives late still marks an active row`` () =
    let s = receiveAll false [ matching (prMail "c1" 1 comment) ] EmailStore.empty
    let changes, s = EmailStore.receive false [ prMail "r1" 0 request ] s
    changes |> should equal [ EmailStore.Alerted(EmailId "c1") ]
    rows s |> should equal [ "c1", Some(ReviewRequested, 0) ]

[<Fact>]
let ``one poll reports one change per row, by how it ended up`` () =
    let poll mails = EmailStore.receive false mails EmailStore.empty
    let changes, s = poll [ matching (prMail "r1" 0 request); prMail "c1" 1 comment ]
    changes |> should equal [ EmailStore.Alerted(EmailId "r1") ]
    rows s |> should equal [ "r1", Some(ReviewRequested, 1) ]
    let changes, s = poll [ matching (prMail "r1" 0 request); prMail "m1" 1 merged ]
    changes |> should equal [ EmailStore.Removed(EmailId "r1") ]
    s.Pending |> should be Empty

[<Fact>]
let ``json round-trips pull request rows and history`` () =
    let s = listed |> receiveAll true [ prMail "m1" 1 merged ]
    EmailStore.ofJson (EmailStore.toJson s) |> rows |> should equal [ "r1", Some(Merged, 1) ]
    let s = tickOff [ EmailId "r1" ] s
    EmailStore.ofJson (EmailStore.toJson s) |> should equal s

[<Fact>]
let ``prune keeps a checked-off pull request while it stays active`` () =
    let later = now + TimeSpan.FromDays 40.0
    let active = receiveAll false [ prMail "c1" (39 * 24 * 60) comment ] ticked
    (EmailStore.prune later active).DonePullRequests |> Map.count |> should equal 1
    let pruned = EmailStore.prune later ticked
    pruned.DonePullRequests |> Map.count |> should equal 0
    pruned.Folded |> Map.count |> should equal 0

[<Fact>]
let ``a file from before grouping loads with its duplicate rows merged`` () =
    let row id minutes link =
        sprintf
            """{ "id": "%s", "subject": "Re: [org/repo] Fix it (PR #7)", "fromName": "Tom", "fromAddress": "notifications@github.com", "received": "%s", "webLink": "%s", "ruleName": "PRs" }"""
            id ((at minutes).ToString "o") link
    let json =
        sprintf """{ "pending": [ %s, %s ], "completed": [] }"""
            (row "a" 0 "https://github.com/org/repo/pull/7") (row "b" 5 "https://outlook/b")
    let s = EmailStore.ofJson json
    rows s |> should equal [ "b", Some(ReviewRequested, 0) ]
    s.Pending.Head.Email.WebLink |> should equal (Some "https://github.com/org/repo/pull/7")
    EmailStore.knows (EmailId "a") s |> should be True

[<Fact>]
let ``mail passed over before the row existed changes nothing when re-fetched`` () =
    let opened = prMail "o1" 0 "Adds the fix."
    let earlierRequest = prMail "r0" 0 request
    for passedOver in [ opened; earlierRequest ] do
        let s = receiveAll false [ passedOver; matching (prMail "c1" 0 comment) ] EmailStore.empty
        let restarted = EmailStore.ofJson (EmailStore.toJson s)
        EmailStore.receive false [ passedOver ] restarted
        |> should equal (([]: EmailStore.RowChange list), restarted)

[<Fact>]
let ``mail passed over is still picked up by a rule added later`` () =
    let s = receiveAll false [ prMail "r1" 0 request ] EmailStore.empty
    receiveAll false [ matching (prMail "r1" 0 request) ] s
    |> rows |> should equal [ "r1", Some(ReviewRequested, 0) ]

[<Fact>]
let ``a review request older than the merge does not reopen a kept row`` () =
    let s = receiveAll true [ prMail "m1" 5 merged ] listed
    let changes, s = EmailStore.receive true [ prMail "r2" 3 request ] s
    changes |> should be Empty
    rows s |> should equal [ "r1", Some(Merged, 1) ]

[<Fact>]
let ``a rule added later picks up everything that happened to the pull request`` () =
    let opened, requested, finished = prMail "o1" 0 "Adds it.", prMail "r1" 10 request, prMail "m1" 20 merged
    let s = receiveAll false [ opened; requested; finished ] EmailStore.empty
    receiveAll false [ matching opened; matching requested ] s
    |> rows |> should equal [ "o1", Some(ReviewRequested, 0) ]
    receiveAll false [ matching opened; matching requested; matching finished ] s
    |> rows |> should be Empty

[<Fact>]
let ``a rule added later marks a listed row with the request it passed over`` () =
    let requested = prMail "r0" 0 request
    let s = receiveAll false [ requested; matching (prMail "c1" 5 comment) ] EmailStore.empty
    let changes, s = EmailStore.receive false [ matching requested ] s
    changes |> should equal [ EmailStore.Alerted(EmailId "c1") ]
    rows s |> should equal [ "c1", Some(ReviewRequested, 0) ]

[<Fact>]
let ``ticking off a long-quiet pull request is remembered`` () =
    let later = now + TimeSpan.FromDays 31.0
    let s =
        listed
        |> EmailStore.markDone later [ { Id = EmailId "r1"; Received = at 0 } ]
        |> EmailStore.prune later
    (receiveAll false [ matching (prMail "c1" (32 * 24 * 60) comment) ] s).Pending |> should be Empty

[<Fact>]
let ``a late request still reopens a kept row that was commented on after finishing`` () =
    let s = receiveAll true [ prMail "m1" 5 merged; prMail "c1" 8 comment ] listed
    let changes, s = EmailStore.receive true [ prMail "r2" 7 request ] s
    changes |> should equal [ EmailStore.Alerted(EmailId "r1") ]
    rows s |> should equal [ "r1", Some(ReviewRequested, 0) ]

[<Fact>]
let ``ticking off a row keeps a newer request that wasn't on screen yet`` () =
    let shown : ShownEmail list = [ { Id = EmailId "r1"; Received = at 0 } ]
    let s = receiveAll false [ prMail "r2" 2 request ] listed
    EmailStore.markDone now shown s |> rows |> should equal [ "r1", Some(ReviewRequested, 0) ]
