namespace OutlookNotifier

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open OutlookNotifier.Domain

/// Email reminders persisted across restarts at
/// `%APPDATA%\OutlookNotifier\email-reminders.json`: the reminders still
/// waiting to be checked off, the ones already ticked off (so a re-fetch
/// never re-alerts them) and the polling cursor (so mail that arrives
/// while the app is closed is caught up on next launch).
///
/// A GitHub pull request gets a single row: `receive` folds every email about
/// it into that row, and remembers the pull request once it's checked off.
///
/// Everything except `load`/`save` is pure.
module EmailStore =

    // DTOs first: F# infers a record literal from the last-declared type
    // with matching fields, so the domain record below must come after.
    [<CLIMutable>]
    type PendingDto =
        { Id: string
          Subject: string
          FromName: string
          FromAddress: string
          Received: DateTimeOffset
          WebLink: string
          RuleName: string
          /// Null for anything but a pull request, and in files saved before
          /// pull requests were grouped.
          Status: string
          Updates: int
          Latest: Nullable<DateTimeOffset> }

    [<CLIMutable>]
    type CompletedDto = { Id: string; Received: DateTimeOffset }

    [<CLIMutable>]
    type DonePullRequestDto =
        { Repo: string
          Number: int
          Included: DateTimeOffset
          LastActive: DateTimeOffset }

    [<CLIMutable>]
    type StoreDto =
        { Since: Nullable<DateTimeOffset>
          Pending: PendingDto[]
          Completed: CompletedDto[]
          Folded: CompletedDto[]
          PassedOver: CompletedDto[]
          DonePullRequests: DonePullRequestDto[] }

    /// A pull request whose row is gone, checked off or finished.
    type DonePullRequest =
        { /// The newest email its row had included. Only a review request after
          /// this brings the row back.
          Included: DateTimeOffset
          /// When it was checked off, or its newest email since. It's remembered
          /// for the retention period from here, however quiet it had been.
          LastActive: DateTimeOffset }

    type EmailStore =
        { /// The polling cursor as of the last successful poll.
          Since: DateTimeOffset option
          /// Reminders shown and not yet checked off, oldest first.
          Pending: EmailAlert list
          /// Checked-off emails, keyed by id, with their received time so
          /// they can be pruned once they're too old to be fetched again.
          Completed: Map<EmailId, DateTimeOffset>
          /// Emails folded into a pull request instead of getting a row, so a
          /// re-fetch never counts them twice.
          Folded: Map<EmailId, DateTimeOffset>
          /// Pull request emails that matched no rule while it had no row, so a
          /// re-fetch isn't mistaken for news once it has one. Not "known": a
          /// rule added later may still pick them up.
          PassedOver: Map<EmailId, DateTimeOffset>
          DonePullRequests: Map<PullRequestId, DonePullRequest> }

    let empty =
        { Since = None
          Pending = []
          Completed = Map.empty
          Folded = Map.empty
          PassedOver = Map.empty
          DonePullRequests = Map.empty }

    /// Checked-off ids are kept at least this long. Catch-up can reach
    /// further back after a long absence, so `prune` also keeps anything a
    /// restart could still re-fetch.
    let completedRetention = TimeSpan.FromDays 30.0

    let tryPending (id: EmailId) (store: EmailStore) : EmailAlert option =
        store.Pending |> List.tryFind (fun a -> a.Email.Id = id)

    let surfacedStatus (store: EmailStore) (id: EmailId) : EmailRules.SurfacedStatus option =
        if Map.containsKey id store.Completed then Some EmailRules.CheckedOff
        elif Option.isSome (tryPending id store) then Some EmailRules.Pending
        elif Map.containsKey id store.Folded then Some EmailRules.Grouped
        else None

    /// Has this email already been handled (pending, checked off or folded)?
    let knows (id: EmailId) (store: EmailStore) : bool =
        Option.isSome (surfacedStatus store id)

    let addPending (alerts: EmailAlert list) (store: EmailStore) : EmailStore =
        let fresh = alerts |> List.filter (fun a -> not (knows a.Email.Id store))
        { store with Pending = store.Pending @ fresh }

    /// Check an email off: drop it from Pending and remember it as done.
    let private markOneDone (now: DateTimeOffset) (store: EmailStore) (id: EmailId) : EmailStore =
        match tryPending id store with
        | None -> store
        | Some row ->
            { store with
                Pending = store.Pending |> List.filter (fun a -> a.Email.Id <> id)
                Completed = Map.add id row.Email.Received store.Completed
                DonePullRequests =
                    match row.Activity with
                    | None -> store.DonePullRequests
                    | Some a ->
                        store.DonePullRequests
                        |> Map.add a.PullRequest { Included = a.Latest; LastActive = max now a.Latest } }

    /// Check off several rows at once (e.g. "Dismiss all"). A row that a newer
    /// review request has changed since it was shown is kept: the user hasn't
    /// seen that request yet.
    let markDone (now: DateTimeOffset) (shown: ShownEmail list) (store: EmailStore) : EmailStore =
        let isAsShown (s: ShownEmail) =
            tryPending s.Id store |> Option.exists (fun row -> row.Email.Received <= s.Received)
        shown
        |> List.filter isAsShown
        |> List.fold (fun acc s -> markOneDone now acc s.Id) store

    // ----- Folding new mail into rows

    /// What one poll did to a row. Rows are named by the id of their first
    /// email, which stays the same however many emails are folded in.
    type RowChange =
        | Alerted of EmailId
        | Updated of EmailId
        | Removed of EmailId

    let private fold (email: Email) (store: EmailStore) : EmailStore =
        { store with Folded = Map.add email.Id email.Received store.Folded }

    let private replaceRow (row: EmailAlert) (store: EmailStore) : EmailStore =
        { store with
            Pending = store.Pending |> List.map (fun a -> if a.Email.Id = row.Email.Id then row else a) }

    let private addRow (email: Email) (ruleName: string) (activity: PullRequestActivity option) (store: EmailStore) =
        let row = { Email = email; RuleName = ruleName; Activity = activity }
        Some(Alerted email.Id), addPending [ row ] store

    let private addPullRequestRow (pr: PullRequestId) (status: PullRequestStatus) (email: Email) ruleName (store: EmailStore) =
        let activity : PullRequestActivity = { PullRequest = pr; Status = status; Updates = 0; Latest = email.Received }
        { store with DonePullRequests = Map.remove pr store.DonePullRequests }
        |> addRow email ruleName (Some activity)

    /// The row restarted by a newer review request: it takes on the request's
    /// details but keeps its own id.
    let private restartedBy (request: Email) (row: EmailAlert) (activity: PullRequestActivity) : EmailAlert =
        { row with
            Email = { request with Id = row.Email.Id }
            Activity = Some { activity with Status = ReviewRequested; Updates = 0 } }

    let private foldIntoRow keepFinished (status: PullRequestStatus) (email: Email) (row: EmailAlert) (current: PullRequestActivity) store =
        let rowId = row.Email.Id
        let isFinished = current.Status = Merged || current.Status = Closed
        // Chatter after a merge or close doesn't move `Latest` on, so a review
        // request that arrives late is still compared with when it finished.
        let activity : PullRequestActivity =
            if isFinished && status = Active then current
            else { current with Latest = max current.Latest email.Received }
        let store = fold email store
        // Mail can arrive out of order, and startup re-scans reach back before
        // the row. Anything older than what the row shows isn't an update.
        let isOlderThanRow = email.Received < row.Email.Received
        let isBeforeFinish = isFinished && email.Received <= current.Latest
        let withActivity (a: PullRequestActivity) = replaceRow { row with Activity = Some a } store
        let counted = { activity with Updates = activity.Updates + 1 }
        match status with
        | ReviewRequested when isBeforeFinish -> None, store
        | ReviewRequested when not isOlderThanRow ->
            Some(Alerted rowId), replaceRow (restartedBy email row activity) store
        | ReviewRequested when activity.Status = Active ->
            Some(Alerted rowId), withActivity { activity with Status = ReviewRequested }
        | _ when isOlderThanRow -> None, store
        | Merged | Closed when keepFinished ->
            Some(Updated rowId), withActivity { counted with Status = status }
        | Merged | Closed -> Some(Removed rowId), markOneDone email.Received (withActivity activity) rowId
        | Active | ReviewRequested -> Some(Updated rowId), withActivity counted

    let private receivePullRequest keepFinished (pr: PullRequestId) (incoming: EmailRules.Incoming) store =
        let email = incoming.Email
        let status = GitHubMail.statusOf pr email.Preview
        let listed =
            store.Pending
            |> List.tryPick (fun row ->
                row.Activity
                |> Option.filter (fun a -> a.PullRequest = pr)
                |> Option.map (fun a -> row, a))
        // Older mail no rule wanted, seen before the row was added, isn't news.
        // Newer mail, or mail a rule added since does want, still applies.
        let isOldNews (row: EmailAlert) =
            Option.isNone incoming.RuleName
            && email.Received <= row.Email.Received
            && Map.containsKey email.Id store.PassedOver
        match listed, Map.tryFind pr store.DonePullRequests, incoming.RuleName with
        | Some(row, _), _, _ when isOldNews row -> None, store
        | Some(row, activity), _, _ -> foldIntoRow keepFinished status email row activity store
        | None, Some d, ruleName when status = ReviewRequested && email.Received > d.Included ->
            addPullRequestRow pr status email (Option.defaultValue "" ruleName) store
        | None, Some d, _ ->
            let seen : DonePullRequest = { d with LastActive = max d.LastActive email.Received }
            None, fold email { store with DonePullRequests = Map.add pr seen store.DonePullRequests }
        | None, None, None ->
            None, { store with PassedOver = Map.add email.Id email.Received store.PassedOver }
        | None, None, Some _ when status = Merged || status = Closed -> None, fold email store
        | None, None, Some ruleName -> addPullRequestRow pr status email ruleName store

    let private receiveOne keepFinished (incoming: EmailRules.Incoming) (store: EmailStore) : RowChange option * EmailStore =
        let email = incoming.Email
        if knows email.Id store then None, store
        else
            match GitHubMail.pullRequestOf email.FromAddress email.Subject, incoming.RuleName with
            | Some pr, _ -> receivePullRequest keepFinished pr incoming store
            | None, Some ruleName -> addRow email ruleName None store
            | None, None -> None, store

    let private rowOf change =
        match change with
        | Alerted id | Updated id | Removed id -> id

    /// One change per row, judged by how the row ended up.
    let private summarise (store: EmailStore) (changes: RowChange list) : RowChange list =
        changes
        |> List.groupBy rowOf
        |> List.map (fun (id, all) ->
            if Option.isNone (tryPending id store) then Removed id
            elif List.contains (Alerted id) all then Alerted id
            else Updated id)

    /// Take in one poll's new mail, oldest first. A pull request's merge or
    /// close removes its row, or just marks it when `keepFinished` is set.
    let receive (keepFinished: bool) (incoming: EmailRules.Incoming list) (store: EmailStore) : RowChange list * EmailStore =
        let changes, store' = List.mapFold (fun s i -> receiveOne keepFinished i s) store incoming
        summarise store' (List.choose id changes), store'

    let withSince (since: DateTimeOffset) (store: EmailStore) : EmailStore =
        { store with Since = Some since }

    /// The oldest receivedDateTime a restart could fetch again: the saved
    /// cursor less the longest possible look-back.
    let private earliestRefetch (store: EmailStore) : DateTimeOffset option =
        store.Since
        |> Option.map (fun s -> s - TimeSpan.FromHours(float Config.maxEmailLookbackHours))

    /// Forget handled emails and pull requests older than the retention window,
    /// unless the next startup could still fetch them (they'd re-alert otherwise).
    let prune (now: DateTimeOffset) (store: EmailStore) : EmailStore =
        let retentionCutoff = now - completedRetention
        let cutoff =
            earliestRefetch store
            |> Option.fold (fun c e -> min c e) retentionCutoff
        { store with
            Completed = store.Completed |> Map.filter (fun _ r -> r >= cutoff)
            Folded = store.Folded |> Map.filter (fun _ r -> r >= cutoff)
            PassedOver = store.PassedOver |> Map.filter (fun _ r -> r >= cutoff)
            DonePullRequests = store.DonePullRequests |> Map.filter (fun _ d -> d.LastActive >= cutoff) }

    /// The cursor moves every poll; only persist that movement once it's
    /// drifted this far, so an idle day isn't a write per poll. On restart
    /// the overlap and the Completed set cover the unsaved stretch.
    let cursorSaveInterval = TimeSpan.FromMinutes 10.0

    /// Does `current` differ enough from what's on disk (`saved`) to be
    /// worth writing? Any change beyond the cursor always is.
    let needsSave (saved: EmailStore) (current: EmailStore) : bool =
        let cursorMoved =
            match saved.Since, current.Since with
            | None, Some _ -> true
            | Some s, Some c -> c - s >= cursorSaveInterval
            | _ -> false
        { saved with Since = None } <> { current with Since = None } || cursorMoved

    /// Where the first poll after launch should start: the saved cursor or
    /// `lookbackHours` ago, whichever is earlier. The cursor is never capped,
    /// however long the app was closed, so there is no gap between the last
    /// mail scanned and now; a large backlog pages in over several polls.
    /// Always scanning the full look-back as well catches mail that matched
    /// a rule added while the app was closed. Surfaced mail is de-duplicated
    /// by the Pending and Completed sets, so the re-scan never re-alerts.
    let startSince (now: DateTimeOffset) (lookbackHours: int) (store: EmailStore) =
        let lookbackStart = now - TimeSpan.FromHours(float lookbackHours)
        match store.Since with
        | Some s -> min lookbackStart s
        | None -> lookbackStart

    // ----- JSON (pure string <-> store)

    let private jsonOptions =
        JsonSerializerOptions(
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true)

    let private orEmpty (s: string) = if isNull s then "" else s

    let private statusNames =
        [ Active, "active"; ReviewRequested, "reviewRequested"; Merged, "merged"; Closed, "closed" ]

    let private statusName (status: PullRequestStatus) =
        statusNames |> List.find (fun (s, _) -> s = status) |> snd

    let private statusNamed (name: string) =
        statusNames |> List.tryFind (fun (_, n) -> n = name) |> Option.map fst

    let private toHandledDtos (handled: Map<EmailId, DateTimeOffset>) : CompletedDto[] =
        handled
        |> Map.toArray
        |> Array.map (fun (EmailId id, r) -> { CompletedDto.Id = id; Received = r })

    let private ofHandledDtos (dtos: CompletedDto[]) : Map<EmailId, DateTimeOffset> =
        (if isNull dtos then [||] else dtos)
        |> Array.filter (fun c -> not (isNull (box c)) && not (String.IsNullOrEmpty c.Id))
        |> Array.map (fun c -> EmailId c.Id, c.Received)
        |> Map.ofArray

    let private ofDoneDtos (dtos: DonePullRequestDto[]) : Map<PullRequestId, DonePullRequest> =
        (if isNull dtos then [||] else dtos)
        |> Array.filter (fun d -> not (isNull (box d)) && not (String.IsNullOrEmpty d.Repo))
        |> Array.map (fun d ->
            { PullRequestId.Repo = d.Repo; Number = d.Number },
            { DonePullRequest.Included = d.Included; LastActive = d.LastActive })
        |> Map.ofArray

    /// The saved row's pull request, if it's about one. Files from before pull
    /// requests were grouped have no status, but only linked to the pull
    /// request itself when a review had been requested.
    let private activityOf (p: PendingDto) : PullRequestActivity option =
        GitHubMail.pullRequestOf p.FromAddress p.Subject
        |> Option.map (fun pr ->
            let legacyStatus = if GitHubMail.isPullRequestUrl p.WebLink then ReviewRequested else Active
            { PullRequest = pr
              Status = statusNamed p.Status |> Option.defaultValue legacyStatus
              Updates = p.Updates
              Latest = (if p.Latest.HasValue then p.Latest.Value else p.Received) })

    let private isSamePullRequest (a: EmailAlert) (b: EmailAlert) =
        match a.Activity, b.Activity with
        | Some x, Some y -> x.PullRequest = y.PullRequest
        | _ -> false

    /// Merge rows saved separately for one pull request into the newest.
    let private mergeDuplicates (store: EmailStore) : EmailStore =
        let mergeRow (store: EmailStore) (row: EmailAlert) =
            match store.Pending |> List.tryFind (isSamePullRequest row) with
            | None -> { store with Pending = store.Pending @ [ row ] }
            | Some other ->
                let older, newer = if row.Email.Received < other.Email.Received then row, other else other, row
                let wasRequested = older.Activity |> Option.exists (fun a -> a.Status = ReviewRequested)
                let inheritRequest (a: PullRequestActivity) =
                    if a.Status = Active && wasRequested then { a with Status = ReviewRequested } else a
                let merged = { newer with Activity = newer.Activity |> Option.map inheritRequest }
                { store with
                    Pending = store.Pending |> List.map (fun a -> if a.Email.Id = other.Email.Id then merged else a) }
                |> fold older.Email
        store.Pending |> List.fold mergeRow { store with Pending = [] }

    let toJson (store: EmailStore) : string =
        let dto : StoreDto =
            { Since = (match store.Since with Some s -> Nullable s | None -> Nullable())
              Pending =
                store.Pending
                |> List.map (fun a ->
                    let (EmailId id) = a.Email.Id
                    { PendingDto.Id = id
                      Subject = a.Email.Subject
                      FromName = a.Email.FromName
                      FromAddress = a.Email.FromAddress
                      Received = a.Email.Received
                      WebLink = a.Email.WebLink |> Option.toObj
                      RuleName = a.RuleName
                      Status = a.Activity |> Option.map (fun x -> statusName x.Status) |> Option.toObj
                      Updates = a.Activity |> Option.map (fun x -> x.Updates) |> Option.defaultValue 0
                      Latest = a.Activity |> Option.map (fun x -> x.Latest) |> Option.toNullable })
                |> List.toArray
              Completed = toHandledDtos store.Completed
              Folded = toHandledDtos store.Folded
              PassedOver = toHandledDtos store.PassedOver
              DonePullRequests =
                store.DonePullRequests
                |> Map.toArray
                |> Array.map (fun (pr, d) ->
                    { DonePullRequestDto.Repo = pr.Repo
                      Number = pr.Number
                      Included = d.Included
                      LastActive = d.LastActive }) }
        JsonSerializer.Serialize(dto, jsonOptions)

    /// Parse a saved store; anything unreadable yields the empty store
    /// rather than stopping the app.
    let ofJson (json: string) : EmailStore =
        try
            let dto = JsonSerializer.Deserialize<StoreDto>(json, jsonOptions)
            if isNull (box dto) then empty
            else
                let pending =
                    (if isNull dto.Pending then [||] else dto.Pending)
                    |> Array.filter (fun p -> not (isNull (box p)) && not (String.IsNullOrEmpty p.Id))
                    |> Array.map (fun p ->
                        { Email =
                            { Email.Id = EmailId p.Id
                              Subject = orEmpty p.Subject
                              FromName = orEmpty p.FromName
                              FromAddress = orEmpty p.FromAddress
                              // Recipients drive rule matching, which already
                              // ran before the email was persisted; no need to
                              // store or restore them.
                              Recipients = []
                              Preview = ""
                              Received = p.Received
                              WebLink =
                                GitHubMail.pullRequestUrl p.FromAddress p.Subject
                                |> Option.orElse (
                                    if String.IsNullOrWhiteSpace p.WebLink then None
                                    else Some p.WebLink) }
                          RuleName = orEmpty p.RuleName
                          Activity = activityOf p })
                    |> Array.toList
                { Since = Option.ofNullable dto.Since
                  Pending = pending
                  Completed = ofHandledDtos dto.Completed
                  Folded = ofHandledDtos dto.Folded
                  PassedOver = ofHandledDtos dto.PassedOver
                  DonePullRequests = ofDoneDtos dto.DonePullRequests }
                |> mergeDuplicates
        with _ -> empty

    // ----- Disk

    let path = Path.Combine(Config.appDataDir, "email-reminders.json")

    let load () : EmailStore =
        try
            if File.Exists path then ofJson (File.ReadAllText path) else empty
        with _ -> empty

    /// Write via a temp file + move so a crash mid-write can't leave a
    /// truncated file behind.
    let save (store: EmailStore) : unit =
        Directory.CreateDirectory(Config.appDataDir) |> ignore
        let tmp = path + ".tmp"
        File.WriteAllText(tmp, toJson store)
        File.Move(tmp, path, true)
